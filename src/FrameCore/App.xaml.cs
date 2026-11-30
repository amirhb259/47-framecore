using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using FrameCore.Core;
using FrameCore.Engine;
using FrameCore.Update;
using FrameCore.ViewModels;

namespace FrameCore;

/// <summary>
/// Application entry. Modes:
/// <list type="bullet">
/// <item><c>--watchdog &lt;pid&gt;</c>: hidden safety net, no window – waits for the booster process to exit and reverts
///   whatever is left in the journal.</item>
/// <item><c>--update-helper &lt;plan&gt;</c>: installs a verified update (backup, silent setup, health check, rollback);
///   only a small status window, never the main window, never the single-instance mutex.</item>
/// <item><c>--restore-all</c>: headless – reverts every pending journal entry, stops leftover ETW sessions and exits
///   (run elevated by the uninstaller). <c>--restore-all --at-logon</c> = reboot recovery started by Windows from
///   HKCU\…\RunOnce (registered while a session has pending changes, see <see cref="RebootRecovery"/>); only this run
///   asks for elevation itself, and only when the remaining entries need admin rights.</item>
/// <item>normal: single instance, crash recovery of a previous session, then the main window.
///   <c>--elevated-start --consented-game &lt;pid&gt;:&lt;starttime&gt;</c> = relaunched elevated after consent (auto-start
///   boost, only for that game instance and only within 60 s), <c>--recover</c> = relaunched
///   elevated to restore a previous session, <c>--post-update &lt;oldVersion&gt;</c> = first start after an update
///   (writes the health marker once the window is rendered), <c>--update-failed "&lt;reason&gt;"</c> = restarted after a
///   rolled-back update.</item>
/// </list>
/// </summary>
public partial class App : Application
{
    private const string Src = "App";
    private const string AppTitle = "47 FRAMECORE";
    private const string InstanceMutexName = @"Local\47FrameCore.App";
    private const string ArgWatchdog = "--watchdog";
    private const string ArgElevatedStart = MainViewModel.ArgElevatedStart;
    private const string ArgRecover = "--recover";
    private const string ArgPostUpdate = "--post-update";
    private const string ArgUpdateFailed = "--update-failed";
    private const string ArgRestoreAll = "--restore-all";

    /// <summary>Delay before stale update downloads/staging copies are cleaned up (keeps the startup light).</summary>
    private static readonly TimeSpan UpdateCleanupDelay = TimeSpan.FromSeconds(30);
    /// <summary>--restore-all: how long to wait for a running instance to close before restoring underneath it.</summary>
    private static readonly TimeSpan RestoreAllInstanceWait = TimeSpan.FromSeconds(15);
    /// <summary>A normal start waits this long for a running --restore-all (reboot recovery / uninstaller) to finish.</summary>
    private static readonly TimeSpan RestoreAllRunWait = TimeSpan.FromSeconds(90);
    /// <summary>Held by a running --restore-all so a normal start can tell it apart from a second app instance.</summary>
    private const string RestoreAllMutexName = @"Local\47FrameCore.RestoreAll";

    /// <summary>The un-elevated instance that relaunched us may still be shutting down and hold the instance mutex.</summary>
    private static readonly TimeSpan RelaunchInstanceWait = TimeSpan.FromSeconds(20);
    /// <summary>How long a new instance waits for a still-running watchdog of a crashed session.</summary>
    private static readonly TimeSpan WatchdogSettleWait = TimeSpan.FromSeconds(45);
    /// <summary>Total time the belt-and-braces restore may take while Windows ends the session (logoff/shutdown).</summary>
    private static readonly TimeSpan SessionEndRestoreBudget = TimeSpan.FromSeconds(20);

    private static int _emergencyRestoreDone;
    private static int _fatalHandled;
    private static volatile bool _isWatchdog;
    private static volatile bool _isPrimaryInstance;
    /// <summary>Update helper / --restore-all: no main window, no message boxes from the global error handlers.</summary>
    private static volatile bool _isHeadless;

    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private MainViewModel? _viewModel;
    private FileLogger? _logger;

    /// <summary>Configuration loaded at startup.</summary>
    public static BoosterConfig Config { get; private set; } = new();

    /// <summary>The change journal of this process (set during startup).</summary>
    public static IChangeJournal Journal { get; private set; } = null!;

    private static bool LegacyJournalHasEntries()
    {
        try
        {
            string path = Path.Combine(LegacyIdentity.DataDir, "journal.json");
            return File.Exists(path) && new ChangeJournal(path, LegacyIdentity.DataDir).HasPendingEntries;
        }
        catch { return true; } // unknown → keep the old RunOnce value (it starts the compatibility launcher → recovery)
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] args = e.Args ?? Array.Empty<string>();
        bool launcherRequested = TryGetWatchdogPid(args, Watchdog.LauncherArgument, out int launcherPid, out long launcherParentStart);
        bool watchdogRequested = TryGetWatchdogPid(args, ArgWatchdog, out int watchdogPid, out long watchdogParentStart)
                                 && !launcherRequested;
        _isWatchdog = watchdogRequested || launcherRequested;

