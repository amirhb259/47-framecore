using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using FrameCore.Core;

namespace FrameCore.Overlay;

/// <summary>
/// Owns the in-game overlay: decides when it is visible, on which monitor and where, keeps it above the game, reacts to
/// foreground changes, global shortcuts and display changes, and persists the user's settings. UI thread only.
///
/// Visibility rule: the overlay is shown only while (a) a boost session measures nanos world and the game window is in the
/// foreground and not minimised, or (b) the user explicitly enabled the desktop preview, or (c) the user is editing the
/// overlay. It never runs a timer or reads anything while hidden.
/// </summary>
public sealed class OverlayController : INotifyPropertyChanged, IDisposable
{
    private const string Src = "Overlay";
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan ModeCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IniReadInterval = TimeSpan.FromSeconds(15);

    private readonly BoosterConfig _cfg;
    private readonly Func<bool> _boostActive;
    private readonly Func<int> _gamePid;
    private readonly OverlayDataSource _data;
    private readonly DispatcherTimer _tick;
    private readonly DispatcherTimer _saveTimer;
    private readonly OverlayNative.WinEventProc _winEventProc;   // kept alive: the hooks call into it
    private readonly IntPtr _foregroundHook, _minimizeHook;
    private GlobalHotkeys? _hotkeys;
    private OverlayWindow? _window;
    private OverlaySettings _settings;
    private IReadOnlyList<DisplayMonitor> _monitors = Array.Empty<DisplayMonitor>();
    private IntPtr _gameHwnd;
    private int _gameHwndPid;
    private GameVideoSettings? _gameVideo;
    private DateTime _gameVideoReadUtc;
    private DateTime _modeCheckUtc;
    private PxRect _lastPlacementMonitor;
    private PxRect _lastGameBounds;
    private bool _disposed;
    private bool? _fsoDisabled;           // full-screen optimizations of the game exe (null = unknown)
    private int _fsoPid;
    private IntPtr _locationHook;          // game window moved/resized/mode change (hooked per game process)
    private int _locationHookPid;
    private bool _locationPending;
    private readonly RtssOsdClient _rtss = new();
    private bool _rtssFeeding;             // our text is currently in RTSS' OSD slot
    private bool? _rtssAvailable;          // cached availability (re-checked every RtssProbeInterval)
    private DateTime _rtssProbeUtc;
    private string? _rtssLastText;
    private static readonly TimeSpan RtssProbeInterval = TimeSpan.FromSeconds(3);

