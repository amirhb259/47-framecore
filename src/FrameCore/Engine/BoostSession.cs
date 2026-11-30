using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using FrameCore.Adaptive;
using FrameCore.Core;
using FrameCore.Gpu;
using FrameCore.Monitoring;
using FrameCore.Optimization;

namespace FrameCore.Engine;

/// <summary>
/// Transactional boost session. All system changes are journaled by the modules (write-ahead) and reverted
/// through <see cref="RestoreCoordinator"/>. Start/stop are serialized by a semaphore; the monitoring loop and the
/// Adaptive Core Engine are cancelled and awaited before anything is restored.
/// <para>v2: the start no longer applies CPU/power tweaks blindly. It only makes the changes with a real, unconditional
/// effect (Radeon Chill off = real FPS cap, background download/indexing services paused = real disk/network
/// contention, OneDrive closed only when the user opted in); power plan, priorities, QoS and CPU sets are applied by the
/// <see cref="AdaptiveCoreEngine"/> only when an A/B/A measurement proves a benefit.</para>
/// Events are raised on a dedicated thread-pool pump (ordered, never blocking the loop).
/// </summary>
public sealed class BoostSession : IDisposable
{
    private const string Src = "Boost";
    private static readonly TimeSpan StatsWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LoopStopTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RestoreRetryDelay = TimeSpan.FromMilliseconds(1500);
    private const long AdapterProbeIntervalMs = 10_000;

    private readonly BoosterConfig _cfg;
    private readonly IChangeJournal _journal;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Channel<Action> _events =
        Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    // Per-session components (recreated when the same BoostSession is started again after a restore,
    // because CpuOptimizer/BackgroundManager keep per-process bookkeeping).
    private PowerManager _power;
    private CpuOptimizer _cpu;
    private BackgroundManager _bg;
    private KernelSchedulerMonitor _kernel;
    private AdaptiveCoreEngine _core;
    private FrameMonitor _frames;
    private SystemMonitor _system;
    private SystemPressureSampler _pressure;
    private BottleneckClassifier _classifier;
    private ReportHolder _report;
    private StabilizerContext _stabilizer;
    private RealtimeStabilizer _realtime;
    private FrameCore.Elite.EliteSystemMode _elite;
    private CsvSessionLogger? _csv;
    private bool _componentsUsed;
    private bool _framesRunning;

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private CancellationTokenSource? _startAbortCts;
    private RestoreReport? _lastReport;

    /// <summary>A monitoring loop that did not stop within <see cref="LoopStopTimeout"/> and may still be running.</summary>
    private Task? _lateLoopTask;

    /// <summary>
    /// Process-wide: serializes "a session becomes active" against the late restore of an earlier session, which works on
    /// the same shared journal (see <see cref="RestoreAfterLateLoopAsync"/>). Lock order: <see cref="_gate"/> first.
    /// </summary>
    private static readonly SemaphoreSlim ActivationGate = new(1, 1);

    /// <summary>Number of active sessions in this process (changed only through <see cref="SetActive"/>).</summary>
    private static int s_activeSessions;

    private volatile bool _active;
    private volatile bool _disposed;
    private volatile GameProcessInfo? _game;
    private volatile GpuAdapter? _gameAdapter;

