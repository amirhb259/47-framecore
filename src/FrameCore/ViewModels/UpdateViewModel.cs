using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FrameCore.Core;
using FrameCore.Update;

namespace FrameCore.ViewModels;

/// <summary>
/// Bindable state of the auto-updater (title-bar icon, footer version, update overlay). Checks automatically 10 s after
/// start and then every 6 h; downloads and installs only after an explicit click on
/// <see cref="DownloadAndInstallCommand"/> (= user consent). Must be created on the UI thread.
/// </summary>
public sealed class UpdateViewModel : INotifyPropertyChanged, IDisposable
{
    private const string Src = "Update";
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    private readonly Func<Task> _restoreBeforeInstall;
    private readonly UpdateService _service;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _cts;
    private UpdateInfo? _info;
    private string? _downloadedPath;
    private DateTime? _lastCheckLocal;
    private bool _disposed;

    public UpdateViewModel(Func<Task> restoreBeforeInstall)
    {
        _restoreBeforeInstall = restoreBeforeInstall ?? throw new ArgumentNullException(nameof(restoreBeforeInstall));
        _dispatcher = Dispatcher.CurrentDispatcher;
        _service = new UpdateService();

        CheckCommand = new Command(() => _ = CheckAsync(userInitiated: true), () => !IsBusy && !_installing);
        OpenOverlayCommand = new Command(() => IsOverlayOpen = true);
        CloseOverlayCommand = new Command(() => IsOverlayOpen = false, () => !_installing);
        DownloadAndInstallCommand = new Command(() => _ = DownloadAndInstallAsync(),
            () => _info != null && CanAutoInstall && !IsBusy && !_installing);
        CancelCommand = new Command(Cancel, () => State is UpdateState.Checking or UpdateState.Downloading);
        OpenReleasePageCommand = new Command(OpenReleasePage);

        _statusText = $"Version {CurrentVersion}";
        // Normal priority: the ambient animation clock also runs at Normal, so a Background timer could be starved on a
        // busy UI thread (observed once: no automatic check at all). The tick itself only starts the async check.
        _timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = FirstCheckDelay };
        _timer.Tick += OnTimerTick;
        if (!DemoMode.IsActive) _timer.Start(); // screenshot mode: no network request to GitHub
    }

    // =============================================================================================== bindable state

    private UpdateState _state = UpdateState.Idle;
    public UpdateState State
    {
        get => _state;
        private set
        {
            if (!SetField(ref _state, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsUpdateAvailable));
            RefreshCommands();
        }
    }

    /// <summary>A verified newer version is known (red dot on the title-bar icon).</summary>
    public bool IsUpdateAvailable => _info != null && State is not (UpdateState.Checking or UpdateState.UpToDate);

    public bool IsBusy => State is UpdateState.Checking or UpdateState.Downloading or UpdateState.Verifying or UpdateState.Installing;

    private string? _availableVersion;
    public string? AvailableVersion { get => _availableVersion; private set => SetField(ref _availableVersion, value); }

    private string? _changelog;
    /// <summary>Release notes of the available version (Markdown).</summary>
    public string? Changelog { get => _changelog; private set => SetField(ref _changelog, value); }

    private double _progressPercent;
    public double ProgressPercent { get => _progressPercent; private set => SetField(ref _progressPercent, value); }

    private string _progressText = "";
    /// <summary>e.g. "12,4 / 48,0 MB".</summary>
    public string ProgressText { get => _progressText; private set => SetField(ref _progressText, value); }

    private string _speedText = "";
    /// <summary>e.g. "6,2 MB/s".</summary>
    public string SpeedText { get => _speedText; private set => SetField(ref _speedText, value); }

    private string _etaText = "";
    /// <summary>e.g. "noch 6 s".</summary>
    public string EtaText { get => _etaText; private set => SetField(ref _etaText, value); }

    private string _statusText;
    public string StatusText { get => _statusText; private set => SetField(ref _statusText, value); }

    private string? _errorText;
    public string? ErrorText { get => _errorText; private set => SetField(ref _errorText, value); }

    private bool _isOverlayOpen;
    public bool IsOverlayOpen
    {
        get => _isOverlayOpen;
        set
        {
            if (!value && _installing) return;
            SetField(ref _isOverlayOpen, value);
        }
    }

    /// <summary>"v2.0.0"</summary>
    public string CurrentVersion => AppInfo.DisplayVersion;

    private bool _canAutoInstall = true;
    /// <summary>False when the update has to be installed manually (portable copy, too old for a direct update).</summary>
    public bool CanAutoInstall { get => _canAutoInstall; private set => SetField(ref _canAutoInstall, value); }

    private string? _manualInstallHint;
    /// <summary>German reason why <see cref="CanAutoInstall"/> is false; null otherwise.</summary>
    public string? ManualInstallHint { get => _manualInstallHint; private set => SetField(ref _manualInstallHint, value); }

    private DateTimeOffset? _publishedAt;
    /// <summary>Release date of the available version.</summary>
    public DateTimeOffset? PublishedAt { get => _publishedAt; private set => SetField(ref _publishedAt, value); }

    private bool _installing;

    public ICommand CheckCommand { get; }
    public ICommand OpenOverlayCommand { get; }
    public ICommand CloseOverlayCommand { get; }
    /// <summary>Only executed by an explicit click – this is the user's consent to download and install.</summary>
    public ICommand DownloadAndInstallCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenReleasePageCommand { get; }

    // =============================================================================================== check

    // ------------------------------------------------------------------ settings (Einstellungen → Updates)
    /// <summary>Periodic background checks (off: only the manual "Nach Updates suchen").</summary>
    public bool AutomaticChecks { get; set; } = true;
    /// <summary>Raise <see cref="UpdateFound"/> for automatically found updates.</summary>
    public bool NotifyOnUpdate { get; set; } = true;
    /// <summary>Download and install a signed update found by an automatic check (= standing consent from the settings).</summary>
    public bool InstallAutomatically { get; set; }
    /// <summary>Returns true while an automatic installation must not start (e.g. during a boost).</summary>
    public Func<bool>? AutoInstallBlocked { get; set; }
    /// <summary>An automatic check found an update (version text). Raised on the UI thread.</summary>
    public event Action<string>? UpdateFound;

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _timer.Interval = CheckInterval;
        if (!AutomaticChecks) return;
        if (IsBusy || _installing || State is UpdateState.ReadyToInstall) return;
        // Do not change the state under an open overlay; a known update is re-checked only to pick up a newer release.
        if (IsOverlayOpen) return;
        _ = CheckAsync(userInitiated: false);
    }

    /// <summary>Checks GitHub now. Automatic checks stay quiet about transient problems (offline, rate limit).</summary>
    public async Task CheckAsync(bool userInitiated)
    {
        if (_disposed || IsBusy || _installing) return;
        var cts = NewCts();
        var previousState = State;
        State = UpdateState.Checking;
        StatusText = "Suche nach Updates …";
        ErrorText = null;
        try
        {
            var info = await _service.CheckAsync(cts.Token).ConfigureAwait(true);
            _lastCheckLocal = DateTime.Now;
            if (info == null)
            {
                ClearUpdate();
                State = UpdateState.UpToDate;
                StatusText = $"{CurrentVersion} ist aktuell · geprüft {_lastCheckLocal:HH:mm} Uhr";
                return;
            }

            SetUpdate(info);
            State = UpdateState.Available;
            StatusText = CanAutoInstall
                ? $"Update auf {AvailableVersion} verfügbar"
                : $"Update auf {AvailableVersion} verfügbar – manuelle Installation nötig";
            if (!userInitiated)
            {
                if (NotifyOnUpdate) UpdateFound?.Invoke(AvailableVersion ?? "");
                if (InstallAutomatically && CanAutoInstall && AutoInstallBlocked?.Invoke() != true &&
                    DownloadAndInstallCommand.CanExecute(null))
                {
                    Log.Info(Src, $"Automatische Installation von {AvailableVersion} (Einstellung „Updates automatisch installieren“).");
                    DownloadAndInstallCommand.Execute(null);
                }
            }
        }
        catch (OperationCanceledException)
        {
            State = _info != null ? UpdateState.Available : previousState == UpdateState.UpToDate ? UpdateState.UpToDate : UpdateState.Idle;
            StatusText = "Suche abgebrochen";
        }
        catch (UpdateException ex) when (ex is not UpdateVerificationException && ex.IsTransient && !userInitiated)
        {
            Log.Info(Src, "Automatische Update-Prüfung: " + ex.Message);
            State = _info != null ? UpdateState.Available : UpdateState.Idle;
            StatusText = ex.Message;
        }
        catch (UpdateException ex)
        {
            if (ex is UpdateVerificationException) ClearUpdate();
            Log.Warn(Src, "Update-Prüfung fehlgeschlagen: " + ex.Message);
            State = UpdateState.Failed;
            ErrorText = ex.Message;
            StatusText = "Update-Prüfung fehlgeschlagen";
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Update-Prüfung: unerwarteter Fehler", ex);
            State = UpdateState.Failed;
            ErrorText = "Unerwarteter Fehler bei der Update-Prüfung: " + ex.Message;
            StatusText = "Update-Prüfung fehlgeschlagen";
        }
        finally
        {
            ReleaseCts(cts);
        }
    }

    private void SetUpdate(UpdateInfo info)
    {
        bool changed = _info?.Manifest.Version != info.Manifest.Version;
        _info = info;
        if (changed) _downloadedPath = null;
        AvailableVersion = "v" + info.Manifest.Version.TrimStart('v', 'V');
        Changelog = string.IsNullOrWhiteSpace(info.Manifest.Changelog) ? "Keine Versionshinweise vorhanden." : info.Manifest.Changelog;
        PublishedAt = info.Manifest.PublishedAt;
        ManualInstallHint = _service.GetManualInstallReason(info);
        CanAutoInstall = ManualInstallHint == null;
        OnPropertyChanged(nameof(IsUpdateAvailable));
        RefreshCommands();
    }

    private void ClearUpdate()
    {
        _info = null;
        _downloadedPath = null;
        AvailableVersion = null;
        Changelog = null;
        PublishedAt = null;
        ManualInstallHint = null;
        CanAutoInstall = true;
        ResetProgress();
        OnPropertyChanged(nameof(IsUpdateAvailable));
        RefreshCommands();
    }

    // =============================================================================================== download + install

    private async Task DownloadAndInstallAsync()
    {
        var info = _info;
        if (_disposed || info == null || IsBusy || _installing || !CanAutoInstall) return;
        Log.Info(Src, $"Benutzer hat dem Update auf {info.Manifest.Version} zugestimmt");
        var cts = NewCts();
        ErrorText = null;
        try
        {
            // 1. download (+ size/SHA-256 verification against the signed manifest)
            State = UpdateState.Downloading;
            StatusText = $"Lade {AvailableVersion} herunter …";
            ResetProgress();
            ProgressText = FormatProgress(0, info.Manifest.Installer.Size);
            var progress = new Progress<DownloadProgress>(OnProgress); // created on the UI thread → reports marshalled
            string path = await _service.DownloadAsync(info, progress, cts.Token).ConfigureAwait(true);
            _downloadedPath = path;

            // DownloadAsync returns only after size and SHA-256 matched the signed manifest – report what was checked.
            State = UpdateState.Verifying;
            StatusText = "Installer geprüft: Größe und SHA-256 stimmen mit dem signierten Manifest überein";
            SpeedText = "";
            EtaText = "";
            ProgressPercent = 100;
            ReleaseCts(cts);
            cts = null;

            // 2. stop an active boost so every system change is reverted before the app exits
            State = UpdateState.ReadyToInstall;
            _installing = true;
            RefreshCommands();
            StatusText = "Aktive Optimierungen werden zurückgesetzt …";
            try
            {
                await _restoreBeforeInstall().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung vor dem Update fehlgeschlagen", ex);
                throw new UpdateException("Aktive Optimierungen konnten nicht zurückgesetzt werden – Update abgebrochen.", ex);
            }

            // 3. hand over to the update helper (may show a UAC prompt – off the UI thread)
            State = UpdateState.Installing;
            StatusText = "Installation wird gestartet …";
            bool started = await Task.Run(() => _service.StartInstall(info, path)).ConfigureAwait(true);
            if (!started) throw new UpdateException(_service.LastError ?? "Die Installation konnte nicht gestartet werden.");

            StatusText = "Neustart …";
            Log.Info(Src, "Update-Helfer übernimmt – Anwendung wird beendet");
            ShutdownForUpdate();
        }
        catch (OperationCanceledException)
        {
            _installing = false;
            ResetProgress();
            State = UpdateState.Available;
            StatusText = "Download abgebrochen";
        }
        catch (Exception ex)
        {
            _installing = false;
            string message = ex is UpdateException ? ex.Message : "Unerwarteter Fehler: " + ex.Message;
            if (ex is not UpdateException) Log.Error(Src, "Update fehlgeschlagen", ex);
            else Log.Warn(Src, "Update fehlgeschlagen: " + message);
            if (ex is UpdateVerificationException) _downloadedPath = null;
            State = UpdateState.Failed;
            ErrorText = message;
            StatusText = "Update fehlgeschlagen";
        }
        finally
        {
            if (cts != null) ReleaseCts(cts);
            RefreshCommands();
        }
    }

    private void OnProgress(DownloadProgress p)
    {
        if (State != UpdateState.Downloading) return;
        ProgressPercent = p.TotalBytes > 0 ? Math.Clamp(100.0 * p.BytesReceived / p.TotalBytes, 0, 100) : 0;
        ProgressText = FormatProgress(p.BytesReceived, p.TotalBytes);
        // Measured values only: speed and ETA stay empty until there is a measurement and disappear again while the
        // connection stalls (the service keeps sampling the unchanged byte count, so the moving average falls to zero).
        SpeedText = p.BytesPerSecond > 0 ? FormatSpeed(p.BytesPerSecond) : "";
        EtaText = p.Eta is { } eta ? FormatEta(eta) : "";
        if (p.BytesReceived >= p.TotalBytes && p.TotalBytes > 0)
        {
            State = UpdateState.Verifying;
            StatusText = "Prüfsumme (SHA-256) wird mit dem signierten Manifest verglichen …";
        }
    }

    private static void ShutdownForUpdate()
    {
        var app = Application.Current;
        if (app == null) return;
        // Closing the main window runs the normal shutdown path (MainViewModel.Shutdown, journal restore, logger).
        if (app.MainWindow is { } window)
        {
            try
            {
                window.Close();
                return;
            }
            catch (InvalidOperationException ex)
            {
                Log.Debug(Src, "Hauptfenster bereits geschlossen: " + ex.Message);
            }
        }
        app.Shutdown(0);
    }

    private void Cancel()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OpenReleasePage()
    {
        string url = _info?.ReleaseUrl ?? UpdateService.ReleasesPageUrl;
        if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) url = UpdateService.ReleasesPageUrl;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Release-Seite konnte nicht geöffnet werden", ex);
            ErrorText = "Die Release-Seite konnte nicht geöffnet werden: " + ex.Message;
        }
    }

    // =============================================================================================== formatting

    private void ResetProgress()
    {
        ProgressPercent = 0;
        ProgressText = "";
        SpeedText = "";
        EtaText = "";
    }

    internal static string FormatProgress(long received, long total) =>
        $"{(received / 1048576.0).ToString("0.0", De)} / {(total / 1048576.0).ToString("0.0", De)} MB";

    internal static string FormatSpeed(double bytesPerSecond) =>
        bytesPerSecond >= 1048576
            ? $"{(bytesPerSecond / 1048576.0).ToString("0.0", De)} MB/s"
            : $"{(bytesPerSecond / 1024.0).ToString("0", De)} KB/s";

    internal static string FormatEta(TimeSpan eta)
    {
        if (eta < TimeSpan.Zero) eta = TimeSpan.Zero;
        if (eta.TotalHours >= 1) return $"noch {(int)eta.TotalHours} h {eta.Minutes} min";
        if (eta.TotalMinutes >= 1) return $"noch {(int)eta.TotalMinutes} min {eta.Seconds} s";
        return $"noch {Math.Max(1, (int)Math.Ceiling(eta.TotalSeconds))} s";
    }

    // =============================================================================================== plumbing

    private CancellationTokenSource NewCts()
    {
        var cts = new CancellationTokenSource();
        _cts = cts;
        RefreshCommands();
        return cts;
    }

    private void ReleaseCts(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_cts, cts)) _cts = null;
        cts.Dispose();
    }

    private void RefreshCommands()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(RefreshCommands));
            return;
        }
        foreach (var c in new[] { CheckCommand, OpenOverlayCommand, CloseOverlayCommand, DownloadAndInstallCommand, CancelCommand, OpenReleasePageCommand })
            (c as Command)?.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        Cancel();
        _service.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        if (_dispatcher.CheckAccess()) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        else _dispatcher.BeginInvoke(new Action(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name))));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    /// <summary>Self-contained ICommand (keeps this view model independent of the UI owner's helpers).</summary>
    private sealed class Command : ICommand
    {
        private readonly Action _execute;
        private readonly Func<bool>? _canExecute;

        public Command(Action execute, Func<bool>? canExecute = null)
        {
            _execute = execute;
            _canExecute = canExecute;
        }

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter)
        {
            try { return _canExecute?.Invoke() ?? true; }
            catch (Exception ex)
            {
                Log.Warn(Src, "CanExecute fehlgeschlagen", ex);
                return false;
            }
        }

        public void Execute(object? parameter)
        {
            if (!CanExecute(parameter)) return;
            try { _execute(); }
            catch (Exception ex) { Log.Error(Src, "Update-Befehl fehlgeschlagen", ex); }
        }

        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
