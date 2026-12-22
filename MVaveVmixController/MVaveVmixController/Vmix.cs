using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;

namespace MVaveVmixController;

public partial class MainWindow
{
    public ObservableCollection<VmixInput> Choices { get; } = new();
    private string api = "http://127.0.0.1:8088/api/";
    private long fresh = -10000;
    private bool Online => Environment.TickCount64 - fresh < 1800;
    private int generation;
    private string? lastPollError;
    private sealed class Intent
    {
        public double Target;
        public int FadeMs;
        public long Deadline;
        public int Revision;
        public bool Busy;
    }
    private readonly Dictionary<string, Intent> targets = new();
    private void Choice(string key, string title)
    {
        var item = Choices.FirstOrDefault(x => x.Key == key);
        if (item == null) Choices.Add(new VmixInput { Key = key, Title = title });
        else item.Title = title;
    }
    private bool SetUrl(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
           url.Query != "" || url.Fragment != "" || url.UserInfo != "" || url.AbsolutePath.TrimEnd('/') != "/api")
        {
            BottomStatus.Text = "Укажите адрес вида http://127.0.0.1:8088/api/"; return false;
        }
        var next = url.AbsoluteUri.TrimEnd('/') + "/";
        if (api != next)
        {
            generation++; api = next; fresh = -10000; targets.Clear(); AvailableInputs.Clear();
            _http.CancelPendingRequests(); Render();
        }
        return true;
    }
    private async void ApplyUrl(object sender, RoutedEventArgs e) { if (SetUrl(VmixUrlBox.Text)) await Poll(); }
    private async void Window_Loaded(object sender, RoutedEventArgs e) { _pollTimer.Start(); await Poll(); }
    private async void RefreshVmixButton_Click(object sender, RoutedEventArgs e) => await Poll();
    private async void PollTimer_Tick(object? sender, EventArgs e) { Render(); await Poll(); }
    private static double Level(string? raw)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double a) || !double.IsFinite(a) || a < 0)
            return double.NaN;
        return 100 * Math.Pow(Math.Min(1, a / 100), 0.25);
    }
    private async Task Poll()
    {
        if (_closing || _isPolling) return;
        _isPolling = true;
        var version = generation;
        try
        {
            var xml = await _http.GetStringAsync(api);
            if (version != generation || _closing) return;
            var nodes = XDocument.Parse(xml).Element("vmix")?.Element("inputs") ?? throw new InvalidDataException("Нет vmix/inputs");
            var list = nodes.Elements("input").Select(n => new VmixInput
            {
                Key = (string?)n.Attribute("key") ?? "",
                Number = (string?)n.Attribute("number") ?? "",
                Title = (string?)n.Attribute("title") ?? "Без названия",
                Type = (string?)n.Attribute("type") ?? "",
                Volume = Level((string?)n.Attribute("volume")),
                Muted = ((string?)n.Attribute("muted"))?.ToLowerInvariant() is "true" or "1"
            }).ToDictionary(x => x.Key);
            if (list.ContainsKey("")) throw new InvalidDataException("Отсутствует key");
            foreach (var old in AvailableInputs.Where(x => !list.ContainsKey(x.Key)).ToArray()) AvailableInputs.Remove(old);
            foreach (var item in list.Values)
            {
                var old = AvailableInputs.FirstOrDefault(x => x.Key == item.Key);
                if (old == null) AvailableInputs.Add(item);
                else { old.Number = item.Number; old.Title = item.Title; old.Volume = item.Volume; old.Type = item.Type; old.Muted = item.Muted; }
                if (double.IsFinite(item.Volume)) Choice(item.Key, item.Number + " · " + item.Title);
            }
            foreach (var c in Choices.Where(x => x.Key != "" && (!list.TryGetValue(x.Key, out var v) || !double.IsFinite(v.Volume))).ToArray())
            {
                if (Pads.Any(p => p.InputKey == c.Key)) c.Title = "Недоступен · " + c.Key;
                else Choices.Remove(c);
            }
            fresh = Environment.TickCount64;
            if (BottomStatus.Text == lastPollError) BottomStatus.Text = "Связь с vMix восстановлена";
            lastPollError = null;
            ConnectionStatus.Text = "vMix · " + list.Count + " входов"; ConnectionStatus.Foreground = Brushes.LightGreen;
        }
        catch (Exception ex)
        {
            if (version != generation || _closing) return;
            fresh = -10000;
            ConnectionStatus.Text = "vMix недоступен"; ConnectionStatus.Foreground = Brushes.Orange;
            var endpoint = new Uri(api);
            string message = ex switch
            {
                HttpRequestException { StatusCode: { } status } => $"vMix · HTTP {(int)status}. Проверьте доступ к API.",
                HttpRequestException when endpoint.IsLoopback => $"Запустите vMix и проверьте Web Controller (порт {endpoint.Port}).",
                HttpRequestException => $"Нет связи с {endpoint.Authority}. Проверьте сеть и API.",
                TaskCanceledException => "vMix не ответил за 3 секунды. Повторяем подключение.",
                _ => "Ответ не похож на данные vMix. Проверьте адрес API."
            };
            if (lastPollError != message)
            {
                AddMidiLog(api + " · " + ex.Message);
                BottomStatus.Text = lastPollError = message;
            }
        }
        finally { _isPolling = false; Render(); }
    }
    private VmixInput? Find(string key) => AvailableInputs.FirstOrDefault(x => x.Key == key && double.IsFinite(x.Volume));
    private void Render()
    {
        if (_closing) return;
        foreach (var (key, t) in targets.ToArray())
        {
            var v = Find(key);
            if (!t.Busy && (!Online || v == null || Math.Abs(v.Volume - t.Target) < 0.5 || Environment.TickCount64 >= t.Deadline))
                targets.Remove(key);
        }
        foreach (var p in Pads)
        {
            var v = Find(p.InputKey);
            p.InputTitle = v?.Title ?? (p.InputKey == "" ? "—" : "Вход недоступен"); p.CanSend = Online && v != null; p.CurrentVolume = Online ? v?.Volume ?? 0 : 0;
            if (p.InputKey == "") p.SetVisualState("Не назначен", Brushes.Gray);
            else if (!Online) p.SetVisualState("Нет связи", Brushes.Orange);
            else if (v == null) p.SetVisualState("Нет входа", Brushes.Blue);
            else if (v.Muted) p.SetVisualState("Mute", Brushes.MediumPurple);
            else if (targets.ContainsKey(v.Key)) p.SetVisualState("Переход", Brushes.Goldenrod);
            else if (v.Volume > 0.5) p.SetVisualState("Включён", Brushes.LimeGreen);
            else p.SetVisualState("Выключен", Brushes.IndianRed);
        }
        Paint(false);
    }
    private void TogglePad(object sender, RoutedEventArgs e) => Request((PadMapping)((Button)sender).Tag, null);
    private void PadOnButton_Click(object sender, RoutedEventArgs e) => Request((PadMapping)((Button)sender).Tag, true);
    private void PadOffButton_Click(object sender, RoutedEventArgs e) => Request((PadMapping)((Button)sender).Tag, false);
    private async void Request(PadMapping pad, bool? on)
    {
        var key = pad.InputKey;
        if (!Online || Find(key) is not { } input || _closing)
        {
            BottomStatus.Text = "Команда отменена. Проверьте vMix и назначение входа."; return;
        }
        if (!targets.TryGetValue(key, out var t)) targets[key] = t = new Intent { Target = input.Volume };
        t.Target = (on ?? (t.Target <= 0.5)) ? pad.TargetVolume : 0;
        t.FadeMs = pad.FadeMs;
        t.Revision++;
        if (t.Busy) return;
        t.Busy = true;
        var version = generation;
        try
        {
            while (true)
            {
                var rev = t.Revision;
                var value = t.Target.ToString("0.##", CultureInfo.InvariantCulture) + "," + t.FadeMs;
                Render();
                using var response = await _http.GetAsync(api + "?Function=SetVolumeFade&Input=" + Uri.EscapeDataString(key) + "&Value=" + Uri.EscapeDataString(value));
                response.EnsureSuccessStatusCode();
                if (version != generation || _closing) return;
                AddMidiLog(input.Title + " · SetVolumeFade " + value);
                if (rev == t.Revision) { t.Deadline = t.FadeMs + Environment.TickCount64 + 1000; break; }
                if (!Online || Find(key) == null) throw new IOException("Состояние устарело");
            }
        }
        catch (Exception ex)
        {
            if (version == generation && !_closing) { targets.Remove(key); AddMidiLog(ex.Message); BottomStatus.Text = ex.Message; }
        }
        finally { t.Busy = false; Render(); }
    }
    private record Settings(string Api, List<PadSettings> Pads);
    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!PadsGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !PadsGrid.CommitEdit(DataGridEditingUnit.Row, true))
                throw new InvalidDataException("Исправьте значение в таблице");
            if (!SetUrl(VmixUrlBox.Text)) return;
            var settings = new Settings(api, Pads.Select(p => new PadSettings { PadNumber = p.PadNumber, Note = p.Note, InputKey = p.InputKey, FadeMs = p.FadeMs, TargetVolume = p.TargetVolume }).ToList());
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath + ".tmp", JsonSerializer.Serialize(settings));
            File.Move(_settingsPath + ".tmp", _settingsPath, true);
            BottomStatus.Text = "Настройки сохранены";
        }
        catch (Exception ex) { BottomStatus.Text = ex.Message; }
    }
    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var json = File.ReadAllText(_settingsPath);
            var s = json.TrimStart().StartsWith("[") ? new Settings(api, JsonSerializer.Deserialize<List<PadSettings>>(json)!) : JsonSerializer.Deserialize<Settings>(json)!;
            if (!SetUrl(s.Api)) return;
            VmixUrlBox.Text = api;
            foreach (var entry in s.Pads)
            {
                if (Pads.FirstOrDefault(x => x.PadNumber == entry.PadNumber) is not { } p) continue;
                if (!string.IsNullOrEmpty(entry.InputKey)) Choice(entry.InputKey, "Ожидание · " + entry.InputKey);
                p.InputKey = entry.InputKey ?? ""; p.FadeMs = entry.FadeMs; p.TargetVolume = entry.TargetVolume;
            }
        }
        catch (Exception ex) { AddMidiLog(ex.Message); }
    }
}



