using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using FrameCore.Core;
using FrameCore.Engine;
using FrameCore.Gpu;
using FrameCore.Overlay;
using FrameCore.UI;
using System.IO;
using UpdateState = FrameCore.Update.UpdateState;

namespace FrameCore.ViewModels;

public enum AppState { Searching, Ready, Boosting, Restoring, Error }

/// <summary>How much of the main window the user can currently see (drives the dashboard refresh rate).</summary>
public enum ViewActivity
{
    /// <summary>Minimized / hidden: dashboard bindings are frozen (the in-game overlay keeps updating).</summary>
    Hidden,
    /// <summary>Visible but not the active window (usually: the game is in front): dashboard at 1 Hz.</summary>
    Background,
    /// <summary>Active window: dashboard at 4 Hz.</summary>
    Foreground
}

/// <summary>One logical processor bar in the dashboard (updated in place to avoid container churn).</summary>
public sealed class CoreLoadItem : INotifyPropertyChanged
{
    private double _percent;

    public CoreLoadItem(int index)
    {
        Index = index;
        Label = index.ToString(CultureInfo.InvariantCulture);
    }

    public int Index { get; }
    public string Label { get; }

    public double Percent
    {
        get => _percent;
        set
        {
            double v = double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0;
            if (Math.Abs(v - _percent) < 0.05) return;
            _percent = v;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Percent)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Main view model. All state lives on the UI thread; engine events (thread pool) are marshalled through the
/// application dispatcher. Metrics are coalesced and pushed to the UI at most 4× per second (1× while the game is in
/// front, not at all while minimized), Adaptive Core status at most 1× per second.
/// </summary>
public sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private const string Src = "UI";
    private const int MaxLogEntries = 250;
    private const string Dash = "—";
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private static readonly TimeSpan UiInterval = TimeSpan.FromMilliseconds(250);            // ≤ 4 Hz
    private static readonly TimeSpan AdaptiveInterval = TimeSpan.FromMilliseconds(950);      // ≤ 1 Hz (tick jitter)
    private static readonly TimeSpan SuccessToastDuration = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan UpdateRestoreBusyWait = TimeSpan.FromSeconds(90);
    private const int BackgroundRefreshDivider = 4;                                         // 4 Hz / 4 = 1 Hz
    /// <summary>
    /// Elevated relaunch after consent: the boost starts without a second dialog only for the consented game instance and
    /// only within this window after the elevated instance started; otherwise the normal consent flow applies.
    /// </summary>
    private static readonly TimeSpan AutoStartWindow = TimeSpan.FromSeconds(60);
    internal const string ArgElevatedStart = "--elevated-start";
    /// <summary>Follows <see cref="ArgElevatedStart"/>: "&lt;pid&gt;:&lt;start time&gt;" of the game the user consented for.</summary>
    internal const string ArgConsentedGame = "--consented-game";
    /// <summary>Passed along with <see cref="ArgElevatedStart"/> when the user ticked the driver-limiter opt-in in the start dialog.</summary>
    internal const string ArgAllowLimiter = "--allow-limiter";

    private readonly BoosterConfig _cfg;
    private readonly IChangeJournal _journal;
    private readonly bool _autoStart;
    private readonly Dispatcher _dispatcher;
    private readonly GameDetector? _detector;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly SemaphoreSlim _gpuGate = new(1, 1);   // serializes GpuManager/ADLX users (preflight, fixes, session)

    private volatile BoostSession? _session;
    private GameProcessInfo? _game;
    private MetricsSnapshot? _pendingSnapshot;
    private MetricsSnapshot? _lastSnapshot;
    private int _snapshotVersion;
    private int _appliedVersion;
    private AdaptiveCoreStatus? _pendingAdaptive;
    private int _adaptiveVersion;
    private int _appliedAdaptiveVersion;
    private DateTime _lastAdaptiveApplyUtc;
    private bool _dashboardStale;
    private bool _adaptivePanelStale;
    private ViewActivity _viewActivity = ViewActivity.Foreground;
    private bool _forceViewRefresh;
    private long _tickCount;
    private int _shutdown;
    private bool _autoStartConsumed;
    /// <summary>Driver-limiter opt-in of the current start (start dialog or the elevated relaunch argument); never persisted.</summary>
    private bool _allowLimiter;
    /// <summary>Identity (pid + start time) of the game instance the consent dialog was confirmed for.</summary>
    private readonly int _autoStartPid;
    private readonly long _autoStartStartTime;
    private readonly DateTime _autoStartDeadlineUtc;
    private bool _gameExitedDuringStart;
    private bool _boostBlockedByUpdate;
    /// <summary>Only ever set by the DEBUG-only design preview (MainViewModel.Preview.cs): blocks every system action.</summary>
#pragma warning disable CS0649 // never assigned in Release builds – stays false there
    private bool _isDesignPreview;
#pragma warning restore CS0649
    private int _preflightGeneration;
    private Task? _startWork;
    private Task<RestoreReport>? _stopWork;
    private RestoreReport? _lastStopReport;
    private DateTime _boostStartedUtc;
    private string _lastLogText = "";
    private DateTime _lastLogTime;

    public MainViewModel(BoosterConfig config, IChangeJournal journal, bool autoStart)
    {
        _cfg = config ?? throw new ArgumentNullException(nameof(config));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _autoStart = autoStart;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _autoStartDeadlineUtc = DateTime.UtcNow + AutoStartWindow;
        _allowLimiter = _autoStart && Environment.GetCommandLineArgs().Any(a => string.Equals(a, ArgAllowLimiter, StringComparison.OrdinalIgnoreCase));
        if (_autoStart && !TryGetConsentedGame(Environment.GetCommandLineArgs(), out _autoStartPid, out _autoStartStartTime))
        {
            _autoStartConsumed = true;
            Log.Warn(Src, "Auto-Start ohne gültige Spielkennung – die Zustimmung wird erneut abgefragt.");
        }

        IsElevated = Elevation.IsElevated;
        Overlay = CreateOverlay();
        OverlayEditor = new OverlayEditorViewModel(Overlay);
        WatchedProcessesText = "Überwachte Prozesse: " +
                               string.Join(", ", _cfg.GameProcessNames.Select(n => BoosterConfig.StripExe(n) + ".exe"));

        StartCommand = new RelayCommand(() => _ = StartBoostAsync(skipConsent: false),
            () => State == AppState.Ready && !IsBusy && _game is { IsReadyForBoost: true } && !_boostBlockedByUpdate);
        StopCommand = new RelayCommand(() => _ = StopBoostAsync(gameExited: false),
            // The DEBUG design preview shows STOP enabled; StopBoostAsync is a no-op there (no session exists).
            () => State == AppState.Boosting && !IsBusy && (_session is not null || _isDesignPreview));
        FixCommand = new RelayCommand(p => _ = FixAsync(p as DiagnosticFinding),
            p => p is DiagnosticFinding { FixActionId: not null } && State == AppState.Ready && !IsBusy);
        RecheckCommand = new RelayCommand(() => { if (_game is not null) StartPreflight(_game); },
            () => State == AppState.Ready && !IsBusy && !IsPreflightRunning && _game is not null);
        ToggleOverlayCommand = new RelayCommand(() => IsOverlayEnabled = !IsOverlayEnabled);
        OpenLogFolderCommand = new RelayCommand(() => OpenFolder(AppPaths.LogDir));
        OpenSessionFolderCommand = new RelayCommand(() => OpenFolder(AppPaths.SessionDir));
        DismissErrorCommand = new RelayCommand(GoToIdleState, () => State == AppState.Error && !IsBusy);
        DismissToastCommand = new RelayCommand(HideToast);

        AdaptivePanel = new AdaptiveCoreViewModel(_cfg.EnableAdaptive);
        LoadHardwareProfile(refresh: false);

        // The updater only downloads/installs after an explicit click in its overlay; before installing it calls the
        // delegate, which ends an active boost and restores every change first.
        Update = new UpdateViewModel(RestoreBeforeUpdateAsync);
        Update.PropertyChanged += OnUpdatePropertyChanged;
        UpdateSteps.Apply(Update.State.ToString());

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = UiInterval };
        _uiTimer.Tick += OnUiTick;
        _toastTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _toastTimer.Tick += (_, _) => HideToast();

        ResetMetrics();
        AddLog(IsElevated ? "47 FRAMECORE gestartet (Administrator)." : "47 FRAMECORE gestartet (Standardrechte).");
        if (_journal.HasPendingEntries)
            AddLog("Hinweis: Das Änderungsjournal enthält noch offene Einträge aus einer früheren Sitzung.");

#if DEBUG
        if (DemoMode.IsActive)
        {
            // Screenshot mode: no process scan – real PIDs, paths and windows of this PC are never read or shown.
            StatusText = SearchingStatus;
            AddLog("Demo-Modus – neutrale Beispieldaten, keine Spielerkennung und keine Systemänderungen.");
            InitializeSettings();
            return;
        }
#endif

        // Before game detection: with the onboarding open nothing may be started (see MainViewModel.Onboarding.cs).
        OpenOnboardingIfPending();

        try
        {
            _detector = new GameDetector(_cfg);
            _detector.GameStarted += OnGameStarted;
            _detector.GameStageChanged += OnGameStageChanged;
            _detector.GameExited += OnGameExited;
            if (_cfg.Settings.AutoDetectGame)
            {
                _detector.Start();
                StatusText = SearchingStatus;
            }
            else StatusText = DetectionOffStatus;
            var current = _detector.Current;
            if (current is not null) HandleGameStarted(current);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Spielerkennung konnte nicht gestartet werden.", ex);
            ShowError("Die Spielerkennung konnte nicht gestartet werden: " + ex.Message);
        }
        InitializeSettings();
    }

