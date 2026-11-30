using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using FrameCore.Overlay;

namespace FrameCore.ViewModels;

/// <summary>One selectable overlay value in the editor.</summary>
public sealed class OverlayMetricOption : INotifyPropertyChanged
{
    private readonly Action<OverlayMetric, bool> _changed;
    private bool _isOn;

    public OverlayMetricOption(OverlayMetric metric, string title, string hint, bool isOn, Action<OverlayMetric, bool> changed)
    {
        Metric = metric;
        Title = title;
        Hint = hint;
        _isOn = isOn;
        _changed = changed;
    }

    public OverlayMetric Metric { get; }
    public string Title { get; }
    public string Hint { get; }

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            _isOn = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOn)));
            _changed(Metric, value);
        }
    }

    internal void SetSilently(bool value)
    {
        if (_isOn == value) return;
        _isOn = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOn)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record OverlayMonitorOption(string Device, string Label);

/// <summary>
/// The overlay editor panel. Every change is applied to the real overlay immediately (live) through
/// <see cref="OverlayController.ApplySettings"/> and persisted shortly afterwards.
/// </summary>
public sealed class OverlayEditorViewModel : INotifyPropertyChanged
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private readonly OverlayController _ctl;
    private OverlaySettings _s;
    private string? _capture;   // "toggle" | "edit" while waiting for a key combination

    public OverlayEditorViewModel(OverlayController controller)
    {
        _ctl = controller;
        _s = controller.Settings;
        controller.PropertyChanged += OnControllerChanged;
        controller.SettingsChanged += s => { _s = s.Clone(); RaiseAll(); };

        Metrics = new ObservableCollection<OverlayMetricOption>(new[]
        {
            Opt(OverlayMetric.Fps, "FPS", "Aktuelle Bildrate (gleitendes 5-Sekunden-Fenster)."),
            Opt(OverlayMetric.AverageFps, "Ø FPS", "Durchschnitt seit Beginn der Boost-Sitzung."),
            Opt(OverlayMetric.OnePercentLow, "1 % Low", "Bildrate der langsamsten 1 % aller Frames."),
            Opt(OverlayMetric.PointOnePercentLow, "0,1 % Low", "Bildrate der langsamsten 0,1 % aller Frames."),
            Opt(OverlayMetric.FrameTime, "Frametime", "Durchschnittliche Zeit pro Frame in Millisekunden."),
            Opt(OverlayMetric.FrameTimeGraph, "Frametime-Diagramm", "Verlauf der letzten Frames – Ruckler sind als Spitzen sichtbar."),
            Opt(OverlayMetric.CpuUsage, "CPU-Auslastung", "Auslastung aller Prozessorkerne."),
            Opt(OverlayMetric.GpuUsage, "GPU-Auslastung", "3D-Auslastung der Grafikkarte, auf der nanos world rendert."),
            Opt(OverlayMetric.CpuTemperature, "CPU-Temperatur", "ACPI-Thermalzone von Windows. Viele Desktop-Mainboards stellen keine bereit – dann bleibt der Wert leer."),
            Opt(OverlayMetric.GpuTemperature, "GPU-Temperatur", "Vom Grafiktreiber gemeldet (AMD ADLX, NVIDIA NVML). Ohne Treiberschnittstelle leer."),
            Opt(OverlayMetric.CpuClock, "CPU-Takt", "Effektiver durchschnittlicher Prozessortakt."),
            Opt(OverlayMetric.GpuClock, "GPU-Takt", "Aktueller Grafikkartentakt, sofern der Treiber ihn meldet."),
            Opt(OverlayMetric.RamUsage, "RAM-Auslastung", "Belegter / gesamter Arbeitsspeicher."),
            Opt(OverlayMetric.VramUsage, "VRAM-Auslastung", "Belegter / gesamter Grafikspeicher."),
            Opt(OverlayMetric.BoostStatus, "Boost-Status", "Zeigt, ob der Boost gerade aktiv ist.")
        });
        RebuildMonitors();

        OpenCommand = new RelayCommand(() => IsOpen = true);
        CloseCommand = new RelayCommand(() => { IsOpen = false; CancelCapture(); });
        ResetCommand = new RelayCommand(() => _ctl.ResetSettings());
        SetAnchorCommand = new RelayCommand(p =>
        {
            if (p is string name && Enum.TryParse(name, out OverlayAnchor a)) Change(s =>
            {
                s.Anchor = a;
                // Presets sit a comfortable 16 DIP away from the edges they touch; centred axes use 0.
                s.OffsetX = (int)a % 3 == 1 ? 0 : 16;
                s.OffsetY = (int)a / 3 == 1 ? 0 : 16;
            });
        });
        SetColorCommand = new RelayCommand(p =>
        {
            if (p is not string spec) return;
            var parts = spec.Split(':');
            if (parts.Length != 2 || !OverlaySettings.TryParseColor(parts[1], out _)) return;
            string c = OverlaySettings.NormalizeColor(parts[1]);
            Change(s =>
            {
                switch (parts[0])
                {
                    case "text": s.TextColor = c; break;
                    case "accent": s.AccentColor = c; break;
                    case "bg": s.BackgroundColor = c; break;
                }
            });
        });
        CaptureHotkeyCommand = new RelayCommand(p =>
        {
            _capture = p as string;
            Raise(nameof(IsCapturingToggle));
            Raise(nameof(IsCapturingEdit));
            Raise(nameof(ToggleHotkeyText));
            Raise(nameof(EditHotkeyText));
        });
        ToggleEditModeCommand = new RelayCommand(() => _ctl.EditMode = !_ctl.EditMode);
    }

    private OverlayMetricOption Opt(OverlayMetric m, string title, string hint) =>
        new(m, title, hint, _s.Shows(m), (metric, on) => Change(s =>
        {
            s.Metrics.Remove(metric);
            if (on) s.Metrics.Add(metric);
        }));

    // ------------------------------------------------------------------ panel
    private bool _isOpen;
    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value) return;
            _isOpen = value;
            Raise();
            if (value) { _ctl.RefreshMonitors(); RebuildMonitors(); }
            else if (_ctl.EditMode) _ctl.EditMode = false;
        }
    }

    public ICommand OpenCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand SetAnchorCommand { get; }
    public ICommand SetColorCommand { get; }
    public ICommand CaptureHotkeyCommand { get; }
    public ICommand ToggleEditModeCommand { get; }

    public OverlaySettings CurrentSettings => _s.Clone();

    /// <summary>Raised (UI thread) whenever the settings changed – the window updates its live preview.</summary>
    public event Action? PreviewInvalidated;

    // ------------------------------------------------------------------ controller pass-through
    public bool Enabled { get => _ctl.Enabled; set => _ctl.Enabled = value; }
    public bool DesktopPreview { get => _ctl.DesktopPreview; set => _ctl.DesktopPreview = value; }
    public bool EditMode { get => _ctl.EditMode; set => _ctl.EditMode = value; }
    public string DisplayModeText => _ctl.DisplayModeText;
    public string DisplayModeEffectText => _ctl.DisplayModeEffectText;
    public bool ShowExclusiveFullscreenHint => _ctl.ShowExclusiveFullscreenHint;
    public string HotkeyError => _ctl.HotkeyError;
    public bool HasHotkeyError => !string.IsNullOrEmpty(_ctl.HotkeyError);
    public string TargetMonitorText => _ctl.TargetMonitorText;
    public string FrameGenerationText => _ctl.FrameGeneration switch
    {
        true => "Frame Generation ist in nanos world aktiv – die FPS enthalten generierte Frames. Native und generierte Frames " +
                "lassen sich über die Windows-Present-Ereignisse nicht unterscheiden.",
        false => "Frame Generation ist in nanos world aus – alle gezählten Frames werden vom Spiel gerendert.",
        _ => ""
    };

    private void OnControllerChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(OverlayController.Enabled): Raise(nameof(Enabled)); break;
            case nameof(OverlayController.DesktopPreview): Raise(nameof(DesktopPreview)); break;
            case nameof(OverlayController.EditMode): Raise(nameof(EditMode)); break;
            case nameof(OverlayController.DisplayMode):
            case nameof(OverlayController.DisplayModeText): Raise(nameof(DisplayModeText)); break;
            case nameof(OverlayController.DisplayModeEffectText): Raise(nameof(DisplayModeEffectText)); break;
            case nameof(OverlayController.ShowExclusiveFullscreenHint): Raise(nameof(ShowExclusiveFullscreenHint)); break;
            case nameof(OverlayController.HotkeyError): Raise(nameof(HotkeyError)); Raise(nameof(HasHotkeyError)); break;
            case nameof(OverlayController.TargetMonitorText): Raise(nameof(TargetMonitorText)); break;
            case nameof(OverlayController.FrameGeneration): Raise(nameof(FrameGenerationText)); break;
            case nameof(OverlayController.Monitors): RebuildMonitors(); break;
            case nameof(OverlayController.RtssStatusText): Raise(nameof(RtssStatusText)); break;
            case nameof(OverlayController.IsRtssActive): Raise(nameof(IsRtssActive)); break;
        }
    }

    // ------------------------------------------------------------------ position
    public ObservableCollection<OverlayMonitorOption> Monitors { get; } = new();

    private bool _rebuildingMonitors;

    private void RebuildMonitors()
    {
#if DEBUG
        if (FrameCore.Core.DemoMode.IsActive) { UseDemoMonitors(); return; } // screenshot mode: never list the real monitors of this PC
#endif
        var wanted = new List<OverlayMonitorOption> { new("", "Automatisch – Bildschirm von nanos world") };
        wanted.AddRange(_ctl.Monitors.Select(m => new OverlayMonitorOption(m.Device, m.Label)));
        if (wanted.SequenceEqual(Monitors)) return;
        // Clearing the list makes the ListBox write an empty selection back – that must not change the setting.
        _rebuildingMonitors = true;
        try
        {
            Monitors.Clear();
            foreach (var o in wanted) Monitors.Add(o);
        }
        finally { _rebuildingMonitors = false; }
        Raise(nameof(SelectedMonitor));
    }