    public BoostSession(BoosterConfig cfg, IChangeJournal journal)
    {
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));

        Gpu = new GpuManager(_cfg);
        try { Gpu.Initialize(); }
        catch (Exception ex) { Log.Warn(Src, "GPU-Initialisierung fehlgeschlagen", ex); }

        CreateComponents();
        _ = Task.Run(PumpEventsAsync);
    }

    public GpuManager Gpu { get; }
    public bool IsActive => _active;

    /// <summary>Sets <see cref="_active"/> and keeps the process-wide count in step. Caller must hold <see cref="_gate"/>.</summary>
    private void SetActive(bool value)
    {
        if (_active == value) return;
        _active = value;
        Interlocked.Add(ref s_activeSessions, value ? 1 : -1);
    }
    public GameProcessInfo? Game => _game;
    public GpuAdapter? GameAdapter => _gameAdapter;

    // ------------------------------------------------------------------ ELITE SYSTEM MODE

    /// <summary>True while the ELITE measures are part of this boost (consent in the start dialog, PC qualifies).</summary>
    public bool EliteActive => _elite.Active;

    /// <summary>Raised (UI thread via the event channel) when the ELITE measures are included or the session ends.</summary>
    public event Action<bool>? EliteChanged;

    /// <summary>
    /// Unified boost: probes the ELITE SYSTEM MODE for this PC (~2 s) and switches it on when at least one measure applies.
    /// Consent was given in the single start dialog. Caller holds <see cref="_gate"/> (inside StartAsync). Never throws.
    /// </summary>
    private void ArmElite(GameProcessInfo game, IProgress<string>? progress)
    {
        try
        {
            Emit(progress, "ELITE SYSTEM MODE: System wird geprüft …");
            var readiness = _elite.Probe(game, gameValidated: true);
            if (!readiness.CanActivate)
            {
                Emit(progress, "ELITE SYSTEM MODE nicht einbezogen: " +
                               (readiness.BlockReason ?? "auf diesem PC ist keine Elite-Maßnahme sinnvoll."));
                return;
            }
            _elite.Activate();
            Raise(() => EliteChanged?.Invoke(true));
            var names = readiness.Measures.Where(m => m.Available).Select(m => m.Name).ToArray();
            Emit(progress, $"ELITE SYSTEM MODE einbezogen ({string.Join(", ", names)}) – jede Maßnahme wird per A/B/A geprüft.");
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "ELITE SYSTEM MODE konnte nicht vorbereitet werden – Boost läuft ohne Elite-Maßnahmen", ex);
        }
    }

    public event Action<MetricsSnapshot>? MetricsUpdated;
    public event Action<string>? ActionLogged;
    /// <summary>Adaptive Core Engine status (phase, scheduler stats, experiments, kept changes); thread pool, ≤ 1 Hz.</summary>
    public event Action<AdaptiveCoreStatus>? AdaptiveStatusUpdated;

    // =====================================================================================================
    // Start
    // =====================================================================================================
    public async Task<bool> StartAsync(GameProcessInfo game, IProgress<string>? progress, CancellationToken ct = default,
        BoostStartOptions? options = null)
    {
        if (game == null) return false;
        if (_disposed)
        {
            Emit(progress, "Boost-Sitzung wurde bereits beendet.");
            return false;
        }

        try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        catch (ObjectDisposedException) { return false; }

        try
        {
            if (_disposed)
            {
                Emit(progress, "Boost-Sitzung wurde bereits beendet.");
                return false;
            }
            if (_active)
            {
                Emit(progress, "Der Boost läuft bereits.");
                return false;
            }
            if (!Elevation.IsElevated)
            {
                Emit(progress, "Administratorrechte erforderlich – Boost wurde nicht gestartet.");
                return false;
            }
            if (!GameDetector.IsProcessAlive(game))
            {
                Emit(progress, "nanos world läuft nicht mehr – Boost wurde nicht gestartet.");
                return false;
            }

            if (_componentsUsed) RecreateComponents();
            _componentsUsed = true;

            var abort = new CancellationTokenSource();
            var oldAbort = Interlocked.Exchange(ref _startAbortCts, abort);
            oldAbort?.Dispose();

            // Process-wide: wait for a late restore of an earlier session (RestoreAfterLateLoopAsync) to finish, so it can
            // never revert changes of this boost; it skips once any session is active.
            if (!ActivationGate.Wait(0))
            {
                Emit(progress, "Warte auf den Abschluss einer laufenden Wiederherstellung …");
                try { await ActivationGate.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            try
            {
                _game = game;
                _gameAdapter = null;
                _lastReport = null;
                SetActive(true); // from here on changes may exist → Stop/Dispose must restore
            }
            finally
            {
                ActivationGate.Release();
            }
            Log.Info(Src, $"Boost startet für {game.Name} (PID {game.Pid}).");

            bool completed;
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, abort.Token))
            {
                var token = linked.Token;
                completed = await Task.Run(() => ApplySteps(game, progress, token), CancellationToken.None).ConfigureAwait(false);
            }

            if (!completed)
            {
                Emit(progress, "Start abgebrochen – bereits vorgenommene Änderungen werden zurückgesetzt …");
                await StopAndRestoreLockedAsync(progress).ConfigureAwait(false);
                return false;
            }

            // ONE BUTTON, ONE ENGINE: everything the user consented to in the single start dialog is armed here, before the
            // engine's first experiment – the stabilizer always, the driver limiter only with its explicit opt-in, the ELITE
            // SYSTEM MODE whenever this PC qualifies. Each measure still has to prove itself in the engine's A/B/A protocol.
            _core.SetStabilizerEnabled(_cfg.EnableSmartStabilizer);
            _core.SetLimiterEnabled(options?.AllowDriverLimiter == true);
            if (_cfg.EnableAdaptive) ArmElite(game, progress);

            _loopCts = new CancellationTokenSource();
            var loopToken = _loopCts.Token;
            // The loop works on the components of THIS session (captured), never on ones recreated by a later start.
            var loopComponents = new LoopComponents(_frames, _system, _pressure, _stabilizer, _realtime, _classifier, _report, _core);
            var monitorTask = Task.Run(() => MonitorLoopAsync(game, loopComponents, loopToken), CancellationToken.None);
            var core = _core;
            var coreTask = Task.Run(() => core.RunAsync(game, loopToken), CancellationToken.None);
            // Both are awaited together before any restore (RunAsync never throws).
            _loopTask = Task.WhenAll(monitorTask, coreTask);

            Emit(progress, _cfg.EnableAdaptive
                ? "BOOST AKTIV – die Adaptive Core Engine misst jetzt und übernimmt CPU-Optimierungen nur bei messbarem Vorteil."
                : "BOOST AKTIV – Adaptive Experimente sind deaktiviert, die Kernel-Analyse läuft nur zur Anzeige.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Unerwarteter Fehler beim Start – Änderungen werden zurückgesetzt", ex);
            Emit(progress, $"Unerwarteter Fehler beim Start: {ex.Message} – Änderungen werden zurückgesetzt.");
            if (_active)
            {
                try { await StopAndRestoreLockedAsync(progress).ConfigureAwait(false); }
                catch (Exception rex) { Log.Error(Src, "Zurücksetzen nach Startfehler fehlgeschlagen", rex); }
            }
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies all optimizations in the documented order. Returns false when cancelled.</summary>
    private bool ApplySteps(GameProcessInfo game, IProgress<string>? progress, CancellationToken token)
    {
        // 0) Fail closed: without a writable journal no change can be recorded (and none would be applied) – a session in that
        //    state only produces an unmonitorable, unrestorable half-boost. Abort visibly instead.
        if (_journal is ChangeJournal cj && !cj.ProbeWritable(out string? journalError))
        {
            string msg = "Start abgebrochen: Das Änderungsjournal ist nicht beschreibbar (" + journalError + "). " +
                         "Ohne Journal werden keine Systemänderungen vorgenommen. Bitte 47 FRAMECORE direkt (Startmenü/Explorer) starten.";
            Log.Error(Src, msg);
            Emit(progress, msg);
            return false;
        }

        // 1) Watchdog first, so a crash in any later step is still restored.
        if (token.IsCancellationRequested) return false;
        RunStep(progress, "Watchdog wird gestartet …", () =>
            Watchdog.SpawnFor(Environment.ProcessId)
                ? "Watchdog aktiv – stellt bei einem Absturz automatisch alles wieder her."
                : "Watchdog konnte nicht gestartet werden – offene Änderungen werden beim nächsten Programmstart zurückgesetzt.");

        // 2) GPU driver settings (Radeon Chill = a real dynamic FPS cap)
        if (token.IsCancellationRequested) return false;
        RunStep(progress, "Radeon-Treibereinstellungen werden geprüft …", () =>
        {
            if (!_cfg.DisableRadeonChill) return "Radeon Chill: Änderung in der Konfiguration deaktiviert.";
            if (!Gpu.AdlxAvailable) return "AMD ADLX nicht verfügbar – Treibereinstellungen bleiben unverändert.";
            int before = CountJournal(ChangeKinds.AdlxChill);
            // Same GPU as the preflight diagnosis (APU + dGPU systems); unknown yet → discrete AMD GPU.
            bool ok = Gpu.ApplyDriverSettings(_journal, ProbeGameAdapter(game));
            int after = CountJournal(ChangeKinds.AdlxChill);
            if (after > before) return "Radeon Chill für die Dauer des Boosts deaktiviert.";
            return ok ? "Radeon Chill: keine Änderung nötig (bereits aus oder nicht zuständig)." : "Radeon Chill konnte nicht deaktiviert werden – Details im Log.";
        });

        // 3) Services with real disk/network contention (Windows Update, delivery optimization, BITS, indexing …)
        if (token.IsCancellationRequested) return false;
        RunStep(progress, "Hintergrunddienste werden pausiert …", () =>
        {
            if (!_cfg.PauseServices) return "Dienste pausieren: in der Konfiguration deaktiviert.";
            int n = _bg.PauseServices(_journal);
            return n > 0 ? $"{n} Hintergrunddienst(e) pausiert (Windows Update, Übermittlung, Indizierung …)." : "Keine laufenden Hintergrunddienste zu pausieren.";
        });

        // 3b) OneDrive (opt-in, CloseOneDriveDuringSession): sync = real disk/network load; relaunched un-elevated on restore.
        if (token.IsCancellationRequested) return false;
        if (_cfg.CloseOneDriveDuringSession)
        {
            RunStep(progress, "OneDrive wird für die Sitzung beendet …", () =>
                _bg.CloseOneDriveForSession(game, _journal) > 0
                    ? "OneDrive für die Dauer des Boosts beendet – wird bei der Wiederherstellung neu gestartet."
                    : "OneDrive wurde nicht beendet (läuft nicht, beendet sich noch oder ist nicht beendbar – Details im Log).");
        }

        // 3c) Resource-friendly contender monitoring (CPU, RAM growth, disk I/O; GPU only on demand) for the engine.
        if (_cfg.DeprioritizeBackgroundProcesses)
        {
            try { _bg.StartContenderMonitoring(game); }
            catch (Exception ex) { Log.Warn(Src, "Hintergrund-Überwachung konnte nicht gestartet werden", ex); }
        }

        // 4) Which GPU renders the game? (diagnostic only)
        if (token.IsCancellationRequested) return false;
        RunStep(progress, "Grafikkarte des Spiels wird ermittelt …", () => DescribeAdapter(ProbeGameAdapter(game), Gpu.HasDedicatedAdapter()));

        // 5) Frame time capture (ETW) – the primary metric of the Adaptive Core Engine
        if (token.IsCancellationRequested) return false;
        RunStep(progress, "Frame-Messung (ETW) wird gestartet …", () =>
        {
            _framesRunning = _frames.Start(game.Pid);
            if (_framesRunning) return "Frame-Messung aktiv.";
            string? err = _frames.LastError;
            return string.IsNullOrWhiteSpace(err) ? "Frame-Messung nicht verfügbar." : $"Frame-Messung nicht verfügbar: {err}";
        });

        // 6) CSV session log (the Adaptive Core Engine starts with the monitoring loop, see StartAsync)
        if (token.IsCancellationRequested) return false;
        if (_cfg.EnableCsvLog)
        {
            RunStep(progress, "Sitzungsprotokoll wird angelegt …", () =>
            {
                _csv = new CsvSessionLogger(AppPaths.SessionDir); // creates the folder itself (junction-checked)
                return $"Messwerte werden als CSV in {AppPaths.SessionDir} gespeichert.";
            });
        }

        return !token.IsCancellationRequested;
    }

    private void RunStep(IProgress<string>? progress, string title, Func<string?> step)
    {
        Emit(progress, title);
        try
        {
            string? result = step();
            if (!string.IsNullOrWhiteSpace(result)) Emit(progress, result);
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"Schritt fehlgeschlagen: {title}", ex);
            Emit(progress, $"Fehler bei „{title.TrimEnd('.', ' ', '…')}“: {ex.Message} – Schritt übersprungen.");
        }
    }

    // =====================================================================================================
    // Monitoring loop
    // =====================================================================================================
    private sealed record LoopComponents(FrameMonitor Frames, SystemMonitor System, SystemPressureSampler Pressure, StabilizerContext Stabilizer,
        RealtimeStabilizer Realtime, BottleneckClassifier Classifier, ReportHolder Report, AdaptiveCoreEngine Core);

    /// <summary>Latest bottleneck report of one session (written by the monitoring loop, read by the Adaptive Core Engine).</summary>
    private sealed class ReportHolder
    {
        private volatile BottleneckReport? _value;
        public BottleneckReport? Value { get => _value; set => _value = value; }
    }

    /// <summary>
    /// <see cref="IContenderActions"/> over the existing <see cref="BackgroundManager"/> public API (journaled, restored by
    /// the BackgroundManager restore handlers that RestoreHandlerRegistry already collects). Memory priority is reported as
    /// unsupported until BackgroundManager offers <c>LowerMemoryPriority</c> (signature in IContenderActions) – the engine
    /// then shows the RAM bottleneck without experimenting.
    /// </summary>
    private sealed class BackgroundContenderActions : IContenderActions
    {
        private readonly BackgroundManager _bg;
        public BackgroundContenderActions(BackgroundManager bg) => _bg = bg;

        public bool IsEligibleContender(int pid, GameProcessInfo game, out string name) => _bg.IsEligibleContender(pid, game, out name);

        public int ApplyEcoQos(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds) =>
            _bg.ApplyEcoQos(pids, game, journal, out entryIds);

        // MEMORY_PRIORITY_INFORMATION exists since Windows 8; the setting LowerBackgroundMemoryPriority gates it in the manager.
        public bool SupportsMemoryPriority => true;

        public int LowerMemoryPriority(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds)
        {
            string actionId = "engine-mem-" + Guid.NewGuid().ToString("N");
            int n = _bg.LowerMemoryPriority(pids, game, journal, actionId);
            entryIds = _bg.GetActionEntryIds(actionId);
            return n;
        }
    }

    /// <summary>Process snapshots for the realtime stabilizer (limited-information access only).</summary>
    private sealed class RealtimeProbe : IRealtimeProbe
    {
        public IReadOnlyList<ProcessCounters> Snapshot(int excludePid) => ProcessResourceSampler.SnapshotCounters(excludePid);

        public (long Idle, long Total)? SystemTimes() =>
            GetSystemTimes(out long idle, out long kernel, out long user) ? (idle, kernel + user) : null;   // kernel time includes idle

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    }

    /// <summary>
    /// Realtime counter-measures on top of the background manager: the same journaled contender actions the A/B/A engine
    /// uses, filed under their own action id so exactly one of them can be reverted.
    /// </summary>
    private sealed class RealtimeActuator : IRealtimeActuator
    {
        private readonly BoosterConfig _cfg;
        private readonly BackgroundManager _bg;
        private readonly IChangeJournal _journal;
        private readonly AdaptiveCoreEngine _core;

        public RealtimeActuator(BoosterConfig cfg, BackgroundManager bg, IChangeJournal journal, AdaptiveCoreEngine core)
        {
            _cfg = cfg;
            _bg = bg;
            _journal = journal;
            _core = core;
        }

        public bool IsEligible(int pid, GameProcessInfo game, out string name) => _bg.IsEligibleContender(pid, game, out name);

        public bool HasPendingChanges(int pid, long start)
        {
            try
            {
                string p = pid.ToString(System.Globalization.CultureInfo.InvariantCulture), s = start.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return _journal.Entries.Any(e => e.Get("pid") == p && e.Get("startTime") == s);
            }
            catch { return true; }   // unknown → never stack a change
        }

        public string? Apply(RealtimeCause cause, int pid, GameProcessInfo game)
        {
            if (cause == RealtimeCause.Memory && !_cfg.LowerBackgroundMemoryPriority) return null;
            string id = "realtime-" + cause.ToString().ToLowerInvariant() + "-" + Guid.NewGuid().ToString("N");
            if (cause == RealtimeCause.Gpu)
            {
                if (!_bg.IsEligibleContender(pid, game, out string name)) return null;
                string? entry = FrameCore.Elite.EliteSystemMode.LowerContenderGpuPriority(pid, name, _journal);
                if (entry is null) return null;
                lock (_gpuEntries) _gpuEntries[id] = entry;
                return id;
            }
            int[] pids = { pid };
            int n = cause switch
            {
                RealtimeCause.Cpu => _bg.ApplyEfficiency(pids, game, _journal, id),
                RealtimeCause.Disk => _bg.DeprioritizeDiskHeavy(pids, game, _journal, id),
                _ => _bg.LowerMemoryPriority(pids, game, _journal, id)
            };
            return n > 0 ? id : null;
        }

        public void Revert(string actionId)
        {
            string? gpuEntry;
            lock (_gpuEntries) { if (_gpuEntries.Remove(actionId, out gpuEntry)) { } }
            if (gpuEntry is not null) FrameCore.Elite.EliteSystemMode.RevertGpuPriorityEntries(_journal, new[] { gpuEntry });
            else _bg.RevertContenderActions(actionId);
        }

        private readonly Dictionary<string, string> _gpuEntries = new(StringComparer.Ordinal);

        public void OnSystemStateChanged() => _core.NotifyExternalChange();
    }

    private static readonly TimeSpan[] RealtimeWindows = { RealtimeStabilizer.ShortWindow, RealtimeStabilizer.ReferenceWindow };

    private void RealtimeTick(LoopComponents c, GameProcessInfo game, bool alive, DateTime now, CpuTelemetry? cpu, GpuTelemetry gpu,
        SystemPressure pressure)
    {
        try
        {
            bool frames = _framesRunning;
            var tick = c.Stabilizer.LastTickStats;
            // the two extra windows are only computed while the tick shows frames (not during menus / loading)
            FrameStats? shortStats = null, recent = null;
            if (frames && tick is { SampleCount: >= RealtimeStabilizer.MinFramesPerTick })
            {
                shortStats = c.Frames.GetStats(RealtimeWindows[0]);
                recent = c.Frames.GetStats(RealtimeWindows[1]);
            }
            double? vram = gpu is { VramUsedMb: > 0, VramTotalMb: > 0 } ? gpu.VramUsedMb / gpu.VramTotalMb * 100 : null;
            bool foreground = alive && AdaptiveNative.ForegroundProcessId() == game.Pid;
            var fm = c.Frames;
            c.Realtime.Tick(new RealtimeSignals(now, alive, foreground, game, tick, shortStats, recent,
                w => frames ? fm.GetStats(w) : null,
                cpu?.TotalPercent, cpu?.BackgroundPercent, pressure.DiskSecPerTransferMs, pressure.DiskBusyPercent,
                pressure.HardFaultPagesPerSec, pressure.DpcIsrPercentMaxCpu, vram)
            {
                GameReadMbPerSec = pressure.GameReadMbPerSec,
                GpuUtilizationPercent = gpu is { Available: true } ? gpu.UtilizationPercent : null,
                // contender monitor snapshots (already measured every 5–30 s; GPU values only while its GPU sampling is on)
                CpuContenders = _bg.GetContenders(ResourceKind.Cpu, 8),
                GpuContenders = _bg.GetContenders(ResourceKind.Gpu, 8),
                TopDpcDriver = c.Core.LastScheduler?.TopDrivers is { Count: > 0 } drivers ? drivers[0].Module : null
            });
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Echtzeit-Stabilisierung fehlgeschlagen", ex);
        }
    }

    private async Task MonitorLoopAsync(GameProcessInfo game, LoopComponents c, CancellationToken token)
    {
        int intervalMs = Math.Clamp(_cfg.MonitorIntervalMs, 250, 5000);
        // ELITE REALTIME STABILIZER, event path: frame-time spikes straight from the DXGI ETW stream (no polling). The ETW
        // thread only queues a timestamp; a dedicated reader hands it to the stabilizer.
        var spikes = Channel.CreateBounded<DateTime>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        Action<DateTime> onSpike = t => spikes.Writer.TryWrite(t);
        using var spikeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (_cfg.EnableSmartStabilizer && _cfg.DeprioritizeBackgroundProcesses)
        {
            c.Frames.SpikeObserved += onSpike;
            _ = Task.Run(async () =>
            {
                try { await foreach (var t in spikes.Reader.ReadAllAsync(spikeCts.Token).ConfigureAwait(false)) c.Realtime.OnSpike(t); }
                catch (OperationCanceledException) { /* session end */ }
                catch (Exception ex) { Log.Warn(Src, "Ruckler-Ereignisse: Verarbeitung beendet", ex); }
            }, CancellationToken.None);
        }
        bool exitReported = false;
        long lastAdapterProbe = Environment.TickCount64;
        int errorCount = 0;

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    bool alive = GameDetector.IsProcessAlive(game);
                    if (!alive && !exitReported)
                    {
                        exitReported = true;
                        Emit(null, "nanos world wurde beendet – Messung pausiert, Wiederherstellung folgt.");
                    }

                    // The game may not have produced 3D load at start (loading screen) → retry detection.
                    if (alive && _gameAdapter == null && Environment.TickCount64 - lastAdapterProbe >= AdapterProbeIntervalMs)
                    {
                        lastAdapterProbe = Environment.TickCount64;
                        var adapter = ProbeGameAdapter(game);
                        if (adapter != null) Emit(null, DescribeAdapter(adapter, Gpu.HasDedicatedAdapter()));
                    }
                    if (token.IsCancellationRequested) break;

                    FrameStats? frames = _framesRunning ? c.Frames.GetStats(StatsWindow) : null;
                    CpuTelemetry? cpu = c.System.Sample(alive ? game.Pid : null);
                    GpuTelemetry gpu = Gpu.ReadTelemetry(_gameAdapter) ?? GpuTelemetry.None;
                    var adapterNow = _gameAdapter;
                    // iGPU-only PCs (APUs, office laptops): rendering on the iGPU is expected, not a wrong-GPU verdict.
                    bool dedicatedPresent = adapterNow?.IsIntegrated != true || Gpu.HasDedicatedAdapter() != false;
                    var (verdict, text) = BottleneckAnalyzer.Analyze(frames, cpu, gpu, adapterNow, dedicatedPresent);

                    // Evidence-based classification with hysteresis (RAM/VRAM/storage/thermal/power …); the report also
                    // drives which experiments the Adaptive Core Engine runs.
                    var now = DateTime.Now;
                    SystemPressure pressure = c.Pressure.Sample(alive ? game.Pid : null);
                    BottleneckReport report = c.Classifier.Update(new BottleneckSignals(now, frames, cpu, gpu, pressure,
                        c.Core.LastScheduler, adapterNow, dedicatedPresent));
                    c.Report.Value = alive ? report : null;

                    // SMART FPS STABILIZER: time-aligned stutter correlation, 60-s stability statistics, latency diagnosis.
                    if (adapterNow != null && !c.Stabilizer.LimiterProbed) UpdateLimiter(c.Stabilizer, adapterNow);
                    c.Stabilizer.Tick(now, c.Frames, _framesRunning, intervalMs, cpu, gpu, pressure, game, alive,
                        c.Core.LastScheduler, c.Core.OwnLimiterActive);

                    // ELITE REALTIME STABILIZER: reacts within seconds to a clearly attributable disturbance (same switches as
                    // the stabilizer and the contender actions – no extra option).
                    if (_cfg.EnableSmartStabilizer && _cfg.DeprioritizeBackgroundProcesses)
                        RealtimeTick(c, game, alive, now, cpu, gpu, pressure);

                    var snapshot = new MetricsSnapshot(now, frames, cpu, gpu, verdict, text ?? "") { Report = report, Pressure = pressure };
                    if (token.IsCancellationRequested) break;

                    var csv = _csv;
                    if (csv != null)
                    {
                        try { csv.Append(snapshot); }
                        catch (Exception ex) { Log.Warn(Src, "CSV-Protokoll fehlgeschlagen", ex); }
                    }

                    Raise(() => MetricsUpdated?.Invoke(snapshot));
                    errorCount = 0;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
                {
                    // Log the first errors, then only every 60th to avoid flooding the log.
                    errorCount++;
                    if (errorCount <= 3 || errorCount % 60 == 0)
                        Log.Warn(Src, $"Fehler in der Messschleife (#{errorCount})", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal stop
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Messschleife unerwartet beendet", ex);
        }
        finally
        {
            c.Frames.SpikeObserved -= onSpike;
            spikes.Writer.TryComplete();
            spikeCts.Cancel();
        }
    }

    // =====================================================================================================
    // SMART FPS STABILIZER – armed once per session in StartAsync (no live switches: one start dialog, one engine)
    // =====================================================================================================
    private void UpdateLimiter(StabilizerContext ctx, GpuAdapter adapter)
    {
        try { ctx.SetLimiter(LimiterAdapter.Create(_cfg, adapter, GameExeName())); }
        catch (Exception ex) { Log.Warn(Src, "Frame-Limiter konnte nicht vorbereitet werden", ex); }
    }

    private string GameExeName() =>
        (_cfg.GameProcessNames.FirstOrDefault() ?? "NanosWorld-Win64-Shipping") + ".exe";

    private static IEnumerable<IRestoreHandler> LimiterRestoreHandlers() => LimiterAdapter.RestoreHandlers();

    private GpuAdapter? ProbeGameAdapter(GameProcessInfo game)
    {
        try
        {
            if (!GameDetector.IsProcessAlive(game)) return null;
            var adapter = Gpu.DetectGameAdapter(game.Pid);
            if (adapter != null) _gameAdapter = adapter;
            return adapter;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "GPU-Erkennung fehlgeschlagen", ex);
            return null;
        }
    }

    private static string DescribeAdapter(GpuAdapter? adapter, bool? dedicatedPresent)
    {
        if (adapter == null) return "Grafikkarte des Spiels noch nicht ermittelbar – wird während des Boosts erneut geprüft.";
        if (adapter.IsIntegrated && dedicatedPresent == false)
            return $"nanos world rendert auf der integrierten Grafik „{adapter.Name}“ (keine dedizierte Grafikkarte vorhanden).";
        if (adapter.IsIntegrated)
            return $"ACHTUNG: nanos world läuft auf der iGPU „{adapter.Name}“! GPU-Präferenz auf „Hohe Leistung“ setzen und das Spiel neu starten.";
        return $"nanos world rendert auf „{adapter.Name}“.";
    }

    // =====================================================================================================
    // Stop / restore
    // =====================================================================================================
    public Task<RestoreReport> StopAndRestoreAsync() => Task.Run(StopAndRestoreCoreAsync);

    private async Task<RestoreReport> StopAndRestoreCoreAsync()
    {
        // Elite measures are journaled like everything else and restored below; the mode itself ends with the session.
        if (_elite.Active)
        {
            _elite.Deactivate();
            Raise(() => EliteChanged?.Invoke(false));
        }

        // Abort a start that is still applying changes; it rolls back itself and releases the gate.
        try { Volatile.Read(ref _startAbortCts)?.Cancel(); }
        catch (ObjectDisposedException) { /* start already finished */ }
        catch (AggregateException ex) { Log.Warn(Src, "Abbruch des Starts meldete Fehler", ex); }

        try { await _gate.WaitAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            Log.Error(Src, "Wiederherstellung konnte nicht synchronisiert werden", ex);
            return new RestoreReport(0, 0, new[] { "Wiederherstellung nicht möglich: " + ex.Message });
        }

        try
        {
            if (!_active)
            {
                // Idempotent: a previous restore that left failed entries is retried, otherwise nothing to do.
                if (_lastReport is { Failed: > 0 } && Elevation.IsElevated && _journal.HasPendingEntries)
                {
                    Emit(null, "Erneuter Versuch, offene Änderungen wiederherzustellen …");
                    _lastReport = await RestoreJournalAsync().ConfigureAwait(false);
                    EmitReport(null, _lastReport);
                }
                return _lastReport ?? new RestoreReport(0, 0, new[] { "Keine aktive Boost-Sitzung – nichts wiederherzustellen." });
            }
            return await StopAndRestoreLockedAsync(null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Wiederherstellung fehlgeschlagen", ex);
            return new RestoreReport(0, 1, new[] { "Wiederherstellung fehlgeschlagen: " + ex.Message });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Caller must hold <see cref="_gate"/>.</summary>
    private async Task<RestoreReport> StopAndRestoreLockedAsync(IProgress<string>? progress)
    {
        Emit(progress, "Boost wird beendet …");

        // 0) From now on the components of this session refuse every new change (checked before each journal.Record,
        //    without waiting for their locks) and revert a change whose apply was already in flight.
        try { _core.BeginStop(); } catch (Exception ex) { Log.Warn(Src, "BeginStop (Adaptive Core) fehlgeschlagen", ex); }
        try { _bg.BeginStop(); } catch (Exception ex) { Log.Warn(Src, "BeginStop (Hintergrund) fehlgeschlagen", ex); }
        try { _cpu.BeginStop(); } catch (Exception ex) { Log.Warn(Src, "BeginStop (CPU) fehlgeschlagen", ex); }

        // 1) stop the monitoring loop and wait for it, so no adaptive action races the restore
        var cts = _loopCts;
        var loop = _loopTask;
        _loopCts = null;
        _loopTask = null;
        Task? lateLoop = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch (Exception ex) { Log.Warn(Src, "Abbruch der Messschleife meldete Fehler", ex); }
            bool finished = true;
            if (loop != null)
            {
                var done = await Task.WhenAny(loop, Task.Delay(LoopStopTimeout)).ConfigureAwait(false);
                finished = done == loop;
                if (!finished)
                {
                    Log.Warn(Src, "Messschleife reagiert nicht – neue Änderungen sind gesperrt, Wiederherstellung wird fortgesetzt " +
                                  "und nach dem Ende der Schleife wiederholt.");
                    lateLoop = loop;
                    // Kept (unlike _loopTask) so Dispose/RecreateComponents never release components under the running loop.
                    _lateLoopTask = _lateLoopTask is { IsCompleted: false } previous ? Task.WhenAll(previous, loop) : loop;
                }
            }
            if (finished) cts.Dispose();
        }

        // 2) stop monitors
        try { _kernel.Stop(); } catch (Exception ex) { Log.Warn(Src, "Kernel-Analyse konnte nicht gestoppt werden", ex); }
        if (_framesRunning)
        {
            try { _frames.Stop(); } catch (Exception ex) { Log.Warn(Src, "Frame-Messung konnte nicht gestoppt werden", ex); }
            _framesRunning = false;
        }
        var csv = _csv;
        _csv = null;
        if (csv != null)
        {
            try { csv.Dispose(); } catch (Exception ex) { Log.Warn(Src, "CSV-Protokoll konnte nicht geschlossen werden", ex); }
        }

        // 3) revert every journaled change
        Emit(progress, "Systemeinstellungen werden wiederhergestellt …");
        var report = await RestoreJournalAsync().ConfigureAwait(false);

        // 4) catch late entries: anything recorded while the restore was running (an in-flight change of a stuck loop)
        //    is still pending although nothing failed → restore once more.
        if (report.Failed == 0 && HasPendingEntriesSafe())
        {
            Log.Info(Src, "Nachzügler im Journal gefunden – Wiederherstellung wird wiederholt.");
            var again = await RestoreJournalAsync().ConfigureAwait(false);
            var messages = new List<string>(report.Messages.Count + again.Messages.Count);
            messages.AddRange(report.Messages);
            messages.AddRange(again.Messages);
            report = new RestoreReport(report.Restored + again.Restored, again.Failed, messages);
        }

        SetActive(false);
        _lastReport = report;
        EmitReport(progress, report);

        // 5) the loop is still stuck: once it has finished, restore whatever it may have journaled after our snapshot.
        if (lateLoop != null && cts != null)
            _ = RestoreAfterLateLoopAsync(lateLoop, cts);
        return report;
    }

    private bool HasPendingEntriesSafe()
    {
        try { return _journal.HasPendingEntries; }
        catch (Exception ex) { Log.Warn(Src, "Journal-Status nicht lesbar", ex); return false; }
    }

    /// <summary>
    /// Waits for a monitoring loop that did not stop within <see cref="LoopStopTimeout"/> and then re-runs the restore
    /// (under the gate, only while no new boost is active) so that changes it applied after the restore are reverted too.
    /// </summary>
    private async Task RestoreAfterLateLoopAsync(Task loop, CancellationTokenSource cts)
    {
        try { await loop.ConfigureAwait(false); }
        catch (Exception ex) { Log.Warn(Src, "Messschleife endete mit Fehler", ex); }
        try { cts.Dispose(); } catch { /* ignore */ }

        try { await _gate.WaitAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            Log.Error(Src, "Nachträgliche Wiederherstellung konnte nicht synchronisiert werden", ex);
            return;
        }
        bool activationLocked = false;
        try
        {
            // The journal is shared by every BoostSession of this process (MainViewModel creates a new one per boost):
            // hold the process-wide activation gate so no session can become active (and journal changes) while this
            // RestoreAll runs, and skip it if any session – this one restarted, or a newer one – is active.
            await ActivationGate.WaitAsync().ConfigureAwait(false);
            activationLocked = true;
            if (_active || Volatile.Read(ref s_activeSessions) > 0)
            {
                // A new boost started meantime; its own stop restores the whole journal (including these entries).
                Log.Info(Src, "Messschleife beendet – neue Boost-Sitzung aktiv, deren Ende stellt alles wieder her.");
                return;
            }
            if (!HasPendingEntriesSafe())
            {
                Log.Info(Src, "Messschleife beendet – keine nachträglichen Änderungen.");
                return;
            }
            Emit(null, "Messschleife beendet – nachträgliche Änderungen werden wiederhergestellt …");
            var report = await RestoreJournalAsync().ConfigureAwait(false);
            _lastReport = report;
            EmitReport(null, report);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Nachträgliche Wiederherstellung fehlgeschlagen", ex);
        }
        finally
        {
            if (activationLocked) ActivationGate.Release();
            _gate.Release();
        }
    }

    private async Task<RestoreReport> RestoreJournalAsync()
    {
        var first = RestoreOnce();
        if (first.Failed == 0) return first;

        // Transient failures (e.g. a service still stopping) – one retry; the watchdog retries again at exit.
        await Task.Delay(RestoreRetryDelay).ConfigureAwait(false);
        var second = RestoreOnce();
        var messages = new List<string>(first.Messages.Count + second.Messages.Count);
        messages.AddRange(first.Messages);
        messages.AddRange(second.Messages);
        return new RestoreReport(first.Restored + second.Restored, second.Failed, messages);
    }

    private RestoreReport RestoreOnce()
    {
        try
        {
            return RestoreCoordinator.RestoreAll(_journal, RestoreHandlerRegistry.CreateAll(_cfg))
                   ?? new RestoreReport(0, 0, Array.Empty<string>());
        }
        catch (Exception ex)
        {
            Log.Error(Src, "RestoreCoordinator fehlgeschlagen", ex);
            int pending = 0;
            try { pending = _journal.Entries.Count; } catch { /* ignore */ }
            return new RestoreReport(0, Math.Max(1, pending), new[] { "Wiederherstellung fehlgeschlagen: " + ex.Message });
        }
    }

    private void EmitReport(IProgress<string>? progress, RestoreReport report)
    {
        foreach (var m in report.Messages) Log.Info(Src, m);
        Emit(progress, report.Failed == 0
            ? $"Wiederherstellung abgeschlossen: {report.Restored} Änderung(en) zurückgesetzt."
            : $"Wiederherstellung unvollständig: {report.Restored} zurückgesetzt, {report.Failed} fehlgeschlagen – " +
              "wird beim Beenden bzw. nächsten Start automatisch erneut versucht.");
    }

    // =====================================================================================================
    // Preflight
    // =====================================================================================================
    public IReadOnlyList<DiagnosticFinding> RunPreflight(GameProcessInfo game)
    {
        try
        {
            return Preflight.Run(game, Gpu, _cfg);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Vorabprüfung fehlgeschlagen", ex);
            return new[]
            {
                new DiagnosticFinding("preflight-error", FindingSeverity.Warning, "Vorabprüfung fehlgeschlagen", ex.Message, null)
            };
        }
    }

    // =====================================================================================================
    // Helpers
    // =====================================================================================================
    [MemberNotNull(nameof(_power), nameof(_cpu), nameof(_bg), nameof(_kernel), nameof(_core), nameof(_frames), nameof(_system),
        nameof(_pressure), nameof(_classifier), nameof(_report), nameof(_stabilizer), nameof(_realtime), nameof(_elite))]
    private void CreateComponents()
    {
        _power = new PowerManager(_cfg);
        _cpu = new CpuOptimizer(_cfg);
        _bg = new BackgroundManager(_cfg, _cpu);
        _frames = new FrameMonitor();
        _system = new SystemMonitor();
        _pressure = new SystemPressureSampler();
        _classifier = new BottleneckClassifier();
        _report = new ReportHolder();
        _kernel = new KernelSchedulerMonitor(_cfg);
        _elite = new FrameCore.Elite.EliteSystemMode(_cfg, _bg);

        var frames = _frames; // this session's monitor, also after a later RecreateComponents
        var report = _report;
        _stabilizer = new StabilizerContext(_cfg, _bg);
        _core = new AdaptiveCoreEngine(_cfg, _journal, _cpu, _bg, _power, _kernel,
            window => frames.IsRunning ? frames.GetStats(window) : null,
            () => report.Value,
            new BackgroundContenderActions(_bg), _elite, _stabilizer, LimiterRestoreHandlers());
        _core.StatusChanged += status => Raise(() => AdaptiveStatusUpdated?.Invoke(status));
        var core = _core;
        _realtime = new RealtimeStabilizer(new RealtimeProbe(), new RealtimeActuator(_cfg, _bg, _journal, core),
            text => Emit(null, text), Environment.ProcessorCount, TimeSpan.FromMilliseconds(Math.Clamp(_cfg.MonitorIntervalMs, 250, 5000)),
            gamePid => VramConsumers.Top(gamePid).Select(v => (v.Name, v.DedicatedMb)).ToList());
    }

    private void RecreateComponents()
    {
        DisposeLoopComponents(includeGpu: false);
        CreateComponents();
    }

    /// <summary>
    /// Disposes the components the monitoring loop works on (engine, kernel monitor, frame and system monitor, optionally
    /// the GPU manager). If a loop that did not stop in time is still running (<see cref="_lateLoopTask"/>), they are
    /// disposed only after it has finished – never under the running loop. Caller must hold <see cref="_gate"/>.
    /// </summary>
    private void DisposeLoopComponents(bool includeGpu)
    {
        var core = _core;
        var kernel = _kernel;
        var frames = _frames;
        var system = _system;
        var pressure = _pressure;
        var gpu = includeGpu ? Gpu : null;
        void DisposeAll()
        {
            try { pressure.Dispose(); } catch (Exception ex) { Log.Warn(Src, "SystemPressureSampler-Dispose fehlgeschlagen", ex); }
            try { core.Dispose(); } catch (Exception ex) { Log.Warn(Src, "AdaptiveCoreEngine-Dispose fehlgeschlagen", ex); }
            try { kernel.Dispose(); } catch (Exception ex) { Log.Warn(Src, "KernelSchedulerMonitor-Dispose fehlgeschlagen", ex); }
            try { frames.Dispose(); } catch (Exception ex) { Log.Warn(Src, "FrameMonitor-Dispose fehlgeschlagen", ex); }
            try { system.Dispose(); } catch (Exception ex) { Log.Warn(Src, "SystemMonitor-Dispose fehlgeschlagen", ex); }
            try { gpu?.Dispose(); } catch (Exception ex) { Log.Warn(Src, "GpuManager-Dispose fehlgeschlagen", ex); }
        }

        if (_lateLoopTask is { IsCompleted: false } late)
        {
            Log.Info(Src, "Messschleife läuft noch – ihre Komponenten werden erst nach ihrem Ende freigegeben.");
            late.ContinueWith(_ => DisposeAll(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        else
        {
            DisposeAll();
        }
    }

    /// <summary>Latest Adaptive Core Engine status of the current/last session (also between events).</summary>
    public AdaptiveCoreStatus? AdaptiveStatus
    {
        get
        {
            try { return _core.GetStatus(); }
            catch (Exception ex) { Log.Debug(Src, "Adaptive-Status nicht lesbar: " + ex.Message); return null; }
        }
    }

    private int CountJournal(string kind)
    {
        try { return _journal.Entries.Count(e => e.Kind == kind); }
        catch { return 0; }
    }

    /// <summary>Logs, reports progress and raises ActionLogged (via the event pump).</summary>
    private void Emit(IProgress<string>? progress, string message)
    {
        Log.Info(Src, message);
        if (progress != null)
        {
            try { progress.Report(message); }
            catch (Exception ex) { Log.Warn(Src, "Fortschrittsmeldung fehlgeschlagen", ex); }
        }
        Raise(() => ActionLogged?.Invoke(message));
    }

    private void Raise(Action a) => _events.Writer.TryWrite(a);

    private async Task PumpEventsAsync()
    {
        try
        {
            await foreach (var a in _events.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { a(); }
                catch (Exception ex) { Log.Warn(Src, "Event-Handler hat eine Ausnahme ausgelöst", ex); }
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Event-Pumpe beendet", ex);
        }
    }

    // =====================================================================================================
    // Dispose
    // =====================================================================================================
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; // blocks new starts; StopAndRestore still works

        try
        {
            // Called unconditionally: it is a cheap no-op when nothing is active, and it also covers a start that is
            // still in progress (aborted + rolled back, or – if it already passed the abort point – restored afterwards).
            // Task.Run + ConfigureAwait(false) inside → no deadlock when called on the UI thread.
            StopAndRestoreAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Wiederherstellung beim Beenden fehlgeschlagen", ex);
        }

        // Wait until nobody uses the components any more, then release them.
        _gate.Wait();
        try
        {
            if (_framesRunning)
            {
                try { _frames.Stop(); } catch { /* ignore */ }
                _framesRunning = false;
            }
            try { _csv?.Dispose(); } catch (Exception ex) { Log.Warn(Src, "CSV-Dispose fehlgeschlagen", ex); }
            _csv = null;
            // A loop that never finished (see RestoreAfterLateLoopAsync) may still use engine, monitors and GPU manager –
            // they are then released only after it has ended.
            DisposeLoopComponents(includeGpu: true);
            try { _startAbortCts?.Dispose(); } catch { /* ignore */ }
            _startAbortCts = null;
            if (_loopTask == null || _loopTask.IsCompleted)
            {
                try { _loopCts?.Dispose(); } catch { /* ignore */ }
            }
            _loopCts = null;
            _loopTask = null;
        }
        finally
        {
            _gate.Release();
        }
        _events.Writer.TryComplete();
    }
}

/// <summary>What the user consented to in the single start dialog (besides the boost itself, which includes ELITE).</summary>
/// <param name="AllowDriverLimiter">Explicit opt-in for the driver frame limiter (never pre-ticked).</param>
public sealed record BoostStartOptions(bool AllowDriverLimiter);
