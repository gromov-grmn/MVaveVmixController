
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

namespace MVaveVmixController
{
    public partial class MainWindow : Window
    {
        public ObservableCollection<PadMapping> Pads { get; } = new();
        public ObservableCollection<VmixInput> AvailableInputs { get; } = new();

        private HttpClient _http = new();
        private readonly DispatcherTimer _pollTimer = new();
        private readonly HashSet<int> _heldNotes = new();


        private MidiIn? _midiIn;
        private MidiOut? _midiOut;

        private bool _isPolling;
        private bool _closing;

        private string _settingsPath =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "MVaveVmixController",
                "pad-mappings.json");

        // Подтверждённая физическая раскладка.
        private readonly int[] _padNotes =
        {
            39, 38, 37, 36,
            43, 42, 41, 40,
            47, 46, 45, 44,
            51, 50, 49, 48
        };

        public MainWindow() : this(false) { }
        internal MainWindow(bool testing)
        {
            InitializeComponent();
            var bounds=SystemParameters.WorkArea;
            Width=Math.Min(Width,bounds.Width);
            Height=Math.Min(Height,bounds.Height);
            LayoutRoot.SizeChanged+=(_,e)=>{
                var mode=e.NewSize.Height<655?Visibility.Collapsed:Visibility.Visible;
                Legend.Visibility=Subtitle.Visibility=PadHelp.Visibility=mode;
            };

            DataContext = this;

            Choices.Add(new VmixInput { Title = "— Не назначен —" }); CreatePads();
            if (!testing)
            {
                LoadSettings();
                RefreshMidiDevices();
            }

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
                    StateText = "Не назначен"
                });
            }
        }

        // =========================================================
        // MIDI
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


    }

    // =============================================================
    // МОДЕЛИ ДАННЫХ
    // =============================================================

    public class MidiDeviceItem
    {
        public string Display => Name; public override string ToString() => Display; public int Id { get; set; }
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
            set { if (_title == value) return; SetField(ref _title, value); PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(nameof(Display))); }
        }

        public string Type
        {
            get => _type;
            set => SetField(ref _type, value);
        }

        public string Display => Title; public override string ToString() => Display; public string Key { get; set; } = "";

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

        private string _inputTitle = "—";
        private bool _canSend;
        public string InputTitle
        {
            get => _inputTitle;
            set { if (_inputTitle != value) { _inputTitle=value; OnPropertyChanged(nameof(InputTitle)); } }
        }
        public bool CanSend
        {
            get => _canSend;
            set { if (_canSend != value) { _canSend=value; OnPropertyChanged(nameof(CanSend)); } }
        }
        private string _inputKey = "";
        private int _fadeMs = 700;
        private double _targetVolume = 100;
        private double _currentVolume;
        private string _stateText = "Не назначен";
        private Brush _indicatorBrush = Brushes.Gray;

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
                double newValue = double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0;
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
                double newValue = double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0;
                if (Math.Abs(_currentVolume - newValue) < 0.001)
                    return;

                _currentVolume = newValue;
                OnPropertyChanged(nameof(CurrentVolume));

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
        public void SetVisualState(string text, Brush brush)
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



