
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using NAudio.Midi;
using MVaveVmixController.Services;

namespace MVaveVmixController
{
    public partial class MainWindow : Window
    {
        public ObservableCollection<PadMapping> Pads { get; } = new();
        public ObservableCollection<VmixInput> AvailableInputs { get; } = new();

        private readonly HttpClient _http = new();
        private readonly VmixCommandService _vmixCommands;
        private readonly DispatcherTimer _pollTimer = new();
        private readonly HashSet<int> _heldNotes = new();
        private readonly object _noteLock = new();

        private MidiIn? _midiIn;
        private MidiOut? _midiOut;
        private MidiLedController? _ledController;
        private DateTime _ledTestOverrideUntilUtc = DateTime.MinValue;

        private bool _isPolling;
        private bool _closing;

        private readonly string _settingsPath =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "MVaveVmixController",
                "pad-mappings.json");

        // Физическая раскладка M-VAVE:
        // Pad 1..4   = нижний ряд, слева направо, Note 36..39.
        // Pad 5..8   = третий ряд, слева направо, Note 40..43.
        // Pad 9..12  = второй ряд, слева направо, Note 44..47.
        // Pad 13..16 = верхний ряд, слева направо, Note 48..51.
        private readonly int[] _padNotes =
        {
            36, 37, 38, 39,
            40, 41, 42, 43,
            44, 45, 46, 47,
            48, 49, 50, 51
        };

        public MainWindow()
        {
            InitializeComponent();

            _vmixCommands = new VmixCommandService(
                new VmixApiClient(_http, GetApiUrl));

            DataContext = this;

            CreatePads();
            LoadSettings();
            RefreshMidiDevices();

            _http.Timeout = TimeSpan.FromSeconds(3);

            _pollTimer.Interval = TimeSpan.FromMilliseconds(300);
            _pollTimer.Tick += PollTimer_Tick;

            Closed += MainWindow_Closed;
        }

        // =========================================================
        // ПЭДЫ
        // =========================================================

        private void CreatePads()
        {
            Pads.Clear();

            for (int i = 0; i < 16; i++)
            {
                Pads.Add(new PadMapping
                {
                    PadNumber = i + 1,
                    Note = _padNotes[i],
                    FadeMs = 700,
                    TargetVolume = 100,
                    CurrentVolume = 0,
                    StateText = "Ожидание"
                });
            }
        }

        // =========================================================
        // MIDI
        // =========================================================

        private void RefreshMidiDevices()
        {
            try
            {
                MidiInCombo.Items.Clear();
                MidiOutCombo.Items.Clear();

                for (int i = 0; i < MidiIn.NumberOfDevices; i++)
                {
                    var info = MidiIn.DeviceInfo(i);

                    MidiInCombo.Items.Add(new MidiDeviceItem
                    {
                        Id = i,
                        Name = info.ProductName
                    });
                }

                for (int i = 0; i < MidiOut.NumberOfDevices; i++)
                {
                    var info = MidiOut.DeviceInfo(i);

                    MidiOutCombo.Items.Add(new MidiDeviceItem
                    {
                        Id = i,
                        Name = info.ProductName
                    });
                }

                if (MidiInCombo.Items.Count > 0)
                    MidiInCombo.SelectedIndex = 0;

                if (MidiOutCombo.Items.Count > 0)
                {
                    // Prefer the second USB OUT endpoint: the controller exposes
                    // its configuration/LED channel separately from the pad MIDI port.
                    var preferred = MidiOutCombo.Items
                        .OfType<MidiDeviceItem>()
                        .FirstOrDefault(x => x.Name.Contains("MIDIOUT2", StringComparison.OrdinalIgnoreCase));
                    preferred ??= MidiOutCombo.Items
                        .OfType<MidiDeviceItem>()
                        .FirstOrDefault(x => x.Name.Equals("SMC-PAD Pocket", StringComparison.OrdinalIgnoreCase));
                    MidiOutCombo.SelectedItem = preferred ?? MidiOutCombo.Items[0];
                }

                AddMidiLog("Список MIDI-устройств обновлён.");
                AddMidiLog($"MIDI IN: {MidiInCombo.Items.Count}");
                AddMidiLog($"MIDI OUT: {MidiOutCombo.Items.Count}");
            }
            catch (Exception ex)
            {
                AddMidiLog("Ошибка поиска MIDI: " + ex.Message);
            }
        }