        // 1. core runtime --------------------------------------------------------------
        try
        {
            // Folders are created through the junction guard (this process may be elevated, the data dir is user-writable).
            foreach (string dir in new[] { AppPaths.LogDir, AppPaths.SessionDir })
            {
                using var pin = DataDirGuard.Pin(dir);
                if (pin is null || !Directory.Exists(dir))
                    throw new IOException($"Ordner '{dir}' konnte nicht sicher angelegt werden.");
            }
        }
        catch (Exception ex)
        {
            if (!_isWatchdog)
                ShowMessage($"Der Datenordner konnte nicht angelegt werden:\n{AppPaths.DataDir}\n\n{ex.Message}",
                    MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _logger = new FileLogger(AppPaths.LogDir);
        Log.Instance = _logger;
        RegisterGlobalExceptionHandlers();

        // 1b. watchdog launcher: start the real watchdog detached and exit at once (breaks the parent-process link) ------
        if (launcherRequested)
        {
            int code = Watchdog.RunLauncher(launcherPid, launcherParentStart);
            Log.Info(Src, code > 0
                ? $"Watchdog-Starter: Watchdog PID {code} für Prozess {launcherPid} gestartet"
                : $"Watchdog-Starter: Start für Prozess {launcherPid} fehlgeschlagen");
            Shutdown(code);
            return;
        }

        // 1c. update helper: needs neither config nor journal and must not take the single-instance mutex ----------
        if (!_isWatchdog && TryGetArgValue(args, UpdateHelper.Argument, out string? planPath))
        {
            _isHeadless = true;
            StartUpdateHelper(planPath);
            return;
        }

        // 1d. rebranding: settings, update floor, GPU backup and pending journal entries of "47 ZENKAI BOOSTER" move over
        //     (non-elevated only); the old Run/RunOnce values are removed once nothing is pending in the old journal.
        if (!_isWatchdog)
        {
            LegacyIdentity.MigrateDataDir((path, root) => new ChangeJournal(path, root));
            if (!Elevation.IsElevated && !LegacyJournalHasEntries()) LegacyIdentity.RemoveLegacyWindowsEntries(out _);
        }

        Config = BoosterConfig.LoadOrCreate();
        var journal = new ChangeJournal(AppPaths.JournalPath);
        // Reboot recovery: RunOnce value while entries are pending, removed once the journal is empty (every process –
        // app, watchdog, restore run – keeps it in sync under the journal's cross-process lock).
        journal.PendingStateChanged = RebootRecovery.Default.OnPendingStateChanged;
        Journal = journal;

        bool restoreAll = !_isWatchdog && HasArg(args, ArgRestoreAll);
        Log.Info(Src, string.Format(CultureInfo.InvariantCulture,
            "Start v{0} | PID {1} | Administrator: {2} | Modus: {3} | Argumente: {4}",
            AppInfo.Version, Environment.ProcessId, Elevation.IsElevated ? "ja" : "nein",
            _isWatchdog ? "Watchdog" : restoreAll ? "Alles zurücksetzen" : "App", args.Length == 0 ? "-" : string.Join(' ', args)));

        // 2. watchdog mode ---------------------------------------------------------------
        if (_isWatchdog)
        {
            if (watchdogPid <= 0)
            {
                Log.Error(Src, "Watchdog-Modus ohne gültige Prozess-ID");
                Shutdown(2);
                return;
            }
            StartWatchdog(watchdogPid, watchdogParentStart);
            return;
        }

        // 2b. uninstaller: revert everything and exit (no window, no prompts) ------------------
        if (restoreAll)
        {
            _isHeadless = true;
            Shutdown(RunRestoreAll(HasArg(args, RebootRecovery.AtLogonArgument)));
            return;
        }

        // 3. single instance -------------------------------------------------------------
        bool postUpdate = TryGetArgValue(args, ArgPostUpdate, out string? oldVersion);
        bool updateFailed = TryGetArgValue(args, ArgUpdateFailed, out string? failReason);
        // Started by the update helper right after the previous instance exited – it may still release the mutex.
        bool relaunched = HasArg(args, ArgElevatedStart) || HasArg(args, ArgRecover) || postUpdate || updateFailed;
#if DEBUG
        // Layout review (ZB_UI_SNAPSHOT): a render-only instance next to a running one – no lock, no recovery, no journal
        // writes, never the primary instance (so no restore on exit). Not compiled into Release builds.
        bool uiSnapshot = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ZB_UI_SNAPSHOT"));
        // ZB_UI_NO_TRAY=1: layout review / screen captures stay visible even when the user enabled the tray start.
        bool forceVisible = uiSnapshot || Environment.GetEnvironmentVariable("ZB_UI_NO_TRAY") == "1";
#else
        const bool uiSnapshot = false;
        const bool forceVisible = false;
#endif
        bool acquired = uiSnapshot || AcquireSingleInstance(relaunched ? RelaunchInstanceWait : TimeSpan.Zero);
        if (!acquired && IsRestoreAllRunning())
        {
            // The reboot-recovery run (RunOnce at logon) or the uninstaller holds the instance mutex while it restores –
            // wait for it instead of reporting "already running"; recovery below then finds an empty journal.
            Log.Info(Src, "Wiederherstellung nach Neustart läuft gerade – warte auf deren Abschluss");
            ReleaseInstanceMutex();
            acquired = AcquireSingleInstance(RestoreAllRunWait);
            Journal.Reload();
        }
        if (!acquired)
        {
            Log.Info(Src, "Weitere Instanz läuft bereits – beende");
            ShowMessage("47 FRAMECORE läuft bereits.\nBitte das bereits geöffnete Fenster verwenden.",
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }
        _isPrimaryInstance = !uiSnapshot;
        // Journal ↔ RunOnce in line from the start: entries left over (declined recovery, failed restore) keep the reboot
        // recovery registered; a stale value from an earlier run is removed. Transitions are kept in sync by the journal.
        if (!uiSnapshot) RebootRecovery.Default.Sync(Journal.HasPendingEntries);

        // 4. crash recovery --------------------------------------------------------------
        // After an update the helper waits (time-boxed) for the health marker, which is written once the main window
        // has rendered. Recovery may wait for a watchdog, show a modal prompt or relaunch elevated – any of that before
        // the marker would make the helper roll back a good update. So it runs right after the marker instead.
        bool explicitRecover = HasArg(args, ArgRecover);
        bool deferRecovery = postUpdate;
        if (!uiSnapshot && !deferRecovery && !RecoverPreviousSession(explicitRecover))
            return; // relaunching elevated – this instance shuts down

        // 5./6. main window ---------------------------------------------------------------
        bool autoStart = HasArg(args, ArgElevatedStart) && Elevation.IsElevated;
        // Tray start: autostart with --tray, or "Minimierter Start" for an ordinary start (never for elevated/update relaunches,
        // never while the first-launch onboarding is still due – it has to be seen). A tray start shows no splash either.
        bool startInTray = !relaunched && !forceVisible && !Config.Settings.IsOnboardingPending &&
                           (HasArg(args, UI.WindowsAutoStart.TrayArgument) || Config.Settings.StartMinimizedToTray);
        // Splash: own thread, real milestones only, closed as soon as the main window has rendered (no minimum time).
        UI.StartupSplash? splash = startInTray || uiSnapshot ? null : UI.StartupSplash.Show(SplashSteps, AppInfo.DisplayVersion);
        splash?.Report("Konfiguration und Änderungsjournal geladen", 1);
        try
        {
            _viewModel = new MainViewModel(Config, Journal, autoStart);
            splash?.Report(Config.Settings.AutoDetectGame ? "Spielerkennung und Hardwareanalyse gestartet" : "Hardwareanalyse gestartet", 2);
            // Theme before the first window: snapshot the original palette, then apply the saved theme.
            UI.ThemeManager.Initialize(Resources);
            UI.ThemeManager.Apply(Config.Settings.Theme, Config.Settings.CustomAccent);
            splash?.Report($"Design „{UI.ThemeManager.Current.Name}“ angewendet", 3);
            var window = new UI.MainWindow(_viewModel);
            MainWindow = window;
            splash?.Report("Oberfläche aufgebaut – erste Darstellung …", 4);
            var vm = _viewModel;
            string? postUpdateFrom = postUpdate && SemVer.TryParse(oldVersion ?? "", out _) ? oldVersion : null;
            string? updateFailure = updateFailed ? SanitizeReason(failReason) : null;
            EventHandler? onRendered = null;
            onRendered = (_, _) =>
            {
                window.ContentRendered -= onRendered;
                LogStartupTime();
                if (splash is not null)
                {
                    splash.Complete(vm.IsOnboardingOpen ? "Bereit – Einführung wird geöffnet" : "Bereit");
                    window.RevealAfterSplash();
                }
                OnMainWindowRendered(vm, postUpdate, postUpdateFrom, updateFailure, deferRecovery, explicitRecover);
            };
            window.ContentRendered += onRendered;
            window.StartHiddenInTray = startInTray;
            if (splash is not null) window.PrepareRevealAfterSplash();
            window.Show();
            Log.Info(Src, autoStart ? "Hauptfenster geöffnet (Auto-Start nach Rechteerhöhung)" : "Hauptfenster geöffnet");
        }
        catch (Exception ex)
        {
            splash?.Abort();
            Log.Error(Src, "Hauptfenster konnte nicht erstellt werden", ex);
            EmergencyRestore();
            ShowMessage($"Das Hauptfenster konnte nicht geöffnet werden:\n{ex.Message}\n\nDetails im Protokoll:\n{AppPaths.LogDir}",
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        Log.Info(Src, $"Windows-Sitzung endet ({e.ReasonSessionEnding})");
        if (_isWatchdog || !_isPrimaryInstance) return;

        ShutdownViewModel();
        // Time-boxed: Windows kills us soon after WM_QUERYENDSESSION. RestoreCoordinator reverts the reboot-persistent
        // changes (power plan/settings, registry, Chill) first; whatever is left stays journaled for the next start.
        RestorePendingIfElevated("Sitzungsende", SessionEndRestoreBudget);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (!_isWatchdog && _isPrimaryInstance)
            {
                ShutdownViewModel();
                RestorePendingIfElevated("Programmende"); // belt and braces – MainWindow normally did it already
            }
            Log.Info(Src, $"Beendet (Exitcode {e.ApplicationExitCode})");
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Fehler beim Beenden", ex);
        }

        try { base.OnExit(e); }
        catch (Exception ex) { Log.Error(Src, "Fehler im Exit-Ereignis", ex); }

        ReleaseInstanceMutex();
        // Log.Instance stays set: late writes (e.g. finalizers) are silently ignored by a disposed FileLogger.
        _logger?.Dispose();
    }

    /// <summary>
    /// Reverts all pending journal entries once per process (used by the fatal-error paths). Skipped in watchdog mode
    /// (the parent may still be alive) and in a secondary instance (the entries belong to the running instance).
    /// </summary>
    public static RestoreReport? EmergencyRestore()
    {
        if (_isWatchdog || !_isPrimaryInstance) return null;
        if (Interlocked.Exchange(ref _emergencyRestoreDone, 1) == 1) return null;
        try
        {
            var journal = Journal;
            if (journal == null) return null;
            Log.Warn(Src, "Notfall-Wiederherstellung wird ausgeführt");
            var report = RestoreCoordinator.RestoreAll(journal, CreateHandlersSafe());
            Log.Info(Src, $"Notfall-Wiederherstellung: {report.Restored} wiederhergestellt, {report.Failed} offen");
            return report;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Notfall-Wiederherstellung fehlgeschlagen", ex);
            return null;
        }
    }

    // ------------------------------------------------------------------ watchdog

    private void StartWatchdog(int parentPid, long parentStartTime)
    {
        // Runs on a worker thread so this process keeps pumping messages (broadcasts, session end) while waiting
        // possibly for hours. Background thread: if Windows ends the session, the process may exit with it.
        var thread = new Thread(() =>
        {
            int code = 2;
            try
            {
                code = Watchdog.Run(parentPid, parentStartTime, Journal, () => RestoreHandlerRegistry.CreateAll(Config));
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Watchdog-Thread fehlgeschlagen", ex);
            }
            Log.Info(Src, $"Watchdog beendet (Exitcode {code})");
            try
            {
                Dispatcher.InvokeAsync(() => Shutdown(code));
            }
            catch
            {
                Environment.Exit(code);
            }
        })
        {
            IsBackground = true,
            Name = "FrameCoreWatchdog"
        };
        thread.Start();
    }

    // ------------------------------------------------------------------ update helper / post-update

    private void StartUpdateHelper(string? planPath)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Log.Info(Src, string.Format(CultureInfo.InvariantCulture,
            "Start v{0} | PID {1} | Administrator: {2} | Modus: Update-Helfer | Plan: {3}",
            AppInfo.Version, Environment.ProcessId, Elevation.IsElevated ? "ja" : "nein", planPath ?? "-"));
        if (string.IsNullOrWhiteSpace(planPath))
        {
            Log.Error(Src, "Update-Helfer ohne Plan-Datei gestartet");
            Shutdown(UpdateHelper.ExitInvalid);
            return;
        }

        UpdateHelperWindow? window = null;
        try
        {
            string target = "eine neue Version";
            try { target = "v" + UpdatePlan.Load(planPath).NewVersion.TrimStart('v', 'V'); }
            catch (UpdateException) { /* the helper itself reports the invalid plan */ }
            window = new UpdateHelperWindow(target);
            window.Show();
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Statusfenster des Update-Helfers nicht verfügbar – fahre ohne fort", ex);
            window = null;
        }

        var status = new Progress<string>(text =>
        {
            Log.Info("Updater", text);
            try { window?.SetStatus(text); }
            catch (Exception ex) { Log.Debug(Src, "Statusfenster nicht aktualisierbar: " + ex.Message); }
        });

        // Foreground thread: the process must not end while files are being installed or rolled back.
        var thread = new Thread(() =>
        {
            int code = UpdateHelper.ExitRollbackFailed;
            try { code = UpdateHelper.Run(planPath, status); }
            catch (Exception ex) { Log.Error(Src, "Update-Helfer fehlgeschlagen", ex); }
            Log.Info(Src, $"Update-Helfer beendet (Exitcode {code})");
            try
            {
                Dispatcher.InvokeAsync(() =>
                {
                    try { window?.CloseFinal(); }
                    catch (Exception ex) { Log.Debug(Src, "Statusfenster nicht schließbar: " + ex.Message); }
                    Shutdown(code);
                });
            }
            catch
            {
                Environment.Exit(code);
            }
        })
        {
            IsBackground = false,
            Name = "FrameCoreUpdateHelper"
        };
        thread.Start();
    }

    /// <summary>Startup milestones shown by the splash: config + journal, engine, theme, window, first frame.</summary>
    private const int SplashSteps = 5;

    private static void LogStartupTime()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var ms = (DateTime.Now - self.StartTime).TotalMilliseconds;
            Log.Info(Src, string.Format(CultureInfo.InvariantCulture, "Start bis zur ersten Darstellung: {0:0} ms", ms));
        }
        catch (Exception ex) { Log.Debug(Src, "Startdauer nicht ermittelbar: " + ex.Message); }
    }