#if DEBUG
    /// <summary>Design preview / README screenshots: neutral example monitors instead of the developer's real setup.</summary>
    internal void UseDemoMonitors()
    {
        _rebuildingMonitors = true;
        try
        {
            Monitors.Clear();
            Monitors.Add(new OverlayMonitorOption("", "Automatisch – Bildschirm von nanos world"));
            Monitors.Add(new OverlayMonitorOption("DEMO1", "Bildschirm 1 · 2560 × 1440 · 144 Hz · 100 % (Hauptbildschirm, Demo)"));
            Monitors.Add(new OverlayMonitorOption("DEMO2", "Bildschirm 2 · 1920 × 1080 · 60 Hz · 100 % (Demo)"));
        }
        finally { _rebuildingMonitors = false; }
        Raise(nameof(SelectedMonitor));
    }
#endif

    public string SelectedMonitor
    {
        get => _s.MonitorDevice ?? "";
        set
        {
            if (_rebuildingMonitors || value is null) return;
            Change(s => s.MonitorDevice = value.Length == 0 ? null : value);
        }
    }

    public string AnchorName => _s.Anchor.ToString();
    public double OffsetX { get => _s.OffsetX; set => Change(s => s.OffsetX = Math.Round(value, 1)); }
    public double OffsetY { get => _s.OffsetY; set => Change(s => s.OffsetY = Math.Round(value, 1)); }
    public bool SnapToEdges { get => _s.SnapToEdges; set => Change(s => s.SnapToEdges = value); }
    public bool Locked { get => _s.Locked; set => Change(s => s.Locked = value); }

    // ------------------------------------------------------------------ RTSS (optional)
    /// <summary>Opt-in: overlay text through a running RivaTuner Statistics Server (also in exclusive full screen).</summary>
    public bool UseRtss { get => _s.UseRtss; set => Change(s => s.UseRtss = value); }
    public string RtssStatusText => _ctl.RtssStatusText;
    public bool IsRtssActive => _ctl.IsRtssActive;

    // ------------------------------------------------------------------ look
    public double Scale { get => _s.Scale; set => Change(s => s.Scale = Math.Round(value, 2)); }
    public string ScaleText => (_s.Scale * 100).ToString("F0", De) + " %";
    public double FontSize { get => _s.FontSize; set => Change(s => s.FontSize = Math.Round(value * 2) / 2); }
    public string FontSizeText => _s.FontSize.ToString("0.#", De) + " pt";
    public double BackgroundOpacity { get => _s.BackgroundOpacity; set => Change(s => s.BackgroundOpacity = Math.Round(value)); }
    public string BackgroundOpacityText => _s.BackgroundOpacity.ToString("F0", De) + " %";
    public double BorderThickness { get => _s.BorderThickness; set => Change(s => s.BorderThickness = Math.Round(value * 2) / 2); }
    public string BorderThicknessText => _s.BorderThickness.ToString("0.#", De) + " px";
    public double CornerRadius { get => _s.CornerRadius; set => Change(s => s.CornerRadius = Math.Round(value)); }
    public string CornerRadiusText => _s.CornerRadius.ToString("F0", De) + " px";
    public int RefreshIntervalMs { get => _s.RefreshIntervalMs; set => Change(s => s.RefreshIntervalMs = (int)(Math.Round(value / 50.0) * 50)); }
    public string RefreshText => (1000.0 / _s.RefreshIntervalMs).ToString("0.#", De) + " × pro Sekunde";

    public string TextColor { get => _s.TextColor; set => SetColor(value, (s, c) => s.TextColor = c); }
    public string AccentColor { get => _s.AccentColor; set => SetColor(value, (s, c) => s.AccentColor = c); }
    public string BackgroundColor { get => _s.BackgroundColor; set => SetColor(value, (s, c) => s.BackgroundColor = c); }

    private void SetColor(string value, Action<OverlaySettings, string> apply)
    {
        if (!OverlaySettings.TryParseColor(value, out _)) { RaiseAll(); return; }   // invalid input → show the stored colour again
        string c = OverlaySettings.NormalizeColor(value);
        Change(s => apply(s, c));
    }

    public bool IsVertical { get => _s.Orientation == OverlayOrientation.Vertical; set { if (value) Change(s => s.Orientation = OverlayOrientation.Vertical); } }
    public bool IsHorizontal { get => _s.Orientation == OverlayOrientation.Horizontal; set { if (value) Change(s => s.Orientation = OverlayOrientation.Horizontal); } }
    public bool IsDetailed { get => _s.Density == OverlayDensity.Detailed; set { if (value) Change(s => s.Density = OverlayDensity.Detailed); } }
    public bool IsCompact { get => _s.Density == OverlayDensity.Compact; set { if (value) Change(s => s.Density = OverlayDensity.Compact); } }

    // ------------------------------------------------------------------ content
    public ObservableCollection<OverlayMetricOption> Metrics { get; }

    // ------------------------------------------------------------------ shortcuts
    public bool IsCapturingToggle => _capture == "toggle";
    public bool IsCapturingEdit => _capture == "edit";
    public bool IsCapturing => _capture is not null;
    public string ToggleHotkeyText => IsCapturingToggle ? "Tastenkombination drücken …" : Display(_s.ToggleHotkey);
    public string EditHotkeyText => IsCapturingEdit ? "Tastenkombination drücken …" : Display(_s.EditHotkey);

    private static string Display(string hotkey) => HotkeyGesture.TryParse(hotkey, out var g) ? g.DisplayText : hotkey;

    private string _captureHint = "";
    public string CaptureHint { get => _captureHint; private set { _captureHint = value; Raise(); } }

    /// <summary>
    /// Called by the window's PreviewKeyDown while a shortcut is being recorded. Returns true when the key was consumed.
    /// Escape cancels; a combination needs Strg/Alt/Win or an F-key (Strg+Alt is AltGr on German keyboards).
    /// </summary>
    public bool HandleCaptureKey(ModifierKeys modifiers, Key key)
    {
        if (_capture is null) return false;
        if (key == Key.Escape) { CancelCapture(); return true; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return true;   // wait for the actual key
        var g = HotkeyGesture.FromKeyEvent(modifiers, key);
        if (g is null)
        {
            CaptureHint = "Bitte Strg, Alt oder Win mit einer Taste kombinieren (oder eine F-Taste). Strg + Alt ist nicht möglich (AltGr).";
            return true;
        }
        string which = _capture;
        string text = g.Value.ToString();
        if ((which == "toggle" && text == _s.EditHotkey) || (which == "edit" && text == _s.ToggleHotkey))
        {
            CaptureHint = "Diese Kombination ist bereits für die andere Aktion vergeben.";
            return true;
        }
        if (ReservedHotkey?.Invoke() is { } reserved && string.Equals(reserved, text, StringComparison.OrdinalIgnoreCase))
        {
            CaptureHint = "Diese Kombination ist für die Notabschaltung vergeben.";
            return true;
        }
        _capture = null;
        CaptureHint = "";
        Change(s => { if (which == "toggle") s.ToggleHotkey = text; else s.EditHotkey = text; });
        return true;
    }

    /// <summary>Shortcut that belongs to another feature (Elite emergency stop) – refused here.</summary>
    public Func<string?>? ReservedHotkey { get; set; }

    /// <summary>Ends a running shortcut recording (settings panel closed).</summary>
    public void CancelHotkeyCapture() => CancelCapture();

    private void CancelCapture()
    {
        if (_capture is null) return;
        _capture = null;
        CaptureHint = "";
        RaiseAll();
    }

    // ------------------------------------------------------------------ apply
    private void Change(Action<OverlaySettings> edit)
    {
        var s = _s.Clone();
        edit(s);
        s.Sanitize();
        _s = s;
        _ctl.ApplySettings(s);   // raises SettingsChanged → RaiseAll
    }

    private void RaiseAll()
    {
        foreach (var m in Metrics) m.SetSilently(_s.Shows(m.Metric));
        Raise(string.Empty);
        PreviewInvalidated?.Invoke();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