    // ================================================================== commands
    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand FixCommand { get; }
    public RelayCommand RecheckCommand { get; }
    public RelayCommand ToggleOverlayCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    public RelayCommand OpenSessionFolderCommand { get; }
    public RelayCommand DismissErrorCommand { get; }
    public RelayCommand DismissToastCommand { get; }

    // ================================================================== sub view models
    /// <summary>Auto-updater (GitHub Releases). Bound by the title bar icon, the footer version and the update overlay.</summary>
    public UpdateViewModel Update { get; }

    /// <summary>Step indicator of the update overlay, derived from <see cref="Update"/>.State.</summary>
    public UpdateStepsViewModel UpdateSteps { get; } = new();

    /// <summary>Formatted, in-place updated view of <see cref="Adaptive"/> for the Adaptive Core panel.</summary>
    public AdaptiveCoreViewModel AdaptivePanel { get; }

    // ================================================================== collections
    public ObservableCollection<string> ActionLog { get; } = new();
    public ObservableCollection<DiagnosticFinding> Findings { get; } = new();
    public ObservableCollection<CoreLoadItem> CoreLoads { get; } = new();

    // ================================================================== app state
    private AppState _state = AppState.Searching;
    public AppState State
    {
        get => _state;
        private set
        {
            if (!SetField(ref _state, value)) return;
            OnPropertyChanged(nameof(IsSearching));
            OnPropertyChanged(nameof(IsReady));
            OnPropertyChanged(nameof(IsBoosting));
            OnPropertyChanged(nameof(IsRestoring));
            OnPropertyChanged(nameof(IsError));
            OnPropertyChanged(nameof(StateTitle));
            RefreshCommands();
            UpdateOverlayVisibility();
            SyncEmergencyHotkey();
        }
    }

    public bool IsSearching => _state == AppState.Searching;
    public bool IsReady => _state == AppState.Ready;
    public bool IsBoosting => _state == AppState.Boosting;
    public bool IsRestoring => _state == AppState.Restoring;
    public bool IsError => _state == AppState.Error;

    public string StateTitle => _state switch
    {
        AppState.Searching => "SUCHE",
        AppState.Ready => "BEREIT",
        AppState.Boosting => "BOOST AKTIV",
        AppState.Restoring => "WIEDERHERSTELLUNG",
        _ => "FEHLER"
    };

    /// <summary>True while a boost session exists (closing the window then requires a restore first).</summary>
    public bool HasActiveSession => _session is not null;