    /// <summary>Runs once after the main window has been rendered for the first time.</summary>
    /// <param name="runDeferredRecovery">Crash recovery was skipped in <see cref="OnStartup"/> (post-update start) and
    /// runs here, after the health marker has been written.</param>
    private void OnMainWindowRendered(MainViewModel vm, bool postUpdate, string? oldVersion, string? updateFailure,
        bool runDeferredRecovery, bool explicitRecover)
    {
        if (postUpdate)
        {
            // The update helper waits for this marker; it proves the new version starts and shows its window.
            // Written before anything that may block (recovery prompt) or end this instance (elevated relaunch).
            UpdateService.WriteHealthMarker();
        }

        if (runDeferredRecovery && !RecoverPreviousSession(explicitRecover))
            return; // relaunching elevated for the recovery – this instance shuts down

        if (postUpdate)
        {
            if (oldVersion != null)
            {
                Log.Info(Src, $"Update von v{oldVersion.TrimStart('v', 'V')} auf {AppInfo.DisplayVersion} abgeschlossen");
                try { vm.NotifyUpdated(oldVersion); }
                catch (Exception ex) { Log.Warn(Src, "Update-Hinweis konnte nicht angezeigt werden", ex); }
            }
        }

        if (updateFailure != null)
        {
            Log.Warn(Src, "Neustart nach fehlgeschlagenem Update: " + updateFailure);
            try { vm.NotifyUpdateFailed(updateFailure); }
            catch (Exception ex) { Log.Warn(Src, "Update-Fehlerhinweis konnte nicht angezeigt werden", ex); }
        }

        // Remove stale downloads/staging copies later, off the UI thread (skipped while an update helper runs).
        _ = Task.Run(async () =>
        {
            await Task.Delay(UpdateCleanupDelay).ConfigureAwait(false);
            UpdateService.CleanupStaleArtifacts();
        });
    }