    public OverlayController(BoosterConfig cfg, Func<MetricsSnapshot?> snapshot, Func<bool> boostActive, Func<int> gamePid)
    {
        _cfg = cfg;
        _boostActive = boostActive;
        _gamePid = gamePid;
        _settings = (cfg.Overlay ?? new OverlaySettings()).Sanitize().Clone();
        _enabled = cfg.EnableOverlay;
        _data = new OverlayDataSource(snapshot, boostActive,
            () => TimeSpan.FromMilliseconds(Math.Max(3000, _cfg.MonitorIntervalMs * 3)));

        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(_settings.RefreshIntervalMs) };
        _tick.Tick += (_, _) => OnTick();
        _saveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SaveDelay };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };

        _winEventProc = OnWinEvent;
        try
        {
            uint flags = OverlayNative.WINEVENT_OUTOFCONTEXT | OverlayNative.WINEVENT_SKIPOWNPROCESS;
            _foregroundHook = OverlayNative.SetWinEventHook(OverlayNative.EVENT_SYSTEM_FOREGROUND, OverlayNative.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventProc, 0, 0, flags);
            _minimizeHook = OverlayNative.SetWinEventHook(OverlayNative.EVENT_SYSTEM_MINIMIZESTART, OverlayNative.EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero, _winEventProc, 0, 0, flags);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Vordergrund-Überwachung nicht verfügbar – das Overlay prüft den Vordergrund bei jeder Aktualisierung.", ex);
        }

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        _monitors = DisplayMonitors.Enumerate();
        RegisterHotkeys();
        // A previous instance that crashed may have left its text in RTSS' OSD – free only our own slot.
        if (_rtss.Release()) Log.Info(Src, "Verwaisten RTSS-Overlay-Eintrag einer früheren Sitzung entfernt.");
        Refresh();
    }

    // ================================================================== public state
    private bool _enabled;
    /// <summary>Master switch (persisted as <c>EnableOverlay</c>).</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!Set(ref _enabled, value)) return;
            _cfg.EnableOverlay = value;
            _cfg.Save();
            if (!value) { DesktopPreview = false; EditMode = false; }
            Refresh();
        }
    }

    private bool _desktopPreview;
    /// <summary>Shows the overlay on the desktop without a running game (explicit user choice, not persisted).</summary>
    public bool DesktopPreview
    {
        get => _desktopPreview;
        set { if (Set(ref _desktopPreview, value)) Refresh(); }
    }

    private bool _editMode;
    /// <summary>Overlay accepts mouse/keyboard input for positioning. Not persisted.</summary>
    public bool EditMode
    {
        get => _editMode;
        set
        {
            if (!Set(ref _editMode, value)) return;
            Refresh();
            _window?.SetEditMode(value);
            if (!value) ReturnFocusToGame();
        }
    }

    private bool _isVisible;
    public bool IsOverlayVisible { get => _isVisible; private set => Set(ref _isVisible, value); }

    private GameDisplayMode _displayMode = GameDisplayMode.Unknown;
    public GameDisplayMode DisplayMode
    {
        get => _displayMode;
        private set
        {
            if (!Set(ref _displayMode, value)) return;
            Raise(nameof(DisplayModeText));
            Raise(nameof(ShowExclusiveFullscreenHint));
            Raise(nameof(DisplayModeEffectText));
            if (value == GameDisplayMode.ExclusiveFullscreen)
                Log.Info(Src, "nanos world läuft im echten exklusiven Vollbild (Vollbildoptimierungen aus) – " + DisplayModeEffectText);
        }
    }

    public string DisplayModeText => _displayMode switch
    {
        GameDisplayMode.Windowed => "Fenstermodus",
        GameDisplayMode.Borderless => "Randloses Vollbild",
        GameDisplayMode.OptimizedFullscreen => "Vollbild (Windows-optimiert)",
        GameDisplayMode.ExclusiveFullscreen => "Exklusives Vollbild",
        _ => "noch nicht erkannt"
    };

    public bool ShowExclusiveFullscreenHint => _displayMode == GameDisplayMode.ExclusiveFullscreen;

    /// <summary>Frame generation enabled in nanos world's settings (null = unknown). FPS then include generated frames.</summary>
    public bool? FrameGeneration => _gameVideo?.FrameGeneration;

    private string _hotkeyError = "";
    public string HotkeyError { get => _hotkeyError; private set => Set(ref _hotkeyError, value); }

    private string _targetMonitorText = "";
    public string TargetMonitorText { get => _targetMonitorText; private set => Set(ref _targetMonitorText, value); }

    public IReadOnlyList<DisplayMonitor> Monitors => _monitors;

    /// <summary>Copy of the current settings.</summary>
    public OverlaySettings Settings => _settings.Clone();

    public event Action<OverlaySettings>? SettingsChanged;

    // ================================================================== session hooks
    public void OnSessionStarted()
    {
        _data.ResetSession();
        _gameHwnd = IntPtr.Zero;
        ReadGameVideo(force: true);
        Refresh();
    }

    public void OnSessionEnded()
    {
        _data.ResetSession();
        DisplayMode = GameDisplayMode.Unknown;
        Refresh();
    }

    /// <summary>Applies new settings immediately (live) and saves them shortly afterwards.</summary>
    public void ApplySettings(OverlaySettings settings)
    {
        var s = settings.Clone().Sanitize();
        bool hotkeysChanged = s.ToggleHotkey != _settings.ToggleHotkey || s.EditHotkey != _settings.EditHotkey;
        bool rtssChanged = s.UseRtss != _settings.UseRtss;
        _settings = s;
        _rtssLastText = null;   // colours/metrics may have changed → rewrite the RTSS text on the next refresh
        _tick.Interval = TimeSpan.FromMilliseconds(s.RefreshIntervalMs);
        if (_window is not null)
        {
            _window.View.ApplySettings(s);
            _window.View.EditMode = _editMode;
            if (_isVisible) Render();
        }
        if (hotkeysChanged) RegisterHotkeys();
        if (rtssChanged)
        {
            if (s.UseRtss) RtssAvailable(force: true);
            Log.Info(Src, s.UseRtss ? "RTSS-Overlay eingeschaltet." : "RTSS-Overlay ausgeschaltet.");
            Refresh();
            Raise(nameof(RtssStatusText));
        }
        else if (_rtssFeeding) FeedRtss();
        Place(force: true);
        _saveTimer.Stop();
        _saveTimer.Start();
        SettingsChanged?.Invoke(s.Clone());
    }

    /// <summary>
    /// Data for the editor's preview card: live values while a session measures, otherwise the labelled example values.
    /// </summary>
    public OverlayData ReadPreviewData()
    {
        var d = _data.Read(_settings, _gameVideo?.FrameGeneration);
        return d.Fps is null && !_boostActive() ? OverlayData.Sample : d;
    }

    /// <summary>Restores the defaults (keeps the master switch).</summary>
    public void ResetSettings() => ApplySettings(new OverlaySettings());

    public void RefreshMonitors()
    {
        _monitors = DisplayMonitors.Enumerate();
        Raise(nameof(Monitors));
        Place(force: true);
    }

    // ================================================================== visibility
    private bool ShouldShow(out GameWindowState? game)
    {
        game = null;
        if (_disposed || !_enabled) return false;
        if (_editMode || _desktopPreview) return true;
        if (!_boostActive()) return false;
        game = ReadGameWindow();
        if (ShouldFeedRtss()) return false;   // RTSS draws inside the game – no second overlay window on top
        if (game is not { IsForeground: true, IsMinimized: false }) return false;
        // true exclusive full screen without a second monitor: showing a window would only make the game leave its mode
        return _displayMode != GameDisplayMode.ExclusiveFullscreen || ExclusiveFallbackMonitor() is not null;
    }

    /// <summary>Re-evaluates visibility, creates/hides the window and starts/stops the refresh timer.</summary>
    public void Refresh()
    {
        if (_disposed) return;
        bool show = ShouldShow(out var game);
        if (game is not null) UpdateDisplayMode(game, force: false);
        bool feed = ShouldFeedRtss();
        if (feed)
        {
            FeedRtss();
            feed = ShouldFeedRtss();   // a failed write marks RTSS unavailable → window overlay right away
        }
        if (!feed) StopRtss();
        if (!feed && !show && _settings.UseRtss)
            show = ShouldShow(out _);

        if (show)
        {
            EnsureWindow();
            if (_window is not null)
            {
                if (!_window.IsVisible) _window.Show();
                Render();
                Place(force: true);
                _window.BringToTop();
            }
            else show = false;
        }
        else if (_window is { IsVisible: true }) _window.Hide();

        // One timer for both outputs; it only runs while something is shown.
        if (show || feed) { if (!_tick.IsEnabled) _tick.Start(); }
        else _tick.Stop();
        IsOverlayVisible = show || feed;
    }

    private void OnTick()
    {
        bool show = ShouldShow(out var game);
        bool feed = ShouldFeedRtss();
        // (feed while not yet written = RTSS was busy – just retry below; only a stopped feed needs a full refresh)
        if ((!show && !feed) || show != (_window?.IsVisible == true) || (!feed && _rtssFeeding))
        {
            Refresh();
            return;
        }
        if (game is not null) UpdateDisplayMode(game, force: false);
        if (feed)
        {
            FeedRtss();
            if (!ShouldFeedRtss()) { Refresh(); return; }   // RTSS went away → window overlay
        }
        if (!show) return;
        Render();
        Place(force: false);
        if (game is { IsForeground: true }) _window?.BringToTop();
    }

    // ================================================================== RTSS (optional, opt-in)
    /// <summary>
    /// RTSS gets the overlay text while: the overlay is on, the user opted in, a boost measures the running game, nobody
    /// edits or previews the overlay (that uses the window) and RTSS is running.
    /// </summary>
    private bool ShouldFeedRtss()
    {
        if (_disposed || !_enabled || !_settings.UseRtss || _editMode || _desktopPreview) return false;
        if (!_boostActive() || _gamePid() <= 0) return false;
        return RtssAvailable();
    }

    /// <summary>Cheap probe (open + close of RTSS' shared memory), cached for a few seconds.</summary>
    private bool RtssAvailable(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && _rtssAvailable is bool known && now - _rtssProbeUtc < RtssProbeInterval) return known;
        _rtssProbeUtc = now;
        bool available = _rtss.IsAvailable();
        if (_rtssAvailable != available)
        {
            _rtssAvailable = available;
            Log.Info(Src, available ? "RivaTuner Statistics Server erkannt." : "RivaTuner Statistics Server läuft nicht.");
            Raise(nameof(RtssStatusText));
        }
        return available;
    }

    private DateTime _rtssWriteUtc;

    private void FeedRtss()
    {
        var d = _data.Read(_settings, _gameVideo?.FrameGeneration);
        string text = RtssOsdFormatter.Format(d, _settings);
        var now = DateTime.UtcNow;
        // Unchanged text: rewrite only every few seconds (re-claims the slot if RTSS was restarted meanwhile).
        if (_rtssFeeding && text == _rtssLastText && now - _rtssWriteUtc < RtssProbeInterval) return;
        switch (_rtss.Write(text))
        {
            case RtssWriteResult.Written:
                _rtssLastText = text;
                _rtssWriteUtc = now;
                SetRtssFeeding(true);
                break;
            case RtssWriteResult.Busy:
                break;   // RTSS holds its lock – next refresh
            default:
                _rtssAvailable = false;
                _rtssProbeUtc = now;
                SetRtssFeeding(false);
                Raise(nameof(RtssStatusText));
                break;
        }
    }

    private void StopRtss()
    {
        if (!_rtssFeeding) return;
        _rtss.Release();
        _rtssLastText = null;
        SetRtssFeeding(false);
    }

    private void SetRtssFeeding(bool value)
    {
        if (_rtssFeeding == value) return;
        _rtssFeeding = value;
        Log.Info(Src, value ? "Overlay wird über RTSS im Spiel angezeigt." : "RTSS-Overlay beendet.");
        Raise(nameof(IsRtssActive));
        Raise(nameof(RtssStatusText));
        Raise(nameof(DisplayModeEffectText));
    }

    /// <summary>State of the optional RTSS output (settings and editor).</summary>
    public string RtssStatusText =>
        !_settings.UseRtss ? "Aus – das Overlay-Fenster von 47 FRAMECORE wird verwendet."
        : _rtssFeeding ? "Verbunden – RTSS zeichnet das Overlay im Spiel."
        : _rtssAvailable == true ? "RTSS läuft – das Overlay erscheint dort, sobald ein Boost misst."
        : "RTSS läuft nicht – bis dahin wird das Overlay-Fenster von 47 FRAMECORE verwendet.";

    public bool IsRtssActive => _rtssFeeding;

    private void Render()
    {
        if (_window is null) return;
        var d = _data.Read(_settings, _gameVideo?.FrameGeneration);
        // Desktop preview / editing without live measurements: fixed example values, clearly labelled as such.
        if ((_desktopPreview || _editMode) && d.Fps is null && !_boostActive()) d = OverlayData.Sample;
        _window.View.Update(d);
    }

    private void EnsureWindow()
    {
        if (_window is not null) return;
        try
        {
            var w = new OverlayWindow();
            w.View.ApplySettings(_settings);
            w.PositionCommitted += OnPositionCommitted;
            w.EditFinished += () => EditMode = false;
            w.SnapDuringDrag = SnapDuringDrag;
            w.SizeChanged += (_, _) => Place(force: true);
            w.Closed += (_, _) => { if (ReferenceEquals(_window, w)) _window = null; };
            _window = w;
            w.SetEditMode(_editMode);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Overlay-Fenster konnte nicht erstellt werden.", ex);
            _window = null;
        }
    }

    // ================================================================== placement
    private DisplayMonitor? TargetMonitor()
    {
        if (_monitors.Count == 0) _monitors = DisplayMonitors.Enumerate();
        // True exclusive full screen: never on the game's monitor (a window on top would knock the game out of exclusive
        // mode) – a second monitor shows the overlay instead.
        if (_displayMode == GameDisplayMode.ExclusiveFullscreen && !_editMode && !_desktopPreview) return ExclusiveFallbackMonitor();
        if (_settings.HasCustomMonitor)
        {
            var chosen = _monitors.FirstOrDefault(m => string.Equals(m.Device, _settings.MonitorDevice, StringComparison.OrdinalIgnoreCase));
            if (chosen is not null) return chosen;
        }
        var game = _gameHwnd != IntPtr.Zero ? DisplayMonitors.FromWindow(_gameHwnd, _monitors) : null;
        return game ?? _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();
    }

    private void Place(bool force)
    {
        if (_window is null || !_window.IsVisible) return;
        var mon = TargetMonitor();
        if (mon is null) return;
        var rect = _window.CurrentRect();
        if (rect.IsEmpty) return;
        if (!force && _editMode) return;   // never fight the user while dragging
        // Moves only when the target changed (resolution, monitor, DPI, size) – otherwise this is a no-op.
        var (x, y) = OverlayPlacement.Compute(mon.Bounds, rect.Width, rect.Height, _settings.Anchor, _settings.OffsetX, _settings.OffsetY, mon.DpiScale);
        if (x != rect.Left || y != rect.Top) _window.MoveTo(x, y);
        _lastPlacementMonitor = mon.Bounds;
        TargetMonitorText = mon.Label;
    }

    private (int X, int Y) SnapDuringDrag(int x, int y, int w, int h)
    {
        var mons = _monitors.Select(m => m.Bounds).ToList();
        int idx = OverlayPlacement.IndexOfBestMonitor(mons, PxRect.FromSize(x, y, w, h));
        if (idx < 0) return (x, y);
        var mon = _monitors[idx];
        if (_settings.SnapToEdges)
            (x, y) = OverlayPlacement.Snap(mon.Bounds, x, y, w, h, (int)Math.Round(OverlayPlacement.SnapDistanceDip * mon.DpiScale));
        return OverlayPlacement.Clamp(mon.Bounds, x, y, w, h);
    }

    private void OnPositionCommitted(PxRect rect)
    {
        var mons = _monitors.Select(m => m.Bounds).ToList();
        int idx = OverlayPlacement.IndexOfBestMonitor(mons, rect);
        if (idx < 0) return;
        var mon = _monitors[idx];
        var (anchor, ox, oy) = OverlayPlacement.FromPosition(mon.Bounds, rect.Left, rect.Top, rect.Width, rect.Height, mon.DpiScale);
        var s = _settings.Clone();
        s.Anchor = anchor;
        s.OffsetX = ox;
        s.OffsetY = oy;
        var auto = TargetMonitorForAuto();
        // Dragged onto another monitor than the automatic one → remember that monitor explicitly.
        if (s.HasCustomMonitor || auto is null || auto.Device != mon.Device) s.MonitorDevice = mon.Device;
        ApplySettings(s);
    }

    /// <summary>
    /// Safe alternative for true exclusive full screen: a monitor other than the game's – the chosen monitor if it is not the
    /// game's, else the primary, else any other. Null on a single-monitor system (the overlay then stays hidden).
    /// </summary>
    private DisplayMonitor? ExclusiveFallbackMonitor()
    {
        if (_monitors.Count < 2) return null;
        var game = _gameHwnd != IntPtr.Zero ? DisplayMonitors.FromWindow(_gameHwnd, _monitors) : null;
        bool NotGame(DisplayMonitor m) => game is null || !string.Equals(m.Device, game.Device, StringComparison.OrdinalIgnoreCase);
        if (_settings.HasCustomMonitor)
        {
            var chosen = _monitors.FirstOrDefault(m => string.Equals(m.Device, _settings.MonitorDevice, StringComparison.OrdinalIgnoreCase));
            if (chosen is not null && NotGame(chosen)) return chosen;
        }
        return _monitors.FirstOrDefault(m => m.IsPrimary && NotGame(m)) ?? _monitors.FirstOrDefault(NotGame);
    }

    /// <summary>What the overlay does in the current display mode (dashboard / editor text).</summary>
    public string DisplayModeEffectText => _displayMode switch
    {
        GameDisplayMode.ExclusiveFullscreen when _rtssFeeding =>
            "Echtes exklusives Vollbild: RTSS zeichnet das Overlay im Spiel.",
        GameDisplayMode.ExclusiveFullscreen when ExclusiveFallbackMonitor() is { } m =>
            $"Echtes exklusives Vollbild: Das Overlay erscheint auf {m.Label}, nicht über dem Spiel.",
        GameDisplayMode.ExclusiveFullscreen =>
            "Echtes exklusives Vollbild: Über dem Spiel ist kein externes Overlay möglich – es bleibt ausgeblendet.",
        GameDisplayMode.OptimizedFullscreen => "Vollbild mit Windows-Vollbildoptimierung: Overlay über dem Spiel.",
        GameDisplayMode.Borderless => "Randloses Vollbild: Overlay über dem Spiel.",
        GameDisplayMode.Windowed => "Fenstermodus: Overlay über dem Spiel.",
        _ => "Anzeigemodus noch nicht erkannt."
    };

    private DisplayMonitor? TargetMonitorForAuto()
    {
        var game = _gameHwnd != IntPtr.Zero ? DisplayMonitors.FromWindow(_gameHwnd, _monitors) : null;
        return game ?? _monitors.FirstOrDefault(m => m.IsPrimary);
    }

    // ================================================================== game window / display mode
    private GameWindowState? ReadGameWindow()
    {
        int pid = _gamePid();
        if (pid <= 0) { _gameHwnd = IntPtr.Zero; return null; }
        EnsureLocationHook(pid);
        if (_gameHwnd == IntPtr.Zero || _gameHwndPid != pid || !OverlayNative.IsWindow(_gameHwnd))
        {
            _gameHwnd = GameWindows.FindMainWindow(pid);
            _gameHwndPid = pid;
        }
        var state = GameWindows.Read(_gameHwnd);
        if (state is not null && state.Bounds != _lastGameBounds)
        {
            _lastGameBounds = state.Bounds;   // resolution / monitor change of the game → re-place on the next render
            _lastPlacementMonitor = default;
        }
        return state;
    }

    private void UpdateDisplayMode(GameWindowState game, bool force)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _modeCheckUtc < ModeCheckInterval) return;
        _modeCheckUtc = now;
        ReadGameVideo(force: false);
        if (!game.IsForeground) return;   // the shell state describes the foreground app only
        var mon = DisplayMonitors.FromWindow(game.Hwnd, _monitors);
        DisplayMode = GameWindows.Classify(game, mon?.Bounds, _gameVideo?.FullscreenMode, FullscreenOptimizationsDisabled());
    }

    private DateTime _fsoReadUtc;

    /// <summary>Full-screen optimizations of the running game (cached per process, re-read every 15 s). Read-only.</summary>
    private bool? FullscreenOptimizationsDisabled()
    {
        int pid = _gamePid();
        if (pid <= 0) return null;
        if (pid == _fsoPid && DateTime.UtcNow - _fsoReadUtc < IniReadInterval) return _fsoDisabled;
        _fsoPid = pid;
        _fsoReadUtc = DateTime.UtcNow;
        string? exe = null;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            exe = p.MainModule?.FileName;
        }
        catch (Exception ex) { Log.Debug(Src, "Spielpfad nicht lesbar: " + ex.Message); }
        var before = _fsoDisabled;
        _fsoDisabled = FullscreenOptimizations.AreDisabledFor(exe);
        if (_fsoDisabled != before && _fsoDisabled == true)
            Log.Info(Src, "Vollbildoptimierungen sind für nanos world abgeschaltet – im Vollbild ist echtes exklusives Vollbild möglich.");
        return _fsoDisabled;
    }

    /// <summary>
    /// Location/size changes of the game window (Alt+Tab, resolution or display-mode switch, moved to another monitor):
    /// hooked out-of-context for the game process only, coalesced to one re-placement per dispatcher turn.
    /// </summary>
    private void EnsureLocationHook(int pid)
    {
        if (pid == _locationHookPid) return;
        if (_locationHook != IntPtr.Zero) { OverlayNative.UnhookWinEvent(_locationHook); _locationHook = IntPtr.Zero; }
        _locationHookPid = pid;
        if (pid <= 0) return;
        try
        {
            _locationHook = OverlayNative.SetWinEventHook(OverlayNative.EVENT_OBJECT_LOCATIONCHANGE, OverlayNative.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero, _winEventProc, (uint)pid, 0, OverlayNative.WINEVENT_OUTOFCONTEXT);
        }
        catch (Exception ex) { Log.Debug(Src, "Positions-Überwachung nicht verfügbar: " + ex.Message); }
    }

    private void OnGameWindowMoved()
    {
        if (_locationPending) return;
        _locationPending = true;
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _locationPending = false;
            if (_disposed) return;
            _modeCheckUtc = default;          // display mode may have changed (e.g. borderless ↔ exclusive)
            _lastPlacementMonitor = default;
            Refresh();
        }));
    }

    private void ReadGameVideo(bool force)
    {
        if (!force && DateTime.UtcNow - _gameVideoReadUtc < IniReadInterval) return;
        _gameVideoReadUtc = DateTime.UtcNow;
        var before = _gameVideo?.FrameGeneration;
        _gameVideo = GameVideoSettings.TryRead();
        if (_gameVideo?.FrameGeneration != before) Raise(nameof(FrameGeneration));
    }

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_disposed || idObject != OverlayNative.OBJID_WINDOW) return;
        if (evt == OverlayNative.EVENT_OBJECT_LOCATIONCHANGE)
        {
            if (hwnd == _gameHwnd && hwnd != IntPtr.Zero) OnGameWindowMoved();
            return;
        }
        try
        {
            if (evt == OverlayNative.EVENT_SYSTEM_FOREGROUND && hwnd != IntPtr.Zero && _gamePid() > 0)
            {
                OverlayNative.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == (uint)_gamePid())
                {
                    _gameHwnd = GameWindows.FindMainWindow((int)pid);
                    _gameHwndPid = (int)pid;
                    _modeCheckUtc = default;   // evaluate the display mode right away
                }
            }
            Refresh();
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "WinEvent: " + ex.Message);
        }
    }

    private void ReturnFocusToGame()
    {
        if (!_boostActive() || _gameHwnd == IntPtr.Zero) return;
        try { SetForegroundWindow(_gameHwnd); } catch { /* best effort */ }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        d.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_disposed) return;
            _monitors = DisplayMonitors.Enumerate();
            Raise(nameof(Monitors));
            _lastPlacementMonitor = default;
            Place(force: true);
        }));
    }

    // ================================================================== hotkeys
    private void RegisterHotkeys()
    {
        try
        {
            _hotkeys ??= new GlobalHotkeys();
            _hotkeys.UnregisterAll();
            var errors = new List<string>();
            if (HotkeyGesture.TryParse(_settings.ToggleHotkey, out var toggle) &&
                !_hotkeys.TryRegister(toggle, () => Enabled = !Enabled, out var e1) && e1 is not null) errors.Add(e1);
            if (HotkeyGesture.TryParse(_settings.EditHotkey, out var edit) &&
                !_hotkeys.TryRegister(edit, ToggleEditFromHotkey, out var e2) && e2 is not null) errors.Add(e2);
            HotkeyError = string.Join(" ", errors);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Tastenkürzel konnten nicht registriert werden.", ex);
            HotkeyError = "Tastenkürzel konnten nicht registriert werden.";
        }
    }

    private void ToggleEditFromHotkey()
    {
        if (!_enabled) Enabled = true;
        EditMode = !EditMode;
    }

    // ================================================================== persistence
    private void SaveNow()
    {
        _cfg.Overlay = _settings.Clone();
        _cfg.Save();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tick.Stop();
        try { StopRtss(); } catch (Exception ex) { Log.Warn(Src, "RTSS-Overlay konnte nicht freigegeben werden.", ex); }
        if (_saveTimer.IsEnabled) { _saveTimer.Stop(); SaveNow(); }
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        if (_foregroundHook != IntPtr.Zero) OverlayNative.UnhookWinEvent(_foregroundHook);
        if (_minimizeHook != IntPtr.Zero) OverlayNative.UnhookWinEvent(_minimizeHook);
        if (_locationHook != IntPtr.Zero) OverlayNative.UnhookWinEvent(_locationHook);
        _hotkeys?.Dispose();
        _hotkeys = null;
        _data.Dispose();
        try { _window?.Close(); } catch (Exception ex) { Log.Warn(Src, "Overlay-Fenster konnte nicht geschlossen werden.", ex); }
        _window = null;
    }

    // ================================================================== INotifyPropertyChanged
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? n = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(n);
        return true;
    }
}