    public bool IsElevated { get; }
    public string ElevationText => IsElevated ? "ADMIN" : "STANDARD";
    public string ElevationHint => IsElevated
        ? "Läuft mit Administratorrechten."
        : "Beim Start fragt Windows einmalig nach Administratorrechten (UAC).";
    public string WatchedProcessesText { get; }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (SetField(ref _isBusy, value)) RefreshCommands(); }
    }

    private string _statusText = "";
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }

    private string _errorText = "";
    public string ErrorText { get => _errorText; private set => SetField(ref _errorText, value); }

    private string _lastRestoreText = "";
    public string LastRestoreText { get => _lastRestoreText; private set => SetField(ref _lastRestoreText, value); }

    private UpdateState _lastUpdateState = UpdateState.Idle;
    private bool _isUpdateCheckFailure;
    /// <summary>
    /// Updater is in Failed because the CHECK failed (not the download/installation). The update overlay then offers
    /// "Erneut prüfen" instead of retrying an installation.
    /// </summary>
    public bool IsUpdateCheckFailure { get => _isUpdateCheckFailure; private set => SetField(ref _isUpdateCheckFailure, value); }

    private bool _lastRestoreFailed;
    /// <summary>True when the last restore left changes open (shown with a warning glyph instead of the success check).</summary>
    public bool LastRestoreFailed { get => _lastRestoreFailed; private set => SetField(ref _lastRestoreFailed, value); }

    /// <summary>Master switch of the in-game overlay (bound by the dashboard toggle, Strg+O and the global shortcut).</summary>
    public bool IsOverlayEnabled
    {
        get => Overlay.Enabled;
        set => Overlay.Enabled = value;
    }

    /// <summary>The in-game overlay (visibility, placement, display mode of the game).</summary>
    public OverlayController Overlay { get; }

    /// <summary>Settings panel of the overlay editor.</summary>
    public OverlayEditorViewModel OverlayEditor { get; }

    // ================================================================== Adaptive Core
    private AdaptiveCoreStatus? _adaptive;
    /// <summary>Latest Adaptive Core Engine status of the running session (≤ 1 Hz), null when no session runs.</summary>
    public AdaptiveCoreStatus? Adaptive { get => _adaptive; private set => SetField(ref _adaptive, value); }

    // ================================================================== toast
    private bool _isToastVisible;
    public bool IsToastVisible { get => _isToastVisible; private set => SetField(ref _isToastVisible, value); }

    private bool _isToastError;
    public bool IsToastError { get => _isToastError; private set => SetField(ref _isToastError, value); }

    private string _toastTitle = "";
    public string ToastTitle { get => _toastTitle; private set => SetField(ref _toastTitle, value); }

    private string _toastMessage = "";
    public string ToastMessage { get => _toastMessage; private set => SetField(ref _toastMessage, value); }

    // ================================================================== game / preflight
    private string _gameName = "nanos world";
    public string GameName { get => _gameName; private set => SetField(ref _gameName, value); }

    private string _gameProcessText = "";
    public string GameProcessText { get => _gameProcessText; private set => SetField(ref _gameProcessText, value); }

    private string _gameImagePath = "";
    public string GameImagePath { get => _gameImagePath; private set => SetField(ref _gameImagePath, value); }

    private int _gamePid;
    public int GamePid
    {
        get => _gamePid;
        private set { if (SetField(ref _gamePid, value)) OnPropertyChanged(nameof(GameStatusLine)); }
    }

    private bool _isPreflightRunning;
    public bool IsPreflightRunning
    {
        get => _isPreflightRunning;
        private set { if (SetField(ref _isPreflightRunning, value)) RefreshCommands(); }
    }

    private string _findingsSummary = "";
    public string FindingsSummary { get => _findingsSummary; private set => SetField(ref _findingsSummary, value); }

    private string _gameAdapterText = Dash;
    public string GameAdapterText { get => _gameAdapterText; private set => SetField(ref _gameAdapterText, value); }

    /// <summary>Adapter currently shown in <see cref="GameAdapterText"/> (UI thread only).</summary>
    private GpuAdapter? _shownGameAdapter;

    /// <summary>Header text for the GPU that renders the game ("(iGPU!)" marks an integrated GPU).</summary>
    public static string FormatGameAdapter(GpuAdapter? adapter) =>
        adapter is null ? "unbekannt" : adapter.IsIntegrated ? adapter.Name + "  (iGPU!)" : adapter.Name;

    /// <summary>Status line once the boost runs – only claims optimisation when adaptive experiments are enabled.</summary>
    public static string BoostActiveStatus(bool adaptiveEnabled) => adaptiveEnabled
        ? "Boost aktiv – die Adaptive Core Engine misst und übernimmt Optimierungen nur bei messbarem Vorteil."
        : "Boost aktiv – nur Messung und Anzeige: Adaptive Experimente sind in der Konfiguration abgeschaltet.";

    private string _sessionElapsedText = "00:00:00";
    public string SessionElapsedText { get => _sessionElapsedText; private set => SetField(ref _sessionElapsedText, value); }

    // ================================================================== frame metrics
    private double _fps;
    public double Fps { get => _fps; private set => SetField(ref _fps, value); }

    private string _fpsText = Dash;
    public string FpsText { get => _fpsText; private set => SetField(ref _fpsText, value); }

    private string _onePercentLowText = Dash;
    public string OnePercentLowText { get => _onePercentLowText; private set => SetField(ref _onePercentLowText, value); }

    private string _pointOnePercentLowText = Dash;
    public string PointOnePercentLowText { get => _pointOnePercentLowText; private set => SetField(ref _pointOnePercentLowText, value); }

    private string _frameTimeText = Dash;
    public string FrameTimeText { get => _frameTimeText; private set => SetField(ref _frameTimeText, value); }

    private string _maxFrameTimeText = "";
    public string MaxFrameTimeText { get => _maxFrameTimeText; private set => SetField(ref _maxFrameTimeText, value); }

    private IReadOnlyList<double> _frameTimes = Array.Empty<double>();
    public IReadOnlyList<double> FrameTimes { get => _frameTimes; private set => SetField(ref _frameTimes, value); }

    private bool _hasFrameData;
    public bool HasFrameData { get => _hasFrameData; private set => SetField(ref _hasFrameData, value); }

    private string _frameHint = "";
    public string FrameHint { get => _frameHint; private set => SetField(ref _frameHint, value); }

    // ================================================================== CPU metrics
    private double _cpuTotal;
    public double CpuTotal { get => _cpuTotal; private set => SetField(ref _cpuTotal, value); }

    private string _cpuTotalText = Dash;
    public string CpuTotalText { get => _cpuTotalText; private set => SetField(ref _cpuTotalText, value); }

    private double _cpuGame;
    public double CpuGame { get => _cpuGame; private set => SetField(ref _cpuGame, value); }

    private string _cpuGameText = Dash;
    public string CpuGameText { get => _cpuGameText; private set => SetField(ref _cpuGameText, value); }

    private double _hottestThread;
    public double HottestThread { get => _hottestThread; private set => SetField(ref _hottestThread, value); }

    private string _hottestThreadText = Dash;
    public string HottestThreadText { get => _hottestThreadText; private set => SetField(ref _hottestThreadText, value); }

    private string _hottestThreadIdText = "";
    public string HottestThreadIdText { get => _hottestThreadIdText; private set => SetField(ref _hottestThreadIdText, value); }

    private string _cpuBackgroundText = Dash;
    public string CpuBackgroundText { get => _cpuBackgroundText; private set => SetField(ref _cpuBackgroundText, value); }

    private string _cpuClockText = Dash;
    public string CpuClockText { get => _cpuClockText; private set => SetField(ref _cpuClockText, value); }

    // ================================================================== GPU metrics
    private string _gpuName = "GPU";
    public string GpuName { get => _gpuName; private set => SetField(ref _gpuName, value); }

    private string _gpuSourceText = "";
    public string GpuSourceText { get => _gpuSourceText; private set => SetField(ref _gpuSourceText, value); }

    private double _gpuUtil;
    public double GpuUtil { get => _gpuUtil; private set => SetField(ref _gpuUtil, value); }

    private string _gpuUtilText = Dash;
    public string GpuUtilText { get => _gpuUtilText; private set => SetField(ref _gpuUtilText, value); }

    private string _gpuClockText = Dash;
    public string GpuClockText { get => _gpuClockText; private set => SetField(ref _gpuClockText, value); }

    private string _gpuMemClockText = Dash;
    public string GpuMemClockText { get => _gpuMemClockText; private set => SetField(ref _gpuMemClockText, value); }

    private string _gpuTempText = Dash;
    public string GpuTempText { get => _gpuTempText; private set => SetField(ref _gpuTempText, value); }

    private string _gpuHotspotText = Dash;
    public string GpuHotspotText { get => _gpuHotspotText; private set => SetField(ref _gpuHotspotText, value); }

    private string _gpuPowerText = Dash;
    public string GpuPowerText { get => _gpuPowerText; private set => SetField(ref _gpuPowerText, value); }

    private string _gpuVramText = Dash;
    public string GpuVramText { get => _gpuVramText; private set => SetField(ref _gpuVramText, value); }

    private double _gpuVramPercent;
    public double GpuVramPercent { get => _gpuVramPercent; private set => SetField(ref _gpuVramPercent, value); }

    private string _gpuFeatureText = "";
    public string GpuFeatureText { get => _gpuFeatureText; private set => SetField(ref _gpuFeatureText, value); }

    // ================================================================== verdict
    private Bottleneck _verdict = Bottleneck.Unknown;
    public Bottleneck Verdict { get => _verdict; private set => SetField(ref _verdict, value); }

    private string _verdictText = "";
    public string VerdictText { get => _verdictText; private set => SetField(ref _verdictText, value); }

    // ================================================================== view activity (called by the main window)
    /// <summary>
    /// Tells the view model how visible the dashboard is. Foreground refreshes the dashboard at 4 Hz, Background at 1 Hz.
    /// Hidden (minimized or in the notification area) stops the presentation pump completely: no UI timer, no binding
    /// updates, no frametime graph. Measuring, the Adaptive Core Engine, the stabilizer, the bottleneck analysis, ELITE,
    /// the watchdog and the in-game overlay run on their own threads/timers and are not affected – they only publish into
    /// <c>_pendingSnapshot</c> / <c>_pendingAdaptive</c>. Becoming visible again applies the newest values in one pass (no
    /// backlog: only the latest snapshot is kept) and restarts the single UI timer.
    /// </summary>
    public void SetViewActivity(ViewActivity activity)
    {
        if (activity == _viewActivity) return;
        bool moreVisible = activity > _viewActivity;
        bool wasHidden = _viewActivity == ViewActivity.Hidden;
        _viewActivity = activity;
        if (moreVisible) _forceViewRefresh = true;
        SetDetectorIdle(activity == ViewActivity.Hidden);
        UpdatePresentationTimer();
        // shown again: the current values at once instead of up to one timer interval later
        if (wasHidden && activity != ViewActivity.Hidden && _uiTimer.IsEnabled) OnUiTick(null, EventArgs.Empty);
    }

    /// <summary>The dashboard is visible (not minimized, not in the notification area).</summary>
    public bool IsViewVisible => _viewActivity != ViewActivity.Hidden;

    /// <summary>
    /// The one presentation timer runs only while a boost runs and the dashboard can be seen. Idempotent – Start() on a
    /// running DispatcherTimer does not add a second one.
    /// </summary>
    private void UpdatePresentationTimer()
    {
        bool run = !IsShutdown && State == AppState.Boosting && _viewActivity != ViewActivity.Hidden;
        if (run == _uiTimer.IsEnabled) return;
        if (run) _uiTimer.Start();
        else _uiTimer.Stop();
    }

    /// <summary>
    /// Minimised/hidden main window → the game search polls every 5 s instead of every 2 s. Called by
    /// <see cref="SetViewActivity"/>; may also be called directly by the window. Never throws.
    /// </summary>
    public void SetDetectorIdle(bool idle)
    {
        try { _detector?.SetIdle(idle); }
        catch (Exception ex) { Log.Debug(Src, "Spielerkennung: Leerlaufmodus nicht setzbar – " + ex.Message); }
    }

    // ================================================================== update hooks (called by App / updater)
    /// <summary>Called after a successful update (<c>--post-update &lt;oldVersion&gt;</c>). Thread-safe.</summary>
    public void NotifyUpdated(string oldVersion)
    {
        if (!_dispatcher.CheckAccess())
        {
            Post(() => NotifyUpdated(oldVersion));
            return;
        }
        if (IsShutdown) return;
        string from = VersionLabelConverter.Format(oldVersion);
        string message = string.IsNullOrEmpty(from)
            ? $"47 FRAMECORE wurde auf {AppInfo.DisplayVersion} aktualisiert."
            : $"47 FRAMECORE wurde von {from} auf {AppInfo.DisplayVersion} aktualisiert.";
        AddLog("Update installiert: " + message);
        Log.Info(Src, message);
        ShowToast($"Update auf {AppInfo.DisplayVersion} installiert", message, isError: false);
    }

    /// <summary>
    /// Called after a failed update (<c>--update-failed "&lt;reason&gt;"</c>). Thread-safe. Whether the rollback itself
    /// failed is taken from the reason text (the update helper appends <see cref="RollbackFailedMarker"/>).
    /// </summary>
    public void NotifyUpdateFailed(string reason) => NotifyUpdateFailed(reason, IndicatesRollbackFailure(reason));

    /// <summary>
    /// Called after a failed update. <paramref name="rollbackFailed"/> = the update helper could not restore the previous
    /// version completely (exit code <c>ExitRollbackFailed</c>); the running build may then be a partial new installation,
    /// so nothing is claimed about which version runs. Thread-safe.
    /// </summary>
    public void NotifyUpdateFailed(string reason, bool rollbackFailed)
    {
        if (!_dispatcher.CheckAccess())
        {
            Post(() => NotifyUpdateFailed(reason, rollbackFailed));
            return;
        }
        if (IsShutdown) return;
        rollbackFailed |= IndicatesRollbackFailure(reason);
        string why = string.IsNullOrWhiteSpace(reason) ? "unbekannter Fehler" : reason.Trim();
        string message = UpdateFailedMessage(why, rollbackFailed, AppInfo.DisplayVersion);
        AddLog((rollbackFailed ? "Update fehlgeschlagen, Wiederherstellung unvollständig: " : "Update fehlgeschlagen: ") + why);
        if (rollbackFailed) Log.Error(Src, "Update fehlgeschlagen und Wiederherstellung unvollständig: " + why);
        else Log.Warn(Src, "Update fehlgeschlagen und zurückgerollt: " + why);
        ShowToast(rollbackFailed ? "Update fehlgeschlagen – Wiederherstellung unvollständig" : "Update fehlgeschlagen",
            message, isError: true);
    }

    /// <summary>Text the update helper appends to the failure reason when restoring the backup failed.</summary>
    public const string RollbackFailedMarker = "Wiederherstellung fehl";

    /// <summary>True when the failure reason reports that the rollback itself failed.</summary>
    public static bool IndicatesRollbackFailure(string? reason) =>
        !string.IsNullOrEmpty(reason) && reason.Contains(RollbackFailedMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>Toast text after a failed update. Claims the previous version runs unchanged only after a complete rollback.</summary>
    public static string UpdateFailedMessage(string why, bool rollbackFailed, string runningVersion) => rollbackFailed
        ? $"Das Update konnte nicht installiert werden ({why}). Die vorherige Version konnte nicht vollständig " +
          "wiederhergestellt werden – bitte das Setup von 47 FRAMECORE erneut ausführen. Details stehen im Log-Ordner."
        : $"Das Update konnte nicht installiert werden ({why}). Die bisherige Version {runningVersion} läuft unverändert weiter.";

    private void OnUpdatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(UpdateViewModel.State))) return;
        if (!_dispatcher.CheckAccess())
        {
            Post(() => OnUpdatePropertyChanged(sender, e));
            return;
        }
        if (IsShutdown) return;

        var updateState = Update.State;
        string state = updateState.ToString();
        UpdateSteps.Apply(state);

        // What failed decides what "retry" means: after a failed check the overlay offers "Erneut prüfen" (CheckCommand),
        // never a download/installation of the previously known release under a retry label.
        if (updateState == UpdateState.Failed && _lastUpdateState != UpdateState.Failed)
            IsUpdateCheckFailure = _lastUpdateState is UpdateState.Checking or UpdateState.Idle or UpdateState.UpToDate
                                       or UpdateState.Available;
        _lastUpdateState = updateState;

        // A boost stays blocked only while the update that ended it is still on its way to the installer.
        if (_boostBlockedByUpdate && state is not ("Downloading" or "Verifying" or "ReadyToInstall" or "Installing"))
        {
            _boostBlockedByUpdate = false;
            RefreshCommands();
        }
    }

    /// <summary>
    /// Restore delegate for the updater: waits for a running start/stop, then ends an active boost and restores every
    /// change. Throws <see cref="InvalidOperationException"/> (German message) when the system could not be restored
    /// completely – the update must not proceed then. Blocks new boosts until the update finishes or fails.
    /// </summary>
    private Task RestoreBeforeUpdateAsync()
    {
        if (_dispatcher.CheckAccess()) return RestoreBeforeUpdateCoreAsync();
        return _dispatcher.InvokeAsync(RestoreBeforeUpdateCoreAsync).Task.Unwrap();
    }

    private async Task RestoreBeforeUpdateCoreAsync()
    {
        if (IsShutdown) return;
        _boostBlockedByUpdate = true;
        RefreshCommands();

        var deadline = DateTime.UtcNow + UpdateRestoreBusyWait;
        while (IsBusy && !IsShutdown && DateTime.UtcNow < deadline)
            await Task.Delay(200).ConfigureAwait(true);
        if (IsShutdown) return;
        if (IsBusy)
        {
            _boostBlockedByUpdate = false;
            RefreshCommands();
            throw new InvalidOperationException(
                "47 FRAMECORE ist noch beschäftigt (Start oder Wiederherstellung läuft) – bitte das Update gleich erneut starten.");
        }

        if (_session is null) return;

        AddLog("Update wird vorbereitet – der laufende Boost wird beendet und alle Änderungen werden zurückgesetzt …");
        _lastStopReport = null;
        await StopBoostAsync(gameExited: false).ConfigureAwait(true);
        if (IsShutdown) return;

        var report = _lastStopReport;
        if (_session is not null || report is null || report.Failed > 0)
        {
            _boostBlockedByUpdate = false;
            RefreshCommands();
            throw new InvalidOperationException(
                "Der Boost konnte nicht vollständig zurückgesetzt werden – das Update wurde nicht installiert. " +
                "Details stehen im Aktionsprotokoll.");
        }
        AddLog("Alle Änderungen zurückgesetzt – Update wird installiert.");
    }

    // ================================================================== toast
    private void ShowToast(string title, string message, bool isError)
    {
        // Einstellungen → Benachrichtigungen: info toasts can be switched off; errors are always shown.
        if (!isError && !_cfg.Settings.Notifications) { Log.Info(Src, $"Hinweis (Benachrichtigungen aus): {title} – {message}"); return; }
        ShowToastCore(title, message, isError);
    }

    private void ShowToastCore(string title, string message, bool isError)
    {
        _toastTimer.Stop();
        ToastTitle = title;
        ToastMessage = message;
        IsToastError = isError;
        IsToastVisible = true;
        if (!isError)
        {
            // Errors stay until dismissed; success notices fade away on their own.
            _toastTimer.Interval = SuccessToastDuration;
            _toastTimer.Start();
        }
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        IsToastVisible = false;
    }

    // ================================================================== detector events (thread pool → UI)
    private const string SearchingStatus = "nanos world wird gesucht …";
    private const string StartingStatus = "nanos world startet …";
    private const string CrashRestoreMessage = "nanos world wurde unerwartet beendet – alle Änderungen werden zurückgesetzt";

    private void OnGameStarted(GameProcessInfo g) => Post(() => HandleGameStarted(g));
    private void OnGameStageChanged(GameProcessInfo g) => Post(() => HandleGameStageChanged(g));
    private void OnGameExited(GameProcessInfo g) => Post(() => HandleGameExited(g));

    /// <summary>
    /// A new validated instance. While it has no game window yet (Stage Starting) the app stays in Searching with
    /// "nanos world startet …" and START disabled; with a window it goes to Ready and runs the system analysis.
    /// </summary>
    private void HandleGameStarted(GameProcessInfo g)
    {
        if (IsShutdown || g is null) return;
        if (SameGame(g))
        {
            if (g.IsReadyForBoost) HandleGameStageChanged(g);
            return;
        }

        switch (State)
        {
            case AppState.Searching:
            case AppState.Ready:
                if (!g.IsReadyForBoost)
                {
                    _preflightGeneration++;            // a previous instance's analysis is obsolete
                    IsPreflightRunning = false;
                    SetGame(g);
                    AddLog($"nanos world gefunden (PID {g.Pid}) – das Spiel startet, warte auf das Spielfenster …");
                    DisarmAutoStartUnlessConsented(g);
                    StatusText = StartingStatus;
                    State = AppState.Searching;
                    break;
                }
                EnterReady(g, $"nanos world erkannt (PID {g.Pid}).");
                break;
            case AppState.Boosting:
            case AppState.Restoring:
                // A second instance while a session runs is ignored; the idle transition re-reads the detector.
                AddLog($"Weitere Spielinstanz erkannt (PID {g.Pid}) – wird während der laufenden Sitzung ignoriert.");
                break;
            case AppState.Error:
                // Picked up from the detector when the user leaves the error screen.
                break;
        }
    }

    /// <summary>The current instance's game window appeared (Starting → Running): now it may be boosted.</summary>
    private void HandleGameStageChanged(GameProcessInfo g)
    {
        if (IsShutdown || g is null || !g.IsReadyForBoost || !SameGame(g)) return;
        if (_game is { IsReadyForBoost: true }) return;

        switch (State)
        {
            case AppState.Searching:
            case AppState.Ready:
                EnterReady(g, $"Spielfenster von nanos world erkannt (PID {g.Pid}).");
                break;
            default:
                // Restoring / Error: GoToIdleState() re-reads the detector.
                SetGame(g);
                break;
        }
    }

    private void EnterReady(GameProcessInfo g, string logText)
    {
        SetGame(g);
        AddLog(logText);
        DisarmAutoStartUnlessConsented(g);
        StatusText = "nanos world erkannt – Systemanalyse läuft …";
        State = AppState.Ready;
        StartPreflight(g);
    }

    /// <summary>
    /// The elevated auto-start belongs to the consented instance only: any other instance, or one detected after the
    /// window, ends it – that game needs the normal consent dialog.
    /// </summary>
    private void DisarmAutoStartUnlessConsented(GameProcessInfo g)
    {
        if (IsAutoStartArmed && (!IsConsentedGame(g) || DateTime.UtcNow > _autoStartDeadlineUtc))
            DisarmAutoStart();
    }

    private void HandleGameExited(GameProcessInfo g)
    {
        if (IsShutdown || g is null || _game is null || !SameGame(g)) return;
        if (IsAutoStartArmed) DisarmAutoStart();   // the consented instance is gone – a later one needs new consent

        bool crash = g.Exit?.IsCrash == true;
        string exitText = crash
            ? $"nanos world wurde unerwartet beendet ({g.Exit!.Reason})."
            : g.Exit is { Kind: GameExitKind.Normal } ? "nanos world wurde beendet." : "nanos world wurde beendet (Grund unbekannt).";

        switch (State)
        {
            case AppState.Boosting:
                if (crash)
                {
                    // The restore itself runs via StopBoostAsync(gameExited: true) – here only the notice.
                    AddLog($"{CrashRestoreMessage} ({g.Exit!.Reason}).");
                    ShowToast("nanos world abgestürzt", CrashRestoreMessage + ".", isError: true);
                }
                else
                {
                    AddLog(exitText);
                }
                if (IsBusy)
                {
                    _gameExitedDuringStart = true;   // the start flow checks this once StartAsync returns
                    return;
                }
                _ = HandleBoostGameExitAsync(crash);
                break;
            case AppState.Ready:
            case AppState.Searching:
                _preflightGeneration++;            // discard a still-running preflight
                IsPreflightRunning = false;
                ClearGame();
                AddLog(exitText);
                StatusText = SearchingStatus;
                State = AppState.Searching;
                ExitAfterGameEndIfEnabled();
                break;
            case AppState.Restoring:
                // GoToIdleState() after the restore decides between Ready and Searching.
                AddLog(exitText);
                break;
            default:
                ClearGame();
                break;
        }
    }

    // ================================================================== preflight
    private void StartPreflight(GameProcessInfo game)
    {
        if (IsShutdown || _isDesignPreview) return;
        int gen = ++_preflightGeneration;
        IsPreflightRunning = true;
        Findings.Clear();
        FindingsSummary = "Systemanalyse läuft …";
        _ = RunPreflightAsync(game, gen);
    }

    private async Task RunPreflightAsync(GameProcessInfo game, int gen)
    {
        IReadOnlyList<DiagnosticFinding> findings;
        try
        {
            // DXGI / PDH / registry / ADLX all work without elevation.
            findings = await Task.Run(() => RunPreflightCore(game)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Systemanalyse fehlgeschlagen.", ex);
            findings = new[]
            {
                new DiagnosticFinding("preflight-error", FindingSeverity.Warning, "Systemanalyse fehlgeschlagen",
                    "Die Analyse konnte nicht vollständig ausgeführt werden: " + ex.Message, null)
            };
        }

        if (IsShutdown || gen != _preflightGeneration) return;
        IsPreflightRunning = false;

        Findings.Clear();
        foreach (var f in findings.OrderByDescending(f => f.Severity)) Findings.Add(f);

        int critical = findings.Count(f => f.Severity == FindingSeverity.Critical);
        int warnings = findings.Count(f => f.Severity == FindingSeverity.Warning);
        FindingsSummary = critical > 0 ? $"{critical} kritisch · {warnings} Warnung(en)"
            : warnings > 0 ? $"{warnings} Warnung(en)"
            : "Keine Probleme gefunden";
        if (State == AppState.Ready)
            StatusText = critical > 0 ? "Kritische Hinweise gefunden – bitte prüfen." : "Bereit für den Boost.";

        // One shot: the first completed analysis of the consented instance either starts the boost or ends the auto-start.
        if (IsAutoStartArmed && SameGame(game))
        {
            bool fire = IsElevated && State == AppState.Ready && IsConsentedGame(game) && DateTime.UtcNow <= _autoStartDeadlineUtc;
            if (!fire)
            {
                DisarmAutoStart();
                return;
            }
            _autoStartConsumed = true;
            AddLog("Automatischer Start (Zustimmung wurde bereits erteilt).");
            await StartBoostAsync(skipConsent: true).ConfigureAwait(true);
        }
    }

    private bool IsAutoStartArmed => _autoStart && !_autoStartConsumed;

    private bool IsConsentedGame(GameProcessInfo g) =>
        _autoStartPid > 0 && g.Pid == _autoStartPid && g.StartTime == _autoStartStartTime;

    private void DisarmAutoStart()
    {
        if (!IsAutoStartArmed) return;
        _autoStartConsumed = true;
        AddLog("Automatischer Start entfällt – für diese Spielinstanz liegt keine Zustimmung vor. Boost bitte erneut bestätigen.");
    }

    /// <summary>Parses "--consented-game &lt;pid&gt;:&lt;start time&gt;" (set by the un-elevated instance after consent).</summary>
    internal static bool TryGetConsentedGame(string[]? args, out int pid, out long startTime)
    {
        pid = 0;
        startTime = 0;
        if (args is null) return false;
        int idx = Array.FindIndex(args, a => string.Equals(a, ArgConsentedGame, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= args.Length) return false;
        string[] parts = args[idx + 1].Split(':');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int p) || p <= 4 ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long st))
            return false;
        pid = p;
        startTime = st;
        return true;
    }

    internal static string BuildElevatedStartArguments(GameProcessInfo game, bool allowLimiter = false) =>
        string.Create(CultureInfo.InvariantCulture, $"{ArgElevatedStart} {ArgConsentedGame} {game.Pid}:{game.StartTime}")
        + (allowLimiter ? " " + ArgAllowLimiter : "");

    private IReadOnlyList<DiagnosticFinding> RunPreflightCore(GameProcessInfo game)
    {
        _gpuGate.Wait();
        try
        {
            var session = _session;
            if (session is not null) return session.RunPreflight(game);
            using var gpu = new GpuManager(_cfg);   // temporary – released (ADLXTerminate) right after the analysis
            gpu.Initialize();
            return Preflight.Run(game, gpu, _cfg);
        }
        finally { _gpuGate.Release(); }
    }

    private async Task FixAsync(DiagnosticFinding? finding)
    {
        if (IsShutdown || finding?.FixActionId is not string actionId || _game is null || IsBusy) return;
        if (BlockedByOnboarding("Korrektur")) return;
        if (_isDesignPreview)
        {
            AddLog("Design-Vorschau – Korrekturen sind deaktiviert.");
            return;
        }
        var game = _game;

        IsBusy = true;
        StatusText = "Korrektur wird angewendet …";
        bool ok = false;
        string? resolvedPath = null;
        try
        {
            ok = await Task.Run(() =>
            {
                // Same resolver as Preflight.Run (which offered this fix): the detector's ImagePath may be null while a
                // fresh QueryFullProcessImageName / MainModule succeeds. ExecuteFix decides; no separate path guard here.
                resolvedPath = Preflight.ResolveImagePath(game);
                var target = resolvedPath != null && !string.Equals(resolvedPath, game.ImagePath, StringComparison.Ordinal)
                    ? game with { ImagePath = resolvedPath }
                    : game;
                _gpuGate.Wait();
                try
                {
                    var session = _session;
                    if (session is not null) return Preflight.ExecuteFix(actionId, target, session.Gpu);
                    // Registry-only fixes need no ADLX – a non-initialized GpuManager is sufficient.
                    using var gpu = new GpuManager(_cfg);
                    return Preflight.ExecuteFix(actionId, target, gpu);
                }
                finally { _gpuGate.Release(); }
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"Korrektur '{actionId}' fehlgeschlagen.", ex);
        }
        finally
        {
            IsBusy = false;
        }
        if (IsShutdown) return;

        // The game card showed "Pfad nicht verfügbar" although the path is resolvable now – update it.
        if (resolvedPath is not null && _game is { } current && SameGame(game) && string.IsNullOrEmpty(current.ImagePath))
            SetGame(current with { ImagePath = resolvedPath });

        if (ok)
        {
            StatusText = actionId == "gpu-pref"
                ? "GPU-Zuweisung auf „Hohe Leistung“ gesetzt – wirkt nach einem Neustart von nanos world."
                : "Korrektur angewendet.";
            Log.Info(Src, $"Korrektur '{actionId}' angewendet.");
        }
        else
        {
            StatusText = actionId == "gpu-pref"
                ? "GPU-Präferenz konnte nicht gesetzt werden. Bitte in Windows unter Einstellungen → System → Anzeige → Grafik " +
                  "nanos world auf „Hohe Leistung“ stellen."
                : "Korrektur fehlgeschlagen – Details im Log-Ordner.";
        }
        AddLog(StatusText);
        if (State == AppState.Ready && SameGame(game)) StartPreflight(game);
    }

    // ================================================================== boost start / stop
    private async Task StartBoostAsync(bool skipConsent)
    {
        if (IsShutdown || IsBusy || State != AppState.Ready || _game is null) return;
        if (BlockedByOnboarding("Boost")) return;
        if (_boostBlockedByUpdate)
        {
            AddLog("Boost nicht gestartet – ein Update wird gerade installiert.");
            return;
        }
        if (_isDesignPreview)
        {
            AddLog("Design-Vorschau – es wird kein Boost gestartet.");
            return;
        }
        var game = _game;
        // a boost the user starts by hand re-enables the automatic boost after an emergency stop
        _emergency.OnBoostStarting(manual: !skipConsent);

        if (!skipConsent)
        {
            var owner = Application.Current?.MainWindow;
            if (owner is null || !WarningDialog.Confirm(owner, _cfg, out bool allowLimiter, EmergencyGesture.DisplayText))
            {
                AddLog("Boost abgebrochen – keine Zustimmung erteilt.");
                return;
            }
            // The modal dialog pumps messages – the game may have exited (or an update started) meanwhile.
            _allowLimiter = allowLimiter;
            if (IsShutdown || IsBusy || State != AppState.Ready || !SameGame(game) || _boostBlockedByUpdate) return;
        }

        if (!IsElevated)
        {
            AddLog("Administratorrechte werden angefordert …");
            StatusText = "Warte auf die Windows-Benutzerkontensteuerung …";
            bool relaunched = false;
            // The consented instance travels along: the elevated instance auto-starts only for exactly this game.
            try { relaunched = Elevation.RelaunchElevated(BuildElevatedStartArguments(game, _allowLimiter)); }
            catch (Exception ex) { Log.Error(Src, "Neustart mit Administratorrechten fehlgeschlagen.", ex); }

            if (relaunched)
            {
                Log.Info(Src, "Neustart mit Administratorrechten – diese Instanz wird beendet.");
                Application.Current?.Shutdown();
                return;
            }
            StatusText = "Administratorrechte wurden nicht erteilt – ohne sie ist kein Boost möglich.";
            AddLog(StatusText);
            return;
        }

        IsBusy = true;
        _gameExitedDuringStart = false;
        ResetMetrics();
        _boostStartedUtc = DateTime.UtcNow;
        SessionElapsedText = "00:00:00";
        _shownGameAdapter = null;
        GameAdapterText = "wird ermittelt …";
        State = AppState.Boosting;
        StatusText = "Boost wird gestartet …";
        AddLog("Boost wird gestartet …");
        UpdatePresentationTimer(); // only while the dashboard can be seen

        try
        {
            var session = await Task.Run(CreateSessionGated).ConfigureAwait(true);
            if (IsShutdown) return;

            var progress = new Progress<string>(OnProgress);   // created on the UI thread → callbacks on the UI thread
            var options = new BoostStartOptions(_allowLimiter);
            ResetEliteDisplay();
            _startCts?.Dispose();
            _startCts = new CancellationTokenSource();
            var startToken = _startCts.Token;
            Task<bool> startTask = Task.Run(() => session.StartAsync(game, progress, startToken, options));
            _startWork = startTask;
            bool ok = await startTask.ConfigureAwait(true);
            if (IsShutdown) return;

            if (!ok)
            {
                bool emergency = _emergency.Requested;
                _uiTimer.Stop();
                State = AppState.Restoring;
                AddLog(emergency
                    ? "Notabschaltung während des Starts – bereits angewendete Änderungen werden zurückgesetzt …"
                    : "Boost konnte nicht gestartet werden – bereits angewendete Änderungen werden zurückgesetzt …");
                var report = await RestoreAndCloseSessionAsync().ConfigureAwait(true);
                if (IsShutdown) return;
                ReportRestore(report);
                CompleteEmergencyStopIfRequested(report);
                if (emergency)
                {
                    ResetMetrics();
                    GoToIdleState();
                    return;
                }
                ShowError("Der Boost konnte nicht gestartet werden. Details stehen im Aktionsprotokoll und im Log-Ordner.");
                return;
            }

            if (_emergency.Requested)
            {
                // the emergency stop arrived while the start was completing – end the boost right away
                IsBusy = false;
                await StopBoostAsync(gameExited: false).ConfigureAwait(true);
                return;
            }

            if (_gameExitedDuringStart || !IsGameAlive(game))
            {
                AddLog("nanos world wurde während des Starts beendet.");
                IsBusy = false;
                await StopBoostAsync(gameExited: true).ConfigureAwait(true);
                return;
            }

            // The session keeps probing the render GPU while it is unknown (loading screen); OnUiTick follows up.
            _shownGameAdapter = session.GameAdapter;
            GameAdapterText = FormatGameAdapter(_shownGameAdapter);
            StatusText = BoostActiveStatus(_cfg.EnableAdaptive);
            AddLog("Boost aktiv.");
            _fullscreenHintShown = false;
            Overlay.OnSessionStarted();
            UpdateOverlayVisibility();
            Post(RefreshDashboard);     // "Startet …" → current activity once IsBusy is cleared (finally block)
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Boost-Start fehlgeschlagen.", ex);
            if (IsShutdown) return;
            AddLog("Fehler beim Start: " + ex.Message);
            _uiTimer.Stop();
            if (_session is not null)
            {
                State = AppState.Restoring;
                var report = await RestoreAndCloseSessionAsync().ConfigureAwait(true);
                if (IsShutdown) return;
                ReportRestore(report);
                CompleteEmergencyStopIfRequested(report);
            }
            else CompleteEmergencyStopIfRequested(null);
            ShowError("Unerwarteter Fehler beim Start des Boosts: " + ex.Message);
        }
        finally
        {
            _startWork = null;
            _startCts?.Dispose();
            _startCts = null;
            if (!IsShutdown) IsBusy = false;
        }
    }

    private BoostSession CreateSessionGated()
    {
        _gpuGate.Wait();
        try
        {
            var existing = _session;
            if (existing is not null) return existing;
            var session = new BoostSession(_cfg, _journal);    // initializes ADLX – keep off the UI thread
            session.MetricsUpdated += OnMetricsUpdated;
            session.ActionLogged += OnActionLogged;
            session.AdaptiveStatusUpdated += OnAdaptiveStatusUpdated;
            session.EliteChanged += OnEliteChanged;
            _session = session;
            return session;
        }
        finally { _gpuGate.Release(); }
    }

    private async Task StopBoostAsync(bool gameExited)
    {
#if DEBUG
        if (_isDesignPreview && _session is null && State == AppState.Boosting && !IsBusy)
        {
            await StopDesignPreviewAsync().ConfigureAwait(true);
            return;
        }
#endif
        if (IsShutdown || IsBusy || _session is null || State == AppState.Restoring) return;

        IsBusy = true;
        try
        {
            _uiTimer.Stop();
            State = AppState.Restoring;     // also hides the overlay
            StatusText = gameExited
                ? "nanos world wurde beendet – alle Änderungen werden zurückgesetzt …"
                : "Alle Änderungen werden wiederhergestellt …";
            AddLog(StatusText);

            var report = await RestoreAndCloseSessionAsync().ConfigureAwait(true);
            if (IsShutdown) return;
            _lastStopReport = report;
            Overlay.OnSessionEnded();
            ReportRestore(report);
            CompleteEmergencyStopIfRequested(report);
            ResetMetrics();
            GoToIdleState();
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Wiederherstellung fehlgeschlagen.", ex);
            CompleteEmergencyStopIfRequested(null);
            if (!IsShutdown) ShowError("Bei der Wiederherstellung ist ein Fehler aufgetreten: " + ex.Message);
        }
        finally
        {
            if (!IsShutdown) IsBusy = false;
        }
    }

    /// <summary>Stops the session, restores everything and disposes the session. Never throws.</summary>
    private async Task<RestoreReport?> RestoreAndCloseSessionAsync()
    {
        var session = _session;
        if (session is null) return null;

        RestoreReport? report = null;
        try
        {
            var stop = Task.Run(() => session.StopAndRestoreAsync());
            _stopWork = stop;
            report = await stop.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "StopAndRestoreAsync fehlgeschlagen.", ex);
            if (!IsShutdown) AddLog("Wiederherstellung fehlgeschlagen: " + ex.Message);
        }

        if (IsShutdown) return report;   // Shutdown() owns the session from here on

        try
        {
            await Task.Run(() => DisposeSessionGated(session)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Sitzung konnte nicht sauber freigegeben werden.", ex);
        }
        _stopWork = null;
        return report;
    }

    private void DisposeSessionGated(BoostSession session)
    {
        _gpuGate.Wait();
        try
        {
            if (Interlocked.CompareExchange(ref _session, null, session) != session) return;
            DetachSession(session);
            session.Dispose();
        }
        finally { _gpuGate.Release(); }
    }

    private void DetachSession(BoostSession session)
    {
        session.MetricsUpdated -= OnMetricsUpdated;
        session.ActionLogged -= OnActionLogged;
        session.AdaptiveStatusUpdated -= OnAdaptiveStatusUpdated;
        session.EliteChanged -= OnEliteChanged;
        OnEliteChanged(false);
    }

    private void ReportRestore(RestoreReport? report)
    {
        LastRestoreFailed = report is null || report.Failed > 0;
        if (report is null)
        {
            LastRestoreText = "Wiederherstellung unvollständig – offene Änderungen werden beim nächsten Start erneut zurückgesetzt.";
            AddLog(LastRestoreText);
            StatusText = LastRestoreText;
            return;
        }

        foreach (var m in report.Messages.Take(40)) AddLog(m);
        if (report.Failed == 0)
        {
            LastRestoreText = report.Restored == 0
                ? "Keine offenen Änderungen – System im Originalzustand."
                : $"{report.Restored} Änderung(en) vollständig zurückgesetzt.";
        }
        else
        {
            LastRestoreText = $"{report.Restored} Änderung(en) zurückgesetzt, {report.Failed} fehlgeschlagen – " +
                              "werden beim nächsten Start erneut versucht.";
        }
        AddLog(LastRestoreText);
        StatusText = LastRestoreText;
    }

    private void GoToIdleState()
    {
        if (IsShutdown) return;
        GameProcessInfo? current = null;
        try { current = _detector?.Current; }
        catch (Exception ex) { Log.Warn(Src, "Spielerkennung nicht abfragbar.", ex); }

        bool fromError = State == AppState.Error;
        if (current is not null && IsGameAlive(current) && current.IsReadyForBoost)
        {
            SetGame(current);
            State = AppState.Ready;
            StartPreflight(current);
        }
        else if (current is not null && IsGameAlive(current))
        {
            // Validated but still loading: START stays disabled until the game window exists.
            SetGame(current);
            StatusText = StartingStatus;
            State = AppState.Searching;
        }
        else
        {
            ClearGame();
            if (fromError) StatusText = SearchingStatus;
            State = AppState.Searching;
        }
    }

    private void ShowError(string text)
    {
        _uiTimer.Stop();
        ErrorText = text;
        StatusText = text;
        State = AppState.Error;
    }

    // ================================================================== session events
    private void OnMetricsUpdated(MetricsSnapshot s)
    {
        if (s is null) return;
        Volatile.Write(ref _pendingSnapshot, s);
        Interlocked.Increment(ref _snapshotVersion);
    }

    private void OnAdaptiveStatusUpdated(AdaptiveCoreStatus s)
    {
        if (s is null) return;
        Volatile.Write(ref _pendingAdaptive, s);
        Interlocked.Increment(ref _adaptiveVersion);
    }

    private void OnActionLogged(string message) => Post(() => AddLog(message));

    private void OnProgress(string message)
    {
        if (IsShutdown || string.IsNullOrWhiteSpace(message)) return;
        if (State == AppState.Boosting)
        {
            StatusText = message;
            if (IsBusy) BoostSubline = message;
        }
        AddLog(message);
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (IsShutdown || State != AppState.Boosting) return;
        _tickCount++;

        // 1. newest metrics: the in-game overlay always follows (it is visible over the game)
        int version = Volatile.Read(ref _snapshotVersion);
        if (version != _appliedVersion)
        {
            _appliedVersion = version;
            var s = Volatile.Read(ref _pendingSnapshot);
            if (s is not null)
            {
                _lastSnapshot = s;
                _dashboardStale = true;
            }
        }

        // 2. Adaptive Core status (≤ 1 Hz)
        var now = DateTime.UtcNow;
        int adaptiveVersion = Volatile.Read(ref _adaptiveVersion);
        if (adaptiveVersion != _appliedAdaptiveVersion && now - _lastAdaptiveApplyUtc >= AdaptiveInterval)
        {
            _appliedAdaptiveVersion = adaptiveVersion;
            _lastAdaptiveApplyUtc = now;
            Adaptive = Volatile.Read(ref _pendingAdaptive);
            _adaptivePanelStale = true;
            ApplyStabilizer(Adaptive?.Stabilizer);
        }

        // 2b. render GPU: unknown at boost start (e.g. loading screen) → the session keeps probing; show it once found
        if (_shownGameAdapter is null && GameAdapterText == FormatGameAdapter(null) &&
            _session?.GameAdapter is { } foundAdapter)
        {
            _shownGameAdapter = foundAdapter;
            GameAdapterText = FormatGameAdapter(foundAdapter);
        }

        // 3. dashboard bindings at a rate that matches what the user can see
        bool force = _forceViewRefresh;
        _forceViewRefresh = false;
        bool refresh = _viewActivity switch
        {
            ViewActivity.Foreground => true,
            ViewActivity.Background => force || _tickCount % BackgroundRefreshDivider == 0,
            _ => false
        };
        if (!refresh) return;

        bool dashboardChanged = false;
        if (_dashboardStale && _lastSnapshot is not null)
        {
            _dashboardStale = false;
            ApplySnapshot(_lastSnapshot);
            dashboardChanged = true;
        }
        if (_adaptivePanelStale)
        {
            _adaptivePanelStale = false;
            AdaptivePanel.Apply(Adaptive);
            dashboardChanged = true;
        }
        if (dashboardChanged) RefreshDashboard();

        var elapsed = now - _boostStartedUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        SessionElapsedText = ((int)elapsed.TotalHours).ToString("00", De) + elapsed.ToString(@"\:mm\:ss", De);
    }

    private void ApplySnapshot(MetricsSnapshot s)
    {
        // ---- frames
        var f = s.Frames;
        if (f is not null)
        {
            Fps = f.Fps;
            FpsText = Num(f.Fps, "F0");
            OnePercentLowText = Num(f.OnePercentLowFps, "F0");
            PointOnePercentLowText = Num(f.PointOnePercentLowFps, "F0");
            FrameTimeText = Num(f.AvgFrameTimeMs, "F2");
            MaxFrameTimeText = "max " + Num(f.MaxFrameTimeMs, "F1") + " ms";
            FrameTimes = f.RecentFrameTimesMs ?? Array.Empty<double>();
            HasFrameData = true;
            FrameHint = $"{f.SampleCount.ToString("N0", De)} Frames im Messfenster";
        }
        else
        {
            Fps = 0;
            FpsText = OnePercentLowText = PointOnePercentLowText = FrameTimeText = Dash;
            MaxFrameTimeText = "";
            FrameTimes = Array.Empty<double>();
            HasFrameData = false;
            FrameHint = "Keine Frame-Daten – nanos world rendert gerade nicht oder die ETW-Messung ist nicht verfügbar.";
        }

        // ---- CPU
        var c = s.Cpu;
        if (c is not null)
        {
            CpuTotal = c.TotalPercent;
            CpuTotalText = Num(c.TotalPercent, "F0");
            CpuGame = c.GameProcessPercent;
            CpuGameText = Num(c.GameProcessPercent, "F0");
            HottestThread = c.HottestGameThreadPercent;
            HottestThreadText = Num(c.HottestGameThreadPercent, "F0");
            HottestThreadIdText = c.HottestGameThreadId > 0 ? "TID " + c.HottestGameThreadId.ToString(De) : "";
            CpuBackgroundText = Num(c.BackgroundPercent, "F0");
            CpuClockText = c.EffectiveClockMhz is double mhz && mhz > 0 ? Num(mhz, "N0") : Dash;

            var per = c.PerLogicalProcessorPercent ?? Array.Empty<double>();
            if (CoreLoads.Count != per.Count)
            {
                CoreLoads.Clear();
                for (int i = 0; i < per.Count; i++) CoreLoads.Add(new CoreLoadItem(i));
            }
            for (int i = 0; i < per.Count; i++) CoreLoads[i].Percent = per[i];
        }
        else
        {
            CpuTotal = CpuGame = HottestThread = 0;
            CpuTotalText = CpuGameText = HottestThreadText = CpuBackgroundText = CpuClockText = Dash;
            HottestThreadIdText = "";
        }

        // ---- GPU
        var g = s.Gpu;
        if (g is not null && g.Available)
        {
            GpuName = string.IsNullOrWhiteSpace(g.Name) ? "GPU" : g.Name!;
            GpuSourceText = "Quelle: " + g.Source;
            GpuUtil = g.UtilizationPercent ?? 0;
            GpuUtilText = Opt(g.UtilizationPercent, "F0");
            GpuClockText = Opt(g.ClockMhz, "N0");
            GpuMemClockText = Opt(g.MemoryClockMhz, "N0");
            GpuTempText = Opt(g.TemperatureC, "F0");
            GpuHotspotText = Opt(g.HotspotC, "F0");
            GpuPowerText = Opt(g.PowerW, "F0");
            if (g.VramUsedMb is double used)
            {
                GpuVramText = g.VramTotalMb is double total && total > 0
                    ? Num(used / 1024.0, "F1") + " / " + Num(total / 1024.0, "F1")
                    : Num(used / 1024.0, "F1");
                GpuVramPercent = g.VramTotalMb is double t2 && t2 > 0 ? used / t2 * 100.0 : 0;
            }
            else
            {
                GpuVramText = Dash;
                GpuVramPercent = 0;
            }

            var parts = new List<string>(2);
            if (g.ChillEnabled is bool chill) parts.Add("Chill: " + (chill ? "an" : "aus"));
            if (g.FrtcEnabled is bool frtc)
                parts.Add(frtc ? "FPS-Limit: " + (g.FrtcMaxFps is int cap ? cap.ToString(De) + " FPS" : "an") : "FPS-Limit: aus");
            GpuFeatureText = string.Join("  ·  ", parts);
        }
        else
        {
            GpuSourceText = "Keine GPU-Telemetrie verfügbar";
            GpuUtil = 0;
            GpuVramPercent = 0;
            GpuUtilText = GpuClockText = GpuMemClockText = GpuTempText = GpuHotspotText = GpuPowerText = GpuVramText = Dash;
            GpuFeatureText = "";
        }

        // ---- verdict
        Verdict = s.Verdict;
        VerdictText = string.IsNullOrWhiteSpace(s.VerdictText) ? "Sammle Messdaten …" : s.VerdictText;
        ApplyReport(s.Report);
    }

    private void ResetMetrics()
    {
        _lastSnapshot = null;
        _dashboardStale = false;
        Volatile.Write(ref _pendingSnapshot, null);
        _appliedVersion = Volatile.Read(ref _snapshotVersion);

        Volatile.Write(ref _pendingAdaptive, null);
        _appliedAdaptiveVersion = Volatile.Read(ref _adaptiveVersion);
        _lastAdaptiveApplyUtc = DateTime.MinValue;
        _adaptivePanelStale = false;
        Adaptive = null;
        AdaptivePanel.Reset();
        ApplyStabilizer(null);

        Fps = 0;
        FpsText = OnePercentLowText = PointOnePercentLowText = FrameTimeText = Dash;
        MaxFrameTimeText = "";
        FrameTimes = Array.Empty<double>();
        HasFrameData = false;
        FrameHint = "Warte auf die ersten Frames …";
        CpuTotal = CpuGame = HottestThread = 0;
        CpuTotalText = CpuGameText = HottestThreadText = CpuBackgroundText = CpuClockText = Dash;
        HottestThreadIdText = "";
        foreach (var core in CoreLoads) core.Percent = 0;
        GpuName = "GPU";
        GpuSourceText = "";
        GpuUtil = 0;
        GpuVramPercent = 0;
        GpuUtilText = GpuClockText = GpuMemClockText = GpuTempText = GpuHotspotText = GpuPowerText = GpuVramText = Dash;
        GpuFeatureText = "";
        Verdict = Bottleneck.Unknown;
        VerdictText = "Sammle Messdaten …";
        ApplyReport(null);
        ResetDashboard();
    }

    // ================================================================== overlay
    private OverlayController CreateOverlay()
    {
        var overlay = new OverlayController(_cfg,
            () => Volatile.Read(ref _pendingSnapshot) ?? _lastSnapshot,
            () => !IsShutdown && State == AppState.Boosting && (_session is not null || _isDesignPreview),
            () => _game?.Pid ?? 0);
        overlay.PropertyChanged += OnOverlayPropertyChanged;
        return overlay;
    }

    private bool _fullscreenHintShown;

    private void OnOverlayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsShutdown) return;
        switch (e.PropertyName)
        {
            case nameof(OverlayController.Enabled):
                OnPropertyChanged(nameof(IsOverlayEnabled));
                break;
            case nameof(OverlayController.ShowExclusiveFullscreenHint):
                if (Overlay.ShowExclusiveFullscreenHint && !_fullscreenHintShown && IsOverlayEnabled)
                {
                    _fullscreenHintShown = true;
                    AddLog("Echtes exklusives Vollbild erkannt (Vollbildoptimierungen aus) – " + Overlay.DisplayModeEffectText);
                    ShowToast("nanos world läuft im echten exklusiven Vollbild",
                        Overlay.DisplayModeEffectText + " Für das Overlay über dem Spiel: „Randloses Vollbild“ wählen oder die " +
                        "Windows-Vollbildoptimierungen für nanos world wieder einschalten.",
                        isError: false);
                }
                break;
        }
    }

    private void UpdateOverlayVisibility()
    {
        if (IsShutdown) return;
        Overlay.Refresh();
    }

    // ================================================================== helpers
    private bool IsShutdown => Volatile.Read(ref _shutdown) != 0;

    private bool SameGame(GameProcessInfo g) =>
        _game is not null && _game.Pid == g.Pid && _game.StartTime == g.StartTime;

    private bool IsGameAlive(GameProcessInfo g)
    {
        try
        {
            var current = _detector?.Current;
            if (current is null || current.Pid != g.Pid) return false;
            return g.StartTime == 0 || ProcessIdentity.IsSameProcess(g.Pid, g.StartTime);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Prozessstatus nicht abfragbar.", ex);
            return false;
        }
    }

    private void SetGame(GameProcessInfo g)
    {
        _game = g;
        GamePid = g.Pid;
        GameName = "nanos world";
        GameProcessText = $"{BoosterConfig.StripExe(g.Name)}.exe  ·  PID {g.Pid.ToString(De)}";
        GameImagePath = string.IsNullOrEmpty(g.ImagePath) ? "Pfad nicht verfügbar (eingeschränkte Rechte)" : g.ImagePath!;
        RefreshCommands();
    }

    private void ClearGame()
    {
        _game = null;
        GamePid = 0;
        GameProcessText = "";
        GameImagePath = "";
        Findings.Clear();
        FindingsSummary = "";
        _shownGameAdapter = null;
        GameAdapterText = Dash;
        RefreshCommands();
    }

    private void AddLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        message = message.Trim();
        var now = DateTime.Now;
        // BoostSession may report the same step via IProgress and ActionLogged – show it once.
        if (message == _lastLogText && (now - _lastLogTime).TotalSeconds < 3) return;
        _lastLogText = message;
        _lastLogTime = now;
        ActionLog.Insert(0, now.ToString("HH:mm:ss", De) + "   " + message);
        while (ActionLog.Count > MaxLogEntries) ActionLog.RemoveAt(ActionLog.Count - 1);
    }

    private void OpenFolder(string path)
    {
        try
        {
            // Created through the junction guard: this instance may be elevated and the data dir is user-writable.
            using (var pin = DataDirGuard.Pin(path))
            {
                if (pin is null) throw new IOException("Der Ordner hat die Sicherheitsprüfung nicht bestanden.");
            }
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + path + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Ordner '{path}' konnte nicht geöffnet werden.", ex);
            StatusText = "Ordner konnte nicht geöffnet werden: " + path;
        }
    }

    private void Post(Action action)
    {
        if (IsShutdown) return;
        try
        {
            _dispatcher.InvokeAsync(() =>
            {
                if (IsShutdown) return;
                try { action(); }
                catch (Exception ex) { Log.Error(Src, "UI-Aktualisierung fehlgeschlagen.", ex); }
            }, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Dispatcher nicht verfügbar.", ex);
        }
    }

    private void RefreshCommands()
    {
        StartCommand?.RaiseCanExecuteChanged();
        StopCommand?.RaiseCanExecuteChanged();
        FixCommand?.RaiseCanExecuteChanged();
        RecheckCommand?.RaiseCanExecuteChanged();
        DismissErrorCommand?.RaiseCanExecuteChanged();
        _showOnboardingCommand?.RaiseCanExecuteChanged();
        // Einstellungen → automatischer Boost: deferred so it never runs inside a state transition.
        if (_cfg.Settings.AutoBoostOnGameStart && State == AppState.Ready) Post(TryAutoBoost);
    }

    private static string Num(double v, string format) =>
        double.IsFinite(v) ? v.ToString(format, De) : Dash;

    private static string Opt(double? v, string format) =>
        v is double d && double.IsFinite(d) ? d.ToString(format, De) : Dash;

    // ================================================================== shutdown
    /// <summary>
    /// Idempotent, synchronous: stops detection, closes the overlay and – if a session exists – restores every
    /// change before returning. Safe to call from the UI thread (all awaited work runs on the thread pool).
    /// If the restore hangs, the watchdog process and the journal take over after this process exits.
    /// </summary>
    public void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) != 0) return;
        Log.Info(Src, "Anwendung wird beendet.");

        try { _uiTimer.Stop(); } catch (Exception ex) { Log.Warn(Src, "UI-Timer konnte nicht gestoppt werden.", ex); }
        try { _toastTimer.Stop(); } catch (Exception ex) { Log.Warn(Src, "Hinweis-Timer konnte nicht gestoppt werden.", ex); }
        try { Overlay.Dispose(); } catch (Exception ex) { Log.Warn(Src, "Overlay konnte nicht beendet werden.", ex); }
        DisposeEmergencyHotkey();

        try
        {
            Update.PropertyChanged -= OnUpdatePropertyChanged;
            // Stops the periodic update check / an unfinished download. (Cast via object: the updater type may or may not
            // be disposable.)
            if ((object)Update is IDisposable disposableUpdate) disposableUpdate.Dispose();
        }
        catch (Exception ex) { Log.Warn(Src, "Updater konnte nicht beendet werden.", ex); }

        if (_detector is not null)
        {
            try
            {
                _detector.GameStarted -= OnGameStarted;
                _detector.GameStageChanged -= OnGameStageChanged;
                _detector.GameExited -= OnGameExited;
                _detector.Dispose();
            }
            catch (Exception ex) { Log.Warn(Src, "Spielerkennung konnte nicht beendet werden.", ex); }
        }

        var session = Interlocked.Exchange(ref _session, null);
        if (session is null) return;

        DetachSession(session);

        try
        {
            var start = _startWork;
            if (start is not null && !start.IsCompleted && !start.Wait(TimeSpan.FromSeconds(30)))
                Log.Warn(Src, "Boost-Start hängt – Wiederherstellung wird trotzdem ausgeführt.");
        }
        catch (Exception ex) { Log.Warn(Src, "Boost-Start endete mit Fehler.", ex); }

        bool restored = false;
        try
        {
            var pending = _stopWork;
            Task<RestoreReport> stop = pending ?? Task.Run(() => session.StopAndRestoreAsync());
            if (stop.Wait(TimeSpan.FromSeconds(90)))
            {
                var r = stop.Result;
                Log.Info(Src, $"Wiederherstellung beim Beenden: {r.Restored} zurückgesetzt, {r.Failed} fehlgeschlagen.");
                restored = true;
            }
            else
            {
                Log.Warn(Src, "Wiederherstellung dauert zu lange – der Wächterprozess übernimmt nach dem Beenden.");
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Wiederherstellung beim Beenden fehlgeschlagen – der Wächterprozess übernimmt.", ex);
        }

        if (restored)
        {
            try { session.Dispose(); }
            catch (Exception ex) { Log.Warn(Src, "Sitzung konnte nicht freigegeben werden.", ex); }
        }
    }

    public void Dispose() => Shutdown();

    // ================================================================== INotifyPropertyChanged
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