    private static string SanitizeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "Unbekannter Fehler beim Update.";
        var cleaned = new string(reason.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 300 ? cleaned[..300] : cleaned;
    }

    // ------------------------------------------------------------------ uninstall: restore everything

    /// <summary>
    /// <c>--restore-all</c>: reverts every pending journal entry (all owners), stops our ETW sessions and removes the
    /// per-machine update staging folder. Headless, no prompts – except in the reboot-recovery run
    /// (<paramref name="atLogon"/>, started by Windows from RunOnce): there, entries that only an administrator can revert
    /// lead to ONE elevated relaunch (UAC); entries that need no admin rights never trigger a prompt. Idempotent (every
    /// handler is), serialized against app/watchdog by the instance mutex and the restore mutex. A run that leaves entries
    /// behind registers the reboot recovery again. Returns 0 when nothing is left open.
    /// </summary>
    private int RunRestoreAll(bool atLogon)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int failed = 0;
        Mutex? marker = null;
        try
        {
            try { marker = new Mutex(false, RestoreAllMutexName); }
            catch (Exception ex) { Log.Debug(Src, $"Markierungs-Mutex nicht verfügbar ({ex.GetType().Name})"); }

            // Give a closing instance the chance to restore its own session first; holding the mutex afterwards also
            // keeps a new instance from starting while the uninstaller runs.
            bool instanceGone = AcquireSingleInstance(RestoreAllInstanceWait);
            if (!instanceGone)
                Log.Warn(Src, "Alles zurücksetzen: eine Instanz läuft noch – setze die Systemänderungen trotzdem zurück");
            if (atLogon) Log.Info(Src, "Wiederherstellung nach Neustart (RunOnce bei der Anmeldung)");

            if (Journal.HasPendingEntries) WaitForActiveWatchdogs();
            if (Journal.HasPendingEntries)
            {
                Log.Info(Src, $"Alles zurücksetzen: {Journal.Entries.Count} offene Änderung(en)");
                // Without admin rights a retry cannot succeed where the first pass was denied – one pass, then elevate.
                int attempts = atLogon && !Elevation.IsElevated ? 1 : 3;
                for (int attempt = 1; attempt <= attempts; attempt++)
                {
                    var report = RestoreCoordinator.RestoreAll(Journal, CreateHandlersSafe());
                    failed = report.Failed;
                    Log.Info(Src, $"Alles zurücksetzen (Versuch {attempt}): {report.Restored} wiederhergestellt, {report.Failed} offen");
                    if (failed == 0) break;
                    if (attempt < attempts) Thread.Sleep(2000);
                }

                if (failed > 0 && atLogon && !Elevation.IsElevated && RebootRecovery.NeedsElevation(Journal.Entries))
                {
                    Log.Info(Src, $"Wiederherstellung nach Neustart: {failed} Änderung(en) brauchen Administratorrechte – fordere sie an");
                    if (Elevation.RelaunchElevated($"{ArgRestoreAll} {RebootRecovery.AtLogonArgument}"))
                    {
                        // The elevated run takes over (it waits for this instance's mutex); the RunOnce value stays registered
                        // (finally below) until that run has emptied the journal – the journal transition removes it.
                        return 1;
                    }
                    Log.Warn(Src, "Wiederherstellung nach Neustart: Administratorrechte abgelehnt – erneuter Versuch bei der nächsten Anmeldung oder beim nächsten App-Start");
                }
            }
            else
            {
                Log.Info(Src, "Alles zurücksetzen: keine offenen Änderungen");
            }

            // Persistent per-app graphics preference ("Hohe Leistung", set only on explicit click): restore the backed-up
            // originals so uninstalling leaves no change behind. HKCU/HKU of the interactive user – works un-elevated too.
            try
            {
                if (!Gpu.GpuPreferenceStore.RevertAll())
                    Log.Warn(Src, "Alles zurücksetzen: GPU-Präferenz(en) konnten nicht vollständig zurückgesetzt werden");
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Alles zurücksetzen: GPU-Präferenzen nicht zurücksetzbar", ex);
            }

            if (!Elevation.IsElevated)
            {
                // Only a real gap is a warning: open entries that could not be restored without admin rights. Orphaned
                // ETW sessions (only possible after an elevated run) cannot be queried here and end with the next reboot.
                if (failed > 0)
                    Log.Warn(Src, $"Alles zurücksetzen ohne Administratorrechte: {failed} Änderung(en) offen – " +
                                  "mit Administratorrechten erneut ausführen");
                else
                    Log.Info(Src, "Alles zurücksetzen ohne Administratorrechte: verwaiste ETW-Sitzungen nicht geprüft " +
                                  "(sie enden spätestens beim nächsten Neustart)");
            }
            else if (instanceGone)
                StopOrphanedEtwSessions(); // a still running instance stops its own live sessions when it closes

            RemoveInstallDirStaging();
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Alles zurücksetzen fehlgeschlagen", ex);
            failed = Math.Max(failed, 1);
        }
        finally
        {
            // Windows deleted the RunOnce value before starting us: re-register while entries remain, otherwise make sure
            // no value is left (uninstall: the installer additionally deletes it after removing the files).
            bool pending = true;
            try { pending = Journal.HasPendingEntries; } catch { /* keep "pending" – fail safe */ }
            RebootRecovery.Default.Sync(pending);
            marker?.Dispose();
        }
        return failed == 0 ? 0 : 1;
    }

    /// <summary>True while a <c>--restore-all</c> run (reboot recovery, uninstaller) is active in this session.</summary>
    private static bool IsRestoreAllRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(RestoreAllMutexName, out var existing)) return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // created by an elevated restore run
        }
        catch
        {
            return false;
        }
    }

    private static void RemoveInstallDirStaging()
    {
        try
        {
            if (Mutex.TryOpenExisting(UpdatePaths.HelperMutexName, out var helper))
            {
                helper.Dispose();
                return; // an update is running from there
            }
            string staging = Path.Combine(AppContext.BaseDirectory, UpdatePaths.InstallDirStagingFolder);
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, true);
                Log.Info(Src, "Update-Zwischenordner entfernt");
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Update-Zwischenordner konnte nicht entfernt werden", ex);
        }
    }

    /// <summary>Value following <paramref name="name"/> (null when the flag is last). False when the flag is absent.</summary>
    private static bool TryGetArgValue(string[] args, string name, out string? value)
    {
        value = null;
        int idx = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;
        if (idx + 1 < args.Length && !args[idx + 1].StartsWith("--", StringComparison.Ordinal)) value = args[idx + 1];
        return true;
    }

    /// <summary>
    /// Parses <c>&lt;name&gt; &lt;pid&gt; [&lt;parentCreationFileTime&gt;]</c> for <c>--watchdog</c> / <c>--spawn-watchdog</c>
    /// (start time 0 = unknown).
    /// </summary>
    private static bool TryGetWatchdogPid(string[] args, string name, out int pid, out long parentStartTime)
    {
        pid = 0;
        parentStartTime = 0;
        int idx = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;
        if (idx + 1 < args.Length)
            int.TryParse(args[idx + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
        if (idx + 2 < args.Length &&
            (!long.TryParse(args[idx + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentStartTime) ||
             parentStartTime < 0))
            parentStartTime = 0;
        return true;
    }

    // ------------------------------------------------------------------ single instance

    private bool AcquireSingleInstance(TimeSpan wait)
    {
        // An older "47 ZENKAI BOOSTER" (e.g. a leftover portable copy) still running would boost in parallel – refuse.
        try
        {
            if (Mutex.TryOpenExisting(LegacyIdentity.InstanceMutexName, out var legacy))
            {
                legacy.Dispose();
                Log.Warn(Src, $"„{LegacyIdentity.ProductName}“ läuft noch – zweite Instanz wird nicht gestartet.");
                return false;
            }
        }
        catch (UnauthorizedAccessException) { return false; } // held by an elevated old instance
        catch (Exception ex) { Log.Debug(Src, "Alter Einzelinstanz-Mutex nicht prüfbar: " + ex.Message); }

        try
        {
            _instanceMutex = new Mutex(false, InstanceMutexName);
        }
        catch (UnauthorizedAccessException)
        {
            // Exists, created by an elevated instance that this (non-elevated) process may not open.
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Einzelinstanz-Mutex nicht verfügbar – fahre ohne Prüfung fort", ex);
            return true;
        }

        try
        {
            _ownsInstanceMutex = _instanceMutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            _ownsInstanceMutex = true; // previous instance crashed
            Log.Warn(Src, "Vorherige Instanz wurde unerwartet beendet");
        }
        return _ownsInstanceMutex;
    }

    private void ReleaseInstanceMutex()
    {
        if (_instanceMutex == null) return;
        try
        {
            if (_ownsInstanceMutex) _instanceMutex.ReleaseMutex();
        }
        catch { /* not owned by this thread – the OS releases it on exit */ }
        _ownsInstanceMutex = false;
        _instanceMutex.Dispose();
        _instanceMutex = null;
    }

    // ------------------------------------------------------------------ crash recovery

    /// <summary>Returns false when the app is shutting down (relaunch elevated for recovery).</summary>
    private bool RecoverPreviousSession(bool explicitRecover)
    {
        try
        {
            if (Journal.HasPendingEntries) WaitForActiveWatchdogs();

            // ETW sessions (frame capture, kernel scheduler analysis) of a crashed/killed session are not journaled and
            // survive the process – stop them unconditionally (no-op when none exists). We hold the single-instance
            // mutex, so no other instance can own a live session of those names. Needs admin rights.
            if (Elevation.IsElevated) StopOrphanedEtwSessions();

            if (!Journal.HasPendingEntries)
            {
                if (explicitRecover) Log.Info(Src, "Keine offenen Änderungen mehr – Wiederherstellung nicht nötig");
                return true;
            }

            int count = Journal.Entries.Count;
            Log.Warn(Src, $"{count} offene Änderung(en) aus einer früheren Sitzung gefunden");

            if (Elevation.IsElevated)
            {
                var report = RestoreCoordinator.RestoreAll(Journal, CreateHandlersSafe());
                Log.Info(Src, $"Wiederherstellung der früheren Sitzung: {report.Restored} wiederhergestellt, {report.Failed} offen");
                if (report.Failed > 0)
                {
                    ShowMessage(
                        $"Beim Zurücksetzen der vorherigen Sitzung konnten {report.Failed} Änderung(en) nicht wiederhergestellt werden.\n" +
                        "Sie bleiben gespeichert und werden beim nächsten Start erneut zurückgesetzt.\n\n" +
                        $"Details im Protokoll:\n{AppPaths.LogDir}",
                        MessageBoxImage.Warning);
                }
                else if (explicitRecover)
                {
                    ShowMessage($"Die vorherige Sitzung wurde vollständig zurückgesetzt ({report.Restored} Änderung(en)).",
                        MessageBoxImage.Information);
                }
                return true;
            }

            var answer = MessageBox.Show(
                $"Die letzte Boost-Sitzung wurde nicht vollständig zurückgesetzt – es sind noch {count} Systemänderung(en) offen " +
                "(z. B. Energiesparplan, pausierte Dienste oder Prozessprioritäten).\n\n" +
                "Zum Zurücksetzen werden Administratorrechte benötigt.\n\n" +
                "Jetzt mit Administratorrechten neu starten und alles wiederherstellen?",
                AppTitle + " – Wiederherstellung",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.Yes);

            if (answer == MessageBoxResult.Yes)
            {
                if (Elevation.RelaunchElevated(ArgRecover))
                {
                    Log.Info(Src, "Neustart mit Administratorrechten zur Wiederherstellung");
                    Shutdown(0);
                    return false;
                }
                ShowMessage(
                    "Die Wiederherstellung wurde nicht gestartet.\n" +
                    "Die offenen Änderungen bleiben gespeichert und werden beim nächsten Start mit Administratorrechten automatisch zurückgesetzt.",
                    MessageBoxImage.Information);
            }
            else
            {
                Log.Info(Src, "Benutzer hat die Wiederherstellung vorerst abgelehnt");
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Fehler bei der Wiederherstellung der vorherigen Sitzung", ex);
            return true;
        }
    }

    /// <summary>
    /// If the previous session's watchdog is still busy restoring (app restarted right after a crash), give it a
    /// moment instead of prompting the user for something that is about to be fixed anyway.
    /// </summary>
    private static void WaitForActiveWatchdogs()
    {
        var owners = Journal.Entries
            .Select(e => ChangeJournal.TryGetOwner(e, out int pid, out _) ? pid : 0)
            .Where(pid => pid > 0 && pid != Environment.ProcessId)
            .Distinct()
            .ToList();
        if (owners.Count == 0 || !owners.Any(Watchdog.IsWatching)) return;

        Log.Info(Src, "Watchdog der vorherigen Sitzung ist noch aktiv – warte auf dessen Wiederherstellung");
        var deadline = DateTime.UtcNow + WatchdogSettleWait;
        while (DateTime.UtcNow < deadline && owners.Any(Watchdog.IsWatching))
            Thread.Sleep(250);
        Journal.Reload();
    }

    /// <summary>
    /// Stops ETW sessions a crashed/killed session left running (frame capture, kernel scheduler analysis). Sessions are
    /// owned by the system and are not journaled. Admin only; callers make sure no live session of ours exists.
    /// </summary>
    private static void StopOrphanedEtwSessions()
    {
        try
        {
            FrameCore.Monitoring.EtwSessionCleanup.StopStaleSessions();
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Verwaiste ETW-Sitzungen konnten nicht beendet werden", ex);
        }
        try
        {
            FrameCore.Adaptive.KernelSchedulerMonitor.StopStaleSessions();
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Verwaiste Kernel-ETW-Sitzung konnte nicht beendet werden", ex);
        }
    }

    private void RestorePendingIfElevated(string reason, TimeSpan? budget = null)
    {
        try
        {
            var journal = Journal;
            if (journal == null || !journal.HasPendingEntries) return;
            if (!Elevation.IsElevated)
            {
                Log.Warn(Src, $"{reason}: {journal.Entries.Count} offene Änderung(en) – ohne Administratorrechte nicht wiederherstellbar (Watchdog/nächster Start)");
                return;
            }
            var report = budget is { } limit
                ? RestoreCoordinator.RestoreAll(journal, CreateHandlersSafe(), limit)
                : RestoreCoordinator.RestoreAll(journal, CreateHandlersSafe());
            Log.Info(Src, $"{reason}: {report.Restored} wiederhergestellt, {report.Failed} offen");
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"{reason}: Wiederherstellung fehlgeschlagen", ex);
        }
    }

    private void ShutdownViewModel()
    {
        try { _viewModel?.Shutdown(); }
        catch (Exception ex) { Log.Error(Src, "MainViewModel.Shutdown fehlgeschlagen", ex); }
    }

    private static IEnumerable<IRestoreHandler> CreateHandlersSafe()
    {
        try
        {
            return RestoreHandlerRegistry.CreateAll(Config);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Restore-Handler konnten nicht erzeugt werden", ex);
            return Array.Empty<IRestoreHandler>();
        }
    }

    // ------------------------------------------------------------------ global exception handling

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (_isWatchdog || _isHeadless)
        {
            // Keep the watchdog / update helper alive – they guard the parent process or an installation in progress.
            Log.Error(Src, "Unbehandelte Ausnahme im UI-Thread eines Hilfsprozesses (ignoriert)", e.Exception);
            return;
        }

        Log.Error(Src, "Unbehandelte Ausnahme im UI-Thread", e.Exception);
        if (Interlocked.Exchange(ref _fatalHandled, 1) == 1) return; // already shutting down

        var report = EmergencyRestore();
        ShowFatalError(e.Exception, report);
        try { Shutdown(1); }
        catch (Exception ex) { Log.Error(Src, "Shutdown nach Fehler fehlgeschlagen", ex); }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        Log.Error(Src, $"Unbehandelte Ausnahme (Prozess wird beendet: {(e.IsTerminating ? "ja" : "nein")})", ex);
        if (_isWatchdog || _isHeadless) return;
        if (Interlocked.Exchange(ref _fatalHandled, 1) == 1) return;

        var report = EmergencyRestore();
        ShowFatalError(ex, report);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Warn(Src, "Unbeobachtete Ausnahme in einer Hintergrundaufgabe", e.Exception);
        e.SetObserved();
    }

    private static void ShowFatalError(Exception? ex, RestoreReport? report)
    {
        string restoreText = report == null
            ? "Offene Systemänderungen werden durch den Watchdog bzw. beim nächsten Start zurückgesetzt."
            : report.Failed == 0
                ? "Alle Systemänderungen wurden zurückgesetzt."
                : $"{report.Failed} Systemänderung(en) konnten nicht zurückgesetzt werden – sie werden beim nächsten Start erneut versucht.";

        ShowMessage(
            "Ein unerwarteter Fehler ist aufgetreten" + (ex != null ? $":\n{ex.Message}" : ".") + "\n\n" +
            restoreText + "\n\n" +
            $"Details im Protokoll:\n{AppPaths.LogDir}",
            MessageBoxImage.Error);
    }

    private static void ShowMessage(string text, MessageBoxImage image)
    {
        try
        {
            string title = image switch
            {
                MessageBoxImage.Error => AppTitle + " – Fehler",
                MessageBoxImage.Warning => AppTitle + " – Hinweis",
                _ => AppTitle
            };
            MessageBox.Show(text, title, MessageBoxButton.OK, image);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Meldung konnte nicht angezeigt werden", ex);
        }
    }

    private static bool HasArg(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
}