        private void RefreshMidiButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshMidiDevices();
        }

        private async void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                StopMidi();

                if (MidiInCombo.SelectedItem is MidiDeviceItem inputDevice)
                {
                    _midiIn = new MidiIn(inputDevice.Id);
                    _midiIn.MessageReceived += MidiIn_MessageReceived;
                    _midiIn.ErrorReceived += MidiIn_ErrorReceived;
                    _midiIn.Start();

                    AddMidiLog("MIDI IN подключён: " + inputDevice.Name);
                }
                else
                {
                    AddMidiLog("MIDI IN не выбран.");
                }

                if (MidiOutCombo.SelectedItem is MidiDeviceItem outputDevice)
                {
                    _midiOut = new MidiOut(outputDevice.Id);
                    AddMidiLog("MIDI OUT подключён: " + outputDevice.Name);

                    _ledController = new MidiLedController(_midiOut, AddMidiLog);
                    await _ledController.StartSessionAsync();
                    SyncPadLedColors();
                }
                else
                {
                    AddMidiLog("MIDI OUT не выбран: аппаратная подсветка недоступна.");
                }

                ConnectionStatus.Text = "MIDI подключён";
                ConnectionStatus.Foreground = Brushes.LightGreen;
                BottomStatus.Text = _ledController?.IsSessionReady == true
                    ? "MIDI и сессия подсветки подключены."
                    : "MIDI подключён. Подсветка не активирована.";
            }
            catch (Exception ex)
            {
                ConnectionStatus.Text = "Ошибка подключения";
                BottomStatus.Text = ex.Message;

                AddMidiLog("Ошибка подключения MIDI: " + ex.Message);
            }
        }

        private void StopMidi()
        {
            try
            {
                _ledController?.Dispose();
                _ledController = null;
            }
            catch { }

            try
            {
                if (_midiIn != null)
                {
                    _midiIn.Stop();
                    _midiIn.MessageReceived -= MidiIn_MessageReceived;
                    _midiIn.ErrorReceived -= MidiIn_ErrorReceived;
                    _midiIn.Dispose();
                    _midiIn = null;
                }
            }
            catch
            {
                // Устройство могло уже отключиться.
            }

            try
            {
                _midiOut?.Dispose();
                _midiOut = null;
            }
            catch
            {
                // Игнорируем ошибку закрытия MIDI OUT.
            }

            lock (_noteLock)
            {
                _heldNotes.Clear();
            }
        }

        private void MidiIn_ErrorReceived(object? sender, MidiInMessageEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
                AddMidiLog("MIDI ERROR: " + e.MidiEvent)));
        }

        private void MidiIn_MessageReceived(object? sender, MidiInMessageEventArgs e)
        {
            if (e.MidiEvent is not NoteEvent noteEvent)
                return;

            int note = noteEvent.NoteNumber;
            int channel = noteEvent.Channel;

            bool isNoteOn =
                noteEvent.CommandCode == MidiCommandCode.NoteOn &&
                noteEvent.Velocity > 0;

            bool isNoteOff =
                noteEvent.CommandCode == MidiCommandCode.NoteOff ||
                (noteEvent.CommandCode == MidiCommandCode.NoteOn &&
                 noteEvent.Velocity == 0);

            if (channel != 10)
                return;

            if (isNoteOn)
            {
                bool firstPress;

                lock (_noteLock)
                {
                    firstPress = _heldNotes.Add(note);
                }

                if (firstPress)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        AddMidiLog($"NOTE ON | Channel {channel} | Note {note}");
                        _ = HandlePadPressAsync(note);
                    }));
                }
            }
            else if (isNoteOff)
            {
                lock (_noteLock)
                {
                    _heldNotes.Remove(note);
                }

                Dispatcher.BeginInvoke(new Action(() =>
                    AddMidiLog($"NOTE OFF | Channel {channel} | Note {note}")));
            }
        }

        // =========================================================
        // VMIX API
        // =========================================================

        private string GetApiUrl()
        {
            string url = VmixUrlBox.Text.Trim();

            if (!url.EndsWith("/"))
                url += "/";

            return url;
        }

        private async Task RefreshVmixInputsAsync()
        {
            try
            {
                string xml = await _http.GetStringAsync(GetApiUrl());
                XDocument document = XDocument.Parse(xml);

                var inputNodes = document.Descendants("input").ToList();

                await Dispatcher.InvokeAsync(() =>
                {
                    var seenKeys = new HashSet<string>(
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var node in inputNodes)
                    {
                        string number = (string?)node.Attribute("number") ?? "";
                        string title = (string?)node.Attribute("title") ?? "Без названия";
                        string type = (string?)node.Attribute("type") ?? "";
                        string key = (string?)node.Attribute("key") ?? number;

                        string rawVolume =
                            (string?)node.Attribute("volume") ?? "0";

                        double volume = ParseDouble(rawVolume);

                        if (volume <= 1.0)
                            volume *= 100.0;

                        volume = Math.Clamp(volume, 0, 100);

                        string mutedText =
                            (string?)node.Attribute("muted") ?? "False";

                        bool muted =
                            mutedText.Equals("True", StringComparison.OrdinalIgnoreCase) ||
                            mutedText == "1";

                        if (string.IsNullOrWhiteSpace(key))
                            continue;

                        seenKeys.Add(key);

                        // ВАЖНО: обновляем существующий объект,
                        // а не очищаем и пересоздаём весь список.
                        var existing = AvailableInputs.FirstOrDefault(
                            x => string.Equals(
                                x.Key,
                                key,
                                StringComparison.OrdinalIgnoreCase));

                        if (existing == null)
                        {
                            AvailableInputs.Add(new VmixInput
                            {
                                Number = number,
                                Title = title,
                                Type = type,
                                Key = key,
                                Volume = volume,
                                Muted = muted
                            });
                        }
                        else
                        {
                            existing.Number = number;
                            existing.Title = title;
                            existing.Type = type;
                            existing.Volume = volume;
                            existing.Muted = muted;
                        }
                    }

                    // Удаляем только те входы, которых больше нет в vMix.
                    for (int i = AvailableInputs.Count - 1; i >= 0; i--)
                    {
                        if (!seenKeys.Contains(AvailableInputs[i].Key))
                            AvailableInputs.RemoveAt(i);
                    }

                    UpdatePadVolumes();

                    ConnectionStatus.Text = "vMix подключён";
                    ConnectionStatus.Foreground = Brushes.LightGreen;

                    BottomStatus.Text =
                        $"vMix подключён. Входов обнаружено: {AvailableInputs.Count}";
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    ConnectionStatus.Text = "vMix недоступен";
                    ConnectionStatus.Foreground = Brushes.Orange;
                    BottomStatus.Text = "Ошибка vMix API: " + ex.Message;
                });
            }
        }

        private static double ParseDouble(string value)
        {
            if (double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double result))
            {
                return result;
            }

            return 0;
        }

        private void UpdatePadVolumes()
        {
            foreach (var pad in Pads)
            {
                if (string.IsNullOrWhiteSpace(pad.InputKey))
                    continue;

                var input = AvailableInputs.FirstOrDefault(
                    x => string.Equals(
                        x.Key,
                        pad.InputKey,
                        StringComparison.OrdinalIgnoreCase));

                if (input == null)
                {
                    pad.SetInputMissing();
                    continue;
                }

                pad.UpdateVolume(input.Volume);
            }

            SyncPadLedColors();
        }

        // Аппаратная индикация повторяет состояние аудиопэдов.
        private void SyncPadLedColors()
        {
            if (_ledController?.IsSessionReady != true ||
                DateTime.UtcNow < _ledTestOverrideUntilUtc)
                return;

            foreach (var pad in Pads)
            {
                byte r, g, b;
                if (string.IsNullOrWhiteSpace(pad.InputKey) || pad.StateText == "Нет входа")
                {
                    r = 28; g = 28; b = 28;
                }
                else if (pad.StateText == "Переход")
                {
                    r = 255; g = 150; b = 0;
                }
                else if (pad.CurrentVolume > 0.5)
                {
                    r = 0; g = 255; b = 0;
                }
                else
                {
                    r = 255; g = 0; b = 0;
                }

                try { _ledController.SetPadColor(pad.Note, r, g, b); }
                catch (Exception ex) { AddMidiLog($"LED Pad {pad.PadNumber}: {ex.Message}"); }
            }
        }

        private void SetAllLedPads(byte r, byte g, byte b, string label)
        {
            if (_ledController?.IsSessionReady != true)
            {
                AddMidiLog("LED: сначала подключи MIDI OUT и дождись запуска сессии.");
                return;
            }

            try
            {
                _ledTestOverrideUntilUtc = DateTime.UtcNow.AddSeconds(3);
                _ledController.SetAllPadsColor(Pads.Select(p => p.Note), r, g, b);
                AddMidiLog("LED TEST: все 16 пэдов → " + label + " (3 секунды)");
            }
            catch (Exception ex) { AddMidiLog("LED TEST ERROR: " + ex.Message); }
        }

        private async void LedReconnectButton_Click(object sender, RoutedEventArgs e)
        {
            if (_midiOut == null)
            {
                MessageBox.Show(this, "Сначала выбери MIDI OUT контроллера и нажми «Подключить».",
                    "Подсветка MIDI", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                _ledController?.Dispose();
                _ledController = new MidiLedController(_midiOut, AddMidiLog);
                await _ledController.StartSessionAsync();
                SyncPadLedColors();
                BottomStatus.Text = "Сессия аппаратной подсветки запущена.";
            }
            catch (Exception ex)
            {
                AddMidiLog("LED SESSION ERROR: " + ex.Message);
                BottomStatus.Text = "Ошибка запуска LED-сессии: " + ex.Message;
            }
        }

        private void LedTestRed_Click(object sender, RoutedEventArgs e) => SetAllLedPads(255, 0, 0, "красный");
        private void LedTestGreen_Click(object sender, RoutedEventArgs e) => SetAllLedPads(0, 255, 0, "зелёный");
        private void LedTestBlue_Click(object sender, RoutedEventArgs e) => SetAllLedPads(0, 0, 255, "синий");
        private void LedTestOff_Click(object sender, RoutedEventArgs e) => SetAllLedPads(0, 0, 0, "выключены");

        private async Task SetInputVolumeFadeAsync(
            PadMapping pad,
            double volume)
        {
            if (string.IsNullOrWhiteSpace(pad.InputKey))
            {
                AddMidiLog($"Пэд {pad.PadNumber}: не назначен вход vMix.");
                return;
            }

            string inputKey = pad.InputKey;
            int fadeMs = Math.Clamp(pad.FadeMs, 0, 60000);
            double target = Math.Clamp(volume, 0, 100);

            string value =
                target.ToString(
                    "0.##",
                    System.Globalization.CultureInfo.InvariantCulture)
                + "," + fadeMs;

            string url =
                GetApiUrl() +
                "?Function=SetVolumeFade" +
                "&Input=" + Uri.EscapeDataString(inputKey) +
                "&Value=" + Uri.EscapeDataString(value);

            pad.BeginTransition(target);
            SyncPadLedColors();

            try
            {
                using var response = await _http.GetAsync(url);
                response.EnsureSuccessStatusCode();

                AddMidiLog(
                    $"Пэд {pad.PadNumber}: Fade → {target:0.#}% за {fadeMs} мс");
            }
            catch (Exception ex)
            {
                pad.CancelTransition();

                AddMidiLog(
                    $"Ошибка управления входом {inputKey}: {ex.Message}");
            }
        }

        // =========================================================
        // ПЕРЕКЛЮЧЕНИЕ ПЭДОВ
        // =========================================================

        private async Task HandlePadPressAsync(int note)
        {
            var pad = Pads.FirstOrDefault(x => x.Note == note);

            if (pad == null)
                return;

            if (string.IsNullOrWhiteSpace(pad.InputKey))
            {
                AddMidiLog($"Пэд {pad.PadNumber}: сначала назначь вход vMix.");
                return;
            }

            var input = AvailableInputs.FirstOrDefault(
                x => string.Equals(
                    x.Key,
                    pad.InputKey,
                    StringComparison.OrdinalIgnoreCase));

            double currentVolume = input?.Volume ?? pad.CurrentVolume;

            if (currentVolume > 0.5)
                await SetInputVolumeFadeAsync(pad, 0);
            else
                await SetInputVolumeFadeAsync(pad, pad.TargetVolume);
        }

        private async Task SetPadOnAsync(PadMapping pad)
        {
            await SetInputVolumeFadeAsync(pad, pad.TargetVolume);
        }

        private async Task SetPadOffAsync(PadMapping pad)
        {
            await SetInputVolumeFadeAsync(pad, 0);
        }

        private async void PadOnButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button &&
                button.Tag is PadMapping pad)
            {
                await SetPadOnAsync(pad);
            }
        }

        private async void PadOffButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button &&
                button.Tag is PadMapping pad)
            {
                await SetPadOffAsync(pad);
            }
        }

        // =========================================================
        // ОБНОВЛЕНИЕ VMIX
        // =========================================================

        // =========================================================
        // УНИВЕРСАЛЬНЫЕ КОМАНДЫ vMix
        // =========================================================
        private string GetSelectedCommandInput()
        {
            if (CommandInputCombo.SelectedValue is string key && !string.IsNullOrWhiteSpace(key))
                return key;
            throw new InvalidOperationException("Сначала выбери вход vMix.");
        }

        private async Task RunVmixCommandAsync(Func<Task<string>> command, string title)
        {
            try
            {
                string response = await command();
                AddMidiLog($"Команда {title}: отправлена. Ответ: {response}");
                BottomStatus.Text = $"Команда {title} отправлена в vMix.";
            }
            catch (Exception ex)
            {
                AddMidiLog($"Ошибка команды {title}: {ex.Message}");
                BottomStatus.Text = $"Ошибка {title}: {ex.Message}";
                MessageBox.Show(this, ex.Message, $"Ошибка команды {title}",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void CommandPreviewButton_Click(object sender, RoutedEventArgs e)
        {
            string input;
            try { input = GetSelectedCommandInput(); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Команда vMix", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await RunVmixCommandAsync(() => _vmixCommands.PreviewInputAsync(input), "PreviewInput");
        }

        private async void CommandCutButton_Click(object sender, RoutedEventArgs e)
        {
            string input;
            try { input = GetSelectedCommandInput(); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Команда vMix", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await RunVmixCommandAsync(() => _vmixCommands.CutAsync(input), "Cut");
        }

        private async void CommandFadeButton_Click(object sender, RoutedEventArgs e)
        {
            string input;
            int duration;
            try
            {
                input = GetSelectedCommandInput();
                if (!int.TryParse(CommandDurationBox.Text, out duration))
                    throw new InvalidOperationException("Укажи длительность Fade числом в миллисекундах.");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Команда vMix", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await RunVmixCommandAsync(() => _vmixCommands.FadeAsync(input, duration), "Fade");
        }

        // =========================================================
        // ТЕСТ АППАРАТНОЙ ПОДСВЕТКИ M-VAVE (SYSEX)
        // =========================================================

        private const string DefaultLedSysEx =
            "F0 00 32 09 59 00 00 40 02 7D 08 00 00 30 00 00 00 7F 01 00 38 07 F7";

        private void ResetLedSysExButton_Click(object sender, RoutedEventArgs e)
        {
            LedSysExBox.Text = DefaultLedSysEx;
        }

        private void SendLedSysExButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_midiOut == null)
                    throw new InvalidOperationException(
                        "Сначала выбери MIDI OUT контроллера и нажми «Подключить».");

                string[] parts = LedSysExBox.Text.Split(
                    new[] { ' ', (char)13, (char)10, (char)9, ',', ';' },
                    StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length < 3)
                    throw new FormatException("Введи полную SysEx-команду в HEX.");

                var bytes = new byte[parts.Length];
                for (int i = 0; i < parts.Length; i++)
                {
                    if (!byte.TryParse(
                        parts[i],
                        System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out bytes[i]))
                    {
                        throw new FormatException(
                            $"Некорректный HEX-байт: «{parts[i]}».");
                    }
                }

                if (bytes[0] != 0xF0 || bytes[^1] != 0xF7)
                    throw new FormatException(
                        "SysEx-команда должна начинаться с F0 и заканчиваться F7.");

                _midiOut.SendBuffer(bytes);

                string hex = BitConverter.ToString(bytes).Replace("-", " ");
                AddMidiLog("SYSEX OUT: " + hex);
                BottomStatus.Text = $"SysEx отправлен: {bytes.Length} байт.";
            }
            catch (Exception ex)
            {
                AddMidiLog("Ошибка отправки SysEx: " + ex.Message);
                BottomStatus.Text = "Ошибка SysEx: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Подсветка MIDI",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void PollTimer_Tick(object? sender, EventArgs e)
        {
            if (_isPolling || _closing)
                return;

            _isPolling = true;

            try
            {
                await RefreshVmixInputsAsync();
            }
            finally
            {
                _isPolling = false;
            }
        }

        private async void RefreshVmixButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            await RefreshVmixInputsAsync();
        }

        // =========================================================
        // СОХРАНЕНИЕ НАСТРОЕК
        // =========================================================

        private void SaveSettingsButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            SaveSettings();
        }

        private void SaveSettings()
        {
            try
            {
                PadsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                PadsGrid.CommitEdit(DataGridEditingUnit.Row, true);

                Directory.CreateDirectory(
                    Path.GetDirectoryName(_settingsPath)!);

                var settings = Pads.Select(p => new PadSettings
                {
                    PadNumber = p.PadNumber,
                    Note = p.Note,
                    InputKey = p.InputKey,
                    FadeMs = p.FadeMs,
                    TargetVolume = p.TargetVolume
                }).ToList();

                string json = JsonSerializer.Serialize(
                    settings,
                    new JsonSerializerOptions
                    {
                        WriteIndented = true
                    });

                File.WriteAllText(_settingsPath, json);

                BottomStatus.Text = "Настройки сохранены.";
                AddMidiLog("Настройки пэдов сохранены.");
            }
            catch (Exception ex)
            {
                BottomStatus.Text = "Ошибка сохранения: " + ex.Message;
            }
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(_settingsPath))
                    return;

                string json = File.ReadAllText(_settingsPath);

                var settings =
                    JsonSerializer.Deserialize<List<PadSettings>>(json);

                if (settings == null)
                    return;

                foreach (var setting in settings)
                {
                    var pad = Pads.FirstOrDefault(
                        x => x.PadNumber == setting.PadNumber);

                    if (pad == null)
                        continue;

                    pad.InputKey = setting.InputKey ?? "";
                    pad.FadeMs = Math.Clamp(setting.FadeMs, 0, 60000);
                    pad.TargetVolume =
                        Math.Clamp(setting.TargetVolume, 0, 100);
                }

                AddMidiLog("Настройки загружены.");
            }
            catch (Exception ex)
            {
                AddMidiLog("Ошибка загрузки настроек: " + ex.Message);
            }
        }

        // =========================================================
        // ЖУРНАЛ
        // =========================================================

        private void AddMidiLog(string message)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() =>
                    AddMidiLog(message)));
                return;
            }

            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";

            MidiLogList.Items.Add(line);

            while (MidiLogList.Items.Count > 500)
                MidiLogList.Items.RemoveAt(0);

            if (MidiLogList.Items.Count > 0)
                MidiLogList.ScrollIntoView(
                    MidiLogList.Items[MidiLogList.Items.Count - 1]);
        }

        private void ClearMidiLogButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            MidiLogList.Items.Clear();
        }

        // =========================================================
        // ЗАПУСК И ЗАКРЫТИЕ
        // =========================================================

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await RefreshVmixInputsAsync();
            _pollTimer.Start();
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            _closing = true;
            _pollTimer.Stop();

            StopMidi();
            _http.Dispose();
        }
    }

    // =============================================================
    // МОДЕЛИ ДАННЫХ
    // =============================================================

    public class MidiDeviceItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public class VmixInput : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private string _number = "";
        private string _title = "";
        private string _type = "";
        private double _volume;
        private bool _muted;

        public string Number
        {
            get => _number;
            set => SetField(ref _number, value);
        }

        public string Title
        {
            get => _title;
            set => SetField(ref _title, value);
        }

        public string Type
        {
            get => _type;
            set => SetField(ref _type, value);
        }

        public string Key { get; set; } = "";

        public double Volume
        {
            get => _volume;
            set => SetField(ref _volume, value);
        }

        public bool Muted
        {
            get => _muted;
            set => SetField(ref _muted, value);
        }

        private void SetField<T>(ref T field, T value,
            [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;

            field = value;
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(propertyName));
        }
    }

    public class PadMapping : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private string _inputKey = "";
        private int _fadeMs = 700;
        private double _targetVolume = 100;
        private double _currentVolume;
        private string _stateText = "Не назначен";
        private Brush _indicatorBrush = Brushes.Gray;

        private bool _isTransitioning;
        private double _transitionTarget;

        public int PadNumber { get; set; }
        public int Note { get; set; }

        public string InputKey
        {
            get => _inputKey;
            set
            {
                if (_inputKey == value)
                    return;

                _inputKey = value ?? "";
                OnPropertyChanged(nameof(InputKey));

                if (string.IsNullOrWhiteSpace(_inputKey))
                {
                    _isTransitioning = false;
                    SetVisualState("Не назначен", Brushes.Gray);
                }
                else
                {
                    RefreshVisualState();
                }
            }
        }

        public int FadeMs
        {
            get => _fadeMs;
            set
            {
                int newValue = Math.Clamp(value, 0, 60000);
                if (_fadeMs == newValue)
                    return;

                _fadeMs = newValue;
                OnPropertyChanged(nameof(FadeMs));
            }
        }

        public double TargetVolume
        {
            get => _targetVolume;
            set
            {
                double newValue = Math.Clamp(value, 0, 100);
                if (Math.Abs(_targetVolume - newValue) < 0.001)
                    return;

                _targetVolume = newValue;
                OnPropertyChanged(nameof(TargetVolume));
            }
        }

        public double CurrentVolume
        {
            get => _currentVolume;
            set
            {
                double newValue = Math.Clamp(value, 0, 100);
                if (Math.Abs(_currentVolume - newValue) < 0.001)
                    return;

                _currentVolume = newValue;
                OnPropertyChanged(nameof(CurrentVolume));
                RefreshVisualState();
            }
        }

        public string StateText
        {
            get => _stateText;
            set
            {
                if (_stateText == value)
                    return;

                _stateText = value;
                OnPropertyChanged(nameof(StateText));
            }
        }

        public Brush IndicatorBrush
        {
            get => _indicatorBrush;
            private set
            {
                if (Equals(_indicatorBrush, value))
                    return;

                _indicatorBrush = value;
                OnPropertyChanged(nameof(IndicatorBrush));
            }
        }

        public void BeginTransition(double target)
        {
            if (string.IsNullOrWhiteSpace(InputKey))
                return;

            _transitionTarget = Math.Clamp(target, 0, 100);

            if (Math.Abs(CurrentVolume - _transitionTarget) <= 0.5)
            {
                _isTransitioning = false;
                RefreshVisualState();
                return;
            }

            _isTransitioning = true;
            SetVisualState("Переход", Brushes.Goldenrod);
        }

        public void CancelTransition()
        {
            _isTransitioning = false;
            RefreshVisualState();
        }

        public void UpdateVolume(double volume)
        {
            _currentVolume = Math.Clamp(volume, 0, 100);
            OnPropertyChanged(nameof(CurrentVolume));

            if (_isTransitioning &&
                Math.Abs(_currentVolume - _transitionTarget) <= 1.0)
            {
                _isTransitioning = false;
            }

            RefreshVisualState();
        }

        public void SetInputMissing()
        {
            _isTransitioning = false;
            SetVisualState("Нет входа", Brushes.Gray);
        }

        private void RefreshVisualState()
        {
            if (string.IsNullOrWhiteSpace(InputKey))
            {
                SetVisualState("Не назначен", Brushes.Gray);
                return;
            }

            if (_isTransitioning)
            {
                SetVisualState("Переход", Brushes.Goldenrod);
                return;
            }

            if (CurrentVolume > 0.5)
                SetVisualState("Включён", Brushes.LimeGreen);
            else
                SetVisualState("Выключен", Brushes.IndianRed);
        }

        private void SetVisualState(string text, Brush brush)
        {
            StateText = text;
            IndicatorBrush = brush;
        }

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(propertyName));
        }
    }

    public class PadSettings
    {
        public int PadNumber { get; set; }
        public int Note { get; set; }
        public string InputKey { get; set; } = "";
        public int FadeMs { get; set; } = 700;
        public double TargetVolume { get; set; } = 100;
    }
}
