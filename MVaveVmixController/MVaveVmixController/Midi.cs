using NAudio.Midi;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace MVaveVmixController;

public partial class MainWindow
{
    private Pocket? pocket;
    private byte[]? initial;
    private readonly Dictionary<int, int> colors = new();
    private bool writing;
    private long nextPing;
    private async Task Ping(Pocket device)
    {
        if (Environment.TickCount64 < nextPing) return;
        await device.Heartbeat();
        nextPing = Environment.TickCount64 + 1000;
    }
    private async Task MonitorDevice(Pocket device)
    {
        while (device == pocket && (Sync.IsEnabled || writing))
        {
            await Task.Delay(150);
            if (device != pocket || writing || !Sync.IsEnabled || Environment.TickCount64 < nextPing) continue;
            writing = true;
            RestoreButton.IsEnabled = false;
            try { await Ping(device); }
            catch (Exception e) { if (device == pocket) RgbFail(e); }
            finally { if (device == pocket) { writing = false; RestoreButton.IsEnabled = Sync.IsEnabled; } }
        }
    }

    private static bool IsPrimary(string name) =>
        name.Equals("SMC-PAD Pocket", StringComparison.OrdinalIgnoreCase);
    private void RefreshMidiDevices()
    {
        void Fill(ComboBox box, int count, Func<int, string> name)
        {
            var old = (box.SelectedItem as MidiDeviceItem)?.Name;
            box.Items.Clear();
            for (int i = 0; i < count; i++) box.Items.Add(new MidiDeviceItem { Id = i, Name = name(i) });
            var list = box.Items.Cast<MidiDeviceItem>();
            box.SelectedItem = list.FirstOrDefault(x => x.Name == old) ?? list.FirstOrDefault(x => IsPrimary(x.Name)) ?? list.FirstOrDefault(x => x.Name.Contains("SMC", StringComparison.OrdinalIgnoreCase) || x.Name.Contains("M-VAVE", StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault();
        }
        try
        {
            Fill(MidiInCombo, MidiIn.NumberOfDevices, i => MidiIn.DeviceInfo(i).ProductName);
            Fill(MidiOutCombo, MidiOut.NumberOfDevices, i => MidiOut.DeviceInfo(i).ProductName);
        }
        catch (Exception e) { AddMidiLog(e.Message); }
    }
    private void RefreshMidiButton_Click(object sender, RoutedEventArgs e) => RefreshMidiDevices();
    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_midiIn != null) { StopMidi(); return; }
        if (MidiInCombo.SelectedItem is not MidiDeviceItem input) { MidiStatus.Text = "Выберите MIDI IN"; return; }
        try
        {
            _midiIn = new MidiIn(input.Id);
            _midiIn.MessageReceived += Notes;
            _midiIn.ErrorReceived += MidiError;
            _midiIn.SysexMessageReceived += LongMessage;
            _midiIn.CreateSysexBuffers(4096, 8);
            _midiIn.Start();
            if (MidiOutCombo.SelectedItem is MidiDeviceItem output)
            {
                try { _midiOut = new MidiOut(output.Id); }
                catch (Exception ex) { AddMidiLog("MIDI OUT " + ex.Message); }
            }
            MidiStatus.Text = _midiOut == null ? "Только MIDI IN" : "MIDI IN + OUT";
            AddMidiLog(MidiStatus.Text + " " + input.Name);
            ConnectButton.Content = "Отключить";
            RefreshMidiButton.IsEnabled = MidiInCombo.IsEnabled = MidiOutCombo.IsEnabled = false;
            if (_midiOut != null && IsPrimary(input.Name) &&
                MidiOutCombo.SelectedItem is MidiDeviceItem selected && IsPrimary(selected.Name))
                Probe(sender, e);
        }
        catch (Exception ex) { StopMidi(); MidiStatus.Text = "Ошибка MIDI"; AddMidiLog(ex.Message); }
    }
    private void StopMidi()
    {

        pocket?.Cancel(); pocket = null; initial = null; writing = false; BackupLabel.Text = ""; ProbeButton.IsEnabled = true;
        Sync.IsChecked = false; Sync.IsEnabled = RestoreButton.IsEnabled = false;
        RgbStatus.Text = "RGB выключен";
        void Close(Action action) { try { action(); } catch (Exception e) { AddMidiLog(e.Message); } }
        if (_midiIn is { } input)
        {
            _midiIn = null;
            input.MessageReceived -= Notes;
            input.ErrorReceived -= MidiError;
            input.SysexMessageReceived -= LongMessage;
            Close(input.Stop); Close(input.Dispose);
        }
        if (_midiOut is { } output) { _midiOut = null; Close(output.Dispose); }
        _heldNotes.Clear();
        ConnectButton.Content = "Подключить";
        RefreshMidiButton.IsEnabled = MidiInCombo.IsEnabled = MidiOutCombo.IsEnabled = true;
        MidiStatus.Text = "MIDI отключён";
    }
    private void LongMessage(object? sender, MidiInSysexMessageEventArgs e)
    {
        byte[] bytes = e.SysexBytes.ToArray();
        Dispatcher.InvokeAsync(() => { if (sender == _midiIn) pocket?.Receive(bytes); });
    }
    private void MidiError(object? sender, MidiInMessageEventArgs e) => Dispatcher.InvokeAsync(() =>
    {
        if (sender == _midiIn) { _heldNotes.Clear(); AddMidiLog("Ошибка MIDI IN"); }
    });
    private void Notes(object? sender, MidiInMessageEventArgs e)
    {
        if (e.MidiEvent is not NoteEvent n) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (sender != _midiIn || _closing) return;
            if (n.Channel != 10 || n.NoteNumber is < 36 or > 51)
            {
                AddMidiLog($"Пропуск · канал {n.Channel} · {n.CommandCode} · нота {n.NoteNumber}");
                return;
            }
            if (n.CommandCode == MidiCommandCode.NoteOff || n.CommandCode == MidiCommandCode.NoteOn && n.Velocity == 0)
                _heldNotes.Remove(n.NoteNumber);
            else if (n.CommandCode == MidiCommandCode.NoteOn && _heldNotes.Add(n.NoteNumber))
            {
                var pad = Pads.Single(p => p.Note == n.NoteNumber);
                AddMidiLog($"Пэд {pad.PadNumber} · нота {n.NoteNumber} · скорость {n.Velocity} · канал {n.Channel}");
                if (ListenOnly.IsChecked != true) Request(pad, null);
            }
        });
    }
    private async void Probe(object sender, RoutedEventArgs e)
    {
        if (_midiOut == null) { RgbStatus.Text = "Нужны MIDI IN и OUT"; return; }
        if (pocket != null) { RgbStatus.Text = "Для повторной проверки переподключите MIDI"; return; }
        ProbeButton.IsEnabled = false;
        var current = pocket = new Pocket(_midiOut.SendBuffer);
        RgbStatus.Text = "Чтение Pocket…";
        try
        {
            var data = await current.Read();
            if (current != pocket) return;
            var path = Path.Combine(Path.GetDirectoryName(_settingsPath)!, "Backups", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".bin");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
            BackupLabel.Text = current.Model + "   ·   " + data.Length + " байт   ·   " + path;
            AddMidiLog("Конфигурация прочитана · " + BackupLabel.Text);
            initial = data;
            foreach (var p in Pads) colors[p.Note] = Original(p.Note);
            Sync.IsEnabled = RestoreButton.IsEnabled = true;
            RgbStatus.Text = "Pocket проверен"; nextPing = Environment.TickCount64 + 1000; _ = MonitorDevice(current);
        }
        catch (Exception ex) { if (current == pocket) RgbFail(ex); }
    }
    private int Original(int note)
    {
        int i = Pocket.Offset(note);
        return (initial![i] << 16) | (initial[i + 1] << 8) | initial[i + 2];
    }
    private void RgbFail(Exception ex)
    {
        Sync.IsChecked = false; Sync.IsEnabled = RestoreButton.IsEnabled = false;
        RgbStatus.Text = "Ошибка RGB · переподключите MIDI";
        AddMidiLog("RGB " + ex.Message);
    }
    private void StopRgb(object sender, RoutedEventArgs e) { if (RgbStatus != null) RgbStatus.Text = "RGB выключен"; }
    private void StartRgb(object sender, RoutedEventArgs e) => Paint(false);
    private void Restore(object sender, RoutedEventArgs e) { Sync.IsChecked = false; Paint(true); }
    private async void Paint(bool restore)
    {
        if (writing || pocket == null || initial == null || !Sync.IsEnabled || !restore && Sync.IsChecked != true) return;
        var current = pocket;
        writing = true; RestoreButton.IsEnabled = false;
        if (restore) Sync.IsEnabled = false;
        try
        {
            foreach (var p in Pads)
            {
                if (current != pocket || !restore && Sync.IsChecked != true) return;
                int rgb = restore ? Original(p.Note) : p.StateText switch
                {
                    "Включён" => 0x00ff00,
                    "Выключен" => 0xff0000,
                    "Mute" => 0x9900ff,
                    "Переход" => 0xffb000,
                    "Нет связи" => 0xff4500,
                    "Нет входа" => 0x0000ff,
                    _ => Original(p.Note)
                };
                if (colors[p.Note] == rgb) continue;
                await Ping(current);
                if (current != pocket || (!restore && Sync.IsChecked != true)) return;
                await current.Write(p.Note, rgb);
                if (current != pocket) return;
                colors[p.Note] = rgb;
                AddMidiLog($"ACK · {p.Note} #{rgb:X6}");
                await Task.Delay(100);
            }
            if (current == pocket)
            {
                Sync.IsEnabled = true;
                RgbStatus.Text = restore ? "Цвета восстановлены" : Sync.IsChecked == true ? "RGB активен" : "RGB выключен";
            }
        }
        catch (Exception ex) { if (current == pocket) RgbFail(ex); }
        finally { if (current == pocket) { writing = false; RestoreButton.IsEnabled = Sync.IsEnabled; } }
    }
    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _closing = true; _pollTimer.Stop(); StopMidi(); _http.Dispose();
    }
}




