using System.Diagnostics;
using System.Globalization;
using ZenkaiBooster.Core;
using ZenkaiBooster.Hardware;
using ZenkaiBooster.Monitoring;
using ZenkaiBooster.Optimization;
using CandidateKind = ZenkaiBooster.Adaptive.AdaptiveAction;

namespace ZenkaiBooster.Adaptive;

/// <summary>
/// Adaptive Core Engine: finds real CPU bottlenecks and competing background load (kernel ETW via
/// <see cref="KernelSchedulerMonitor"/>) and applies CPU-scheduling changes (power plan, game priority, game High-QoS,
/// EcoQoS / CPU sets for measured contenders) <b>only if they measurably help</b>.
/// <para>Every candidate runs an A/B/A experiment: baseline 15 s → apply → settle 3 s → trial 15 s → (if better) revert →
/// settle 3 s → control 10 s → keep (re-apply) only if the control fell back towards the baseline
/// (<see cref="ExperimentDecision"/>). Every change goes through the existing managers (write-ahead journal); a revert
/// restores exactly the entries the change created (<see cref="RestoreCoordinator.RestoreEntries"/>). Kept changes are
/// re-validated every 10 min and stay journaled, so session end / watchdog restore them like everything else.</para>
/// <para>Self-load: kernel captures are never taken during frame-based measurement windows (they would bias the
/// result), and otherwise only every 30–60 s for 3 s. Status events ≤ 1 Hz.</para>
/// <para>Hardware-aware: no power-plan experiment on battery (a kept one is taken back when the laptop is unplugged);
/// windows measured on different power sources (AC ↔ battery) are never compared; contender CPU sets follow the processor
/// topology (<see cref="CpuOptimizer.SelectBackgroundCpuSets"/>) and the experiment is skipped when there is no sensible
/// split.</para>
/// <para>Bottleneck-driven (v3): only experiments that match the limit found by the
/// <see cref="ZenkaiBooster.Monitoring.BottleneckClassifier"/> are run (<see cref="BottleneckActionPolicy"/>) – nothing
/// CPU-side while GPU-/frame-cap-/VRAM-limited, memory priority for RAM pressure, throttling of disk-heavy processes for
/// storage limits, never the power plan under thermal/power limits. Without a report (no frame data yet) the
/// vendor-neutral CPU-side set is used and the A/B/A measurement decides alone. Kernel windows are only taken when a
/// CPU-side candidate needs them. Each action has a cooldown after a failed/rejected attempt; a kept change that becomes
/// counterproductive (sustained thermal/power limit) is rolled back at once, and a kept change is re-validated early when
/// the primary limit changed since it was kept.</para>
/// Never touches clocks, voltages, power limits, drivers or the kernel; never Realtime; never the game's CPU affinity.
/// </summary>
public sealed class AdaptiveCoreEngine : IDisposable
{
    private const string Src = "AdaptiveCore";

    // ---------------------------------------------------------------- protocol
    public const int BaselineSeconds = 15;
    public const int SettleSeconds = 3;
    public const int TrialSeconds = 15;
    public const int ControlSeconds = 10;
    public const int MaxAttemptsPerCandidate = 2;
    private static readonly TimeSpan PauseBetweenExperiments = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RevalidateInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RevalidateRetry = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ObserveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ThreadRefreshInterval = TimeSpan.FromSeconds(5);
    private const double ContenderMinSharePercent = 5;
    private const int MaxHistory = 40;
    private const long PublishIntervalMs = 1000;

    // Candidate ids (stable, used in logs and for the attempt bookkeeping).
    public const string PowerPlanId = "power-plan";
    public const string GamePriorityId = "game-priority";
    public const string GameQosId = "game-qos";
    public const string ContenderEcoQosId = "contender-ecoqos";
    public const string ContenderCpuSetsId = "contender-cpusets";
    public const string ContenderMemoryPriorityId = "contender-memprio";
    public const string DiskContenderThrottleId = "disk-contenders";

    /// <summary>No new attempt of the same action within this time after it was rejected, failed or rolled back.</summary>
    public static readonly TimeSpan ActionCooldown = TimeSpan.FromMinutes(5);
    /// <summary>A kept change is re-validated after this time already when the primary limit changed since it was kept.</summary>
    private static readonly TimeSpan RevalidateOnFocusChange = TimeSpan.FromMinutes(2);
    private const double MemoryContenderMinMb = 300;
    private const double DiskContenderMinMbPerSec = 2;
    private const int MaxResourceContenders = 6;

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    private readonly BoosterConfig _cfg;
    private readonly IChangeJournal _journal;
    private readonly CpuOptimizer _cpu;
    private readonly BackgroundManager _bg;
    private readonly PowerManager _power;
    private readonly KernelSchedulerMonitor _kernel;
    private readonly Func<TimeSpan, FrameStats?> _frameStats;
    private readonly Func<BottleneckReport?> _bottleneck;
    private readonly IContenderActions _contenders;
    private readonly ZenkaiBooster.Elite.IEliteActions? _elite;
    private readonly IStabilizerContext? _stab;
    private readonly IReadOnlyList<IRestoreHandler> _handlers;

    // SMART FPS STABILIZER (switchable live from the dashboard)
    public const string GpuContenderId = "gpu-contenders";
    public const string SmartLimiterId = "smart-limiter";
    private const double GpuContenderMinPercent = 5;
    private volatile bool _stabilizerEnabled;
    private volatile bool _limiterEnabled;
    private readonly List<long> _spikeCapturesMs = new();   // guarded by _state
    private long _lastKernelCaptureMs = long.MinValue / 2;
    private bool _kernelOk;
    private string? _limiterNote;                           // guarded by _state

    private readonly CancellationTokenSource _stopCts = new();
    private volatile bool _stopping;
    private volatile bool _disposed;
    private int _running;

    // state (guarded by _state)
    private readonly object _state = new();
    private string _phase = "Bereit";
    private SchedulerStats? _lastStats;
    private readonly List<ExperimentRecord> _experiments = new();
    private readonly List<KeptChange> _kept = new();
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notApplicable = new(StringComparer.Ordinal);
    private bool _batterySkipReported;
    private bool _cpuSetSplitReported;
    private bool _memoryPriorityUnsupportedReported;
    private readonly Dictionary<string, long> _cooldownUntilMs = new(StringComparer.Ordinal);
    private ActionPlan? _plan;
    private string? _lastPlanRecordKey;

    // status throttle (guarded by _publishLock)
    private readonly object _publishLock = new();
    private readonly Timer _publishTimer;
    private long _lastPublishMs = long.MinValue / 2;
    private bool _publishScheduled;

    private long _lastThreadRefreshMs;

    /// <param name="Targets">Contender processes (pid + creation time, so a recycled pid is never changed); empty otherwise.</param>
    private sealed record Candidate(string Id, CandidateKind Kind, string Name, string Description, double Score,
        IReadOnlyList<(int Pid, long StartTime)> Targets, int? LimiterFps = null);

    private static readonly IReadOnlyList<(int Pid, long StartTime)> NoTargets = Array.Empty<(int, long)>();

    private sealed class KeptChange
    {
        public required Candidate Candidate { get; init; }
        public required List<string> EntryIds { get; set; }
        public required double? DeltaPercent { get; set; }
        public required long ValidatedMs { get; set; }
        /// <summary>Primary limit when the change was kept/re-validated (early re-validation when it changes).</summary>
        public LimitKind FocusAtKeep { get; set; } = LimitKind.Unknown;
        /// <summary>Measured effect (baseline → trial), German.</summary>
        public string Effect { get; set; } = "";
        /// <summary>Trial-window values the guard compares against; null = no guard (no frame data).</summary>
        public SmartStabilizer.GuardReference? Reference { get; set; }
        public long GuardSinceMs { get; set; }
        public long GuardLastActionMs { get; set; } = long.MinValue / 2;
    }

    /// <summary>Result of one experiment run.</summary>
    private enum RunResult { NotStarted, Kept, NotKept }

    /// <param name="bottleneck">Latest bottleneck report of the monitoring loop (null = none yet → legacy candidate set).</param>
    /// <param name="contenders">Contender actions for the RAM / storage experiments (adapter over the background manager).</param>
    public AdaptiveCoreEngine(BoosterConfig cfg, IChangeJournal journal, CpuOptimizer cpu, BackgroundManager bg, PowerManager power,
        KernelSchedulerMonitor kernel, Func<TimeSpan, FrameStats?> frameStats, Func<BottleneckReport?> bottleneck,
        IContenderActions contenders, ZenkaiBooster.Elite.IEliteActions? elite = null,
        IStabilizerContext? stabilizer = null, IEnumerable<IRestoreHandler>? limiterHandlers = null)
    {
        _bottleneck = bottleneck ?? throw new ArgumentNullException(nameof(bottleneck));
        _contenders = contenders ?? throw new ArgumentNullException(nameof(contenders));
        _elite = elite;
        _stab = stabilizer;
        _stabilizerEnabled = cfg?.EnableSmartStabilizer ?? false;
        _limiterEnabled = cfg?.EnableSmartLimiter ?? false;
        _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _cpu = cpu ?? throw new ArgumentNullException(nameof(cpu));
        _bg = bg ?? throw new ArgumentNullException(nameof(bg));
        _power = power ?? throw new ArgumentNullException(nameof(power));
        _kernel = kernel ?? throw new ArgumentNullException(nameof(kernel));
        _frameStats = frameStats ?? throw new ArgumentNullException(nameof(frameStats));

        // Exactly the kinds the candidates can create – reverting an experiment never needs anything else.
        var handlers = new List<IRestoreHandler>();
        handlers.AddRange(_power.CreateRestoreHandlers());
        handlers.AddRange(_cpu.CreateRestoreHandlers());
        handlers.AddRange(_bg.CreateRestoreHandlers());
        if (_elite != null) handlers.AddRange(_elite.CreateRestoreHandlers());
        if (limiterHandlers != null) handlers.AddRange(limiterHandlers);
        _handlers = handlers;

        _publishTimer = new Timer(_ => PublishScheduled(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Raised on the thread pool, at most once per second, with the latest state.</summary>
    public event Action<AdaptiveCoreStatus>? StatusChanged;

    public bool IsStopping => _stopping;

    /// <summary>No new experiments or changes after this call; a running wait/capture is aborted. Never blocks.</summary>
    public void BeginStop()
    {
        _stopping = true;
        try { _stopCts.Cancel(); }
        catch (ObjectDisposedException) { /* disposed */ }
        catch (AggregateException ex) { Log.Warn(Src, "Abbruch meldete Fehler", ex); }
    }

    /// <summary>Snapshot of the current state (thread-safe).</summary>
    public AdaptiveCoreStatus GetStatus()
    {
        lock (_state)
        {
            return new AdaptiveCoreStatus(
                _phase,
                _lastStats,
                _experiments.ToArray(),
                _kept.Select(DescribeKept).ToArray())
            {
                Focus = _plan?.Focus ?? LimitKind.Unknown,
                PlanNotes = _plan?.Notes ?? Array.Empty<string>(),
                Stabilizer = BuildStabilizerStatusLocked()
            };
        }
    }

    // =====================================================================================================
    // SMART FPS STABILIZER – switches and status
    // =====================================================================================================
    public bool StabilizerEnabled => _stabilizerEnabled;
    public bool LimiterEnabled => _limiterEnabled;

    /// <summary>
    /// Switches the SMART FPS STABILIZER on/off live. Off: no stability objective, no spike-triggered captures, no guard, and
    /// a kept SMART limiter is taken back (it only exists for the stabilizer). Other kept changes stay – they were proven by
    /// the regular A/B/A protocol and keep being re-validated.
    /// </summary>
    public void SetStabilizerEnabled(bool on)
    {
        _stabilizerEnabled = on;
        Log.Info(Src, on ? "SMART FPS STABILIZER eingeschaltet." : "SMART FPS STABILIZER ausgeschaltet.");
        if (!on) RevertKind(CandidateKind.SmartLimiter, "SMART FPS STABILIZER ausgeschaltet – Limiter zurückgenommen.");
        Publish();
    }

    /// <summary>Switches the opt-in SMART limiter; off takes a kept limiter back at once.</summary>
    public void SetLimiterEnabled(bool on)
    {
        _limiterEnabled = on;
        Log.Info(Src, on ? "SMART-Limiter erlaubt." : "SMART-Limiter ausgeschaltet.");
        if (!on) RevertKind(CandidateKind.SmartLimiter, "Limiter in den Einstellungen ausgeschaltet – zurückgenommen.");
        Publish();
    }

    // =====================================================================================================
    // coordination (one engine: no competing, duplicate or contradicting changes, no biased A/B/A windows)
    // =====================================================================================================
    /// <summary>
    /// Actions that write the same system setting and therefore never coexist: the power-plan switch and the ELITE processor
    /// power tuning (both change the processor power settings – a later scheme switch would silently void the Elite values),
    /// and the contender CPU-set confinement and the ELITE core partition (both set the default CPU sets of background
    /// processes – one revert would overwrite the other's state). While one of a group is kept, the others are not tried.
    /// </summary>
    internal static readonly CandidateKind[][] ConflictGroups =
    {
        new[] { CandidateKind.PowerPlan, CandidateKind.EliteCpuPower },
        new[] { CandidateKind.ContenderCpuSets, CandidateKind.EliteCorePartition }
    };

    /// <summary>Pure: true when <paramref name="kind"/> conflicts with one of <paramref name="kept"/> (other member of a group).</summary>
    internal static bool Conflicts(CandidateKind kind, IEnumerable<CandidateKind> kept) =>
        ConflictGroups.Any(g => g.Contains(kind) && kept.Any(k => k != kind && g.Contains(k)));

    private bool ConflictsWithKept(CandidateKind kind)
    {
        lock (_state) return Conflicts(kind, _kept.Select(k => k.Candidate.Kind));
    }

    /// <summary>
    /// Bumped whenever a change is reverted from outside the experiment loop (ELITE emergency stop, limiter switched off). A
    /// measurement window that spans such a revert compares two different system states – the experiment is discarded.
    /// </summary>
    private int _changeEpoch;

    private bool EpochChanged(int epoch0, string recordId, MeasurementWindow baseline, MeasurementWindow? trial,
        Candidate? revertCandidate = null, IReadOnlyList<string>? revertIds = null)
    {
        if (Volatile.Read(ref _changeEpoch) == epoch0) return false;
        bool reverted = revertCandidate is null || revertIds is null || revertIds.Count == 0 || Revert(revertCandidate, revertIds);
        FinishRecord(recordId, ExperimentOutcome.Inconclusive, baseline, trial, null,
            "Während der Messung wurde eine andere Änderung zurückgenommen – Messung nicht vergleichbar, Änderung verworfen." +
            (reverted ? "" : RevertFailedText));
        Log.Info(Src, "Experiment verworfen: Systemzustand änderte sich während der Messung (Rücknahme außerhalb des Experiments).");
        return true;
    }

    private void RevertKind(CandidateKind kind, string why)
    {
        List<KeptChange> victims;
        lock (_state)
        {
            victims = _kept.Where(k => k.Candidate.Kind == kind).ToList();
            foreach (var k in victims) _kept.Remove(k);
        }
        if (victims.Count > 0) Interlocked.Increment(ref _changeEpoch);
        foreach (var k in victims)
        {
            if (!Revert(k.Candidate, k.EntryIds)) { lock (_state) _kept.Add(k); continue; }
            AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12], k.Candidate.Name, k.Candidate.Description,
                DateTime.UtcNow, ExperimentOutcome.Reverted, null, null, null, null, k.DeltaPercent, why));
        }
    }

    /// <summary>True while the SMART limiter is kept (its cap is the engine's own, not a user limit).</summary>
    public bool OwnLimiterActive => OwnLimiterKept();

    private bool OwnLimiterKept()
    {
        lock (_state) return _kept.Any(k => k.Candidate.Kind == CandidateKind.SmartLimiter);
    }

    /// <summary>Caller holds _state.</summary>
    private StabilizerStatus? BuildStabilizerStatusLocked()
    {
        if (_stab == null) return null;
        StutterReport? st = null;
        FrameStats? lng = null;
        LatencyReport? lat = null;
        try { st = _stab.Stutter; lng = _stab.LongStats; lat = _stab.Latency; }
        catch (Exception ex) { Log.Debug(Src, "Stabilizer-Status nicht lesbar: " + ex.Message); }

        bool on = _stabilizerEnabled;
        var improvements = _kept.Where(k => k.Effect.Length > 0).Select(k => k.Candidate.Name + ": " + k.Effect).ToArray();
        string state = !on ? "Aus"
            : st is not { Active: true } ? (lng is { Fps: > 0 } ? "Überwacht – keine auffälligen Ruckler" : "Wartet auf Frame-Daten")
            : st.FixableBySystem ? "Ruckler erkannt – passende Maßnahmen werden geprüft"
            : "Ruckler erkannt – Ursache ist systemseitig nicht behebbar";
        if (on && _kept.Any(k => k.Candidate.Kind == CandidateKind.SmartLimiter)) state += " · Limiter aktiv";

        string limiter;
        var lim = SafeLimiter();
        var keptLimiter = _kept.FirstOrDefault(k => k.Candidate.Kind == CandidateKind.SmartLimiter);
        if (!_limiterEnabled) limiter = "Aus (optional – senkt die Ø FPS bewusst für gleichmäßigere Frametimes)";
        else if (keptLimiter != null) limiter = $"Aktiv: {keptLimiter.Candidate.LimiterFps} FPS über {lim?.Name ?? "Treiber"}";
        else if (lim == null) limiter = "Grafikkarte des Spiels noch nicht ermittelt";
        else if (!lim.Supported) limiter = "Nicht verfügbar: " + (lim.UnsupportedReason ?? "Schnittstelle fehlt");
        else if (lim.ExistingCapFps is int cap) limiter = $"Eigenes Treiber-Limit aktiv ({cap} FPS) – SMART-Limiter bleibt aus";
        else limiter = "Bereit (" + lim.Name + ")" + (_limiterNote is { } n ? " – " + n : "");

        long now = Environment.TickCount64;
        int recent = _spikeCapturesMs.Count(t => now - t <= (long)SmartStabilizer.SpikeCaptureBudgetWindow.TotalMilliseconds);
        return new StabilizerStatus(on, _limiterEnabled, state, st, lng, lat, improvements, limiter, recent);
    }

    private ILimiterControl? SafeLimiter()
    {
        try { return _stab?.Limiter; }
        catch (Exception ex) { Log.Debug(Src, "Limiter nicht lesbar: " + ex.Message); return null; }
    }

    private StutterReport? CurrentStutter()
    {
        if (!_stabilizerEnabled || _stab == null) return null;
        try { return _stab.Stutter; }
        catch (Exception ex) { Log.Debug(Src, "Ruckler-Bericht nicht lesbar: " + ex.Message); return null; }
    }

    private FrameStats? CurrentLongStats()
    {
        try { return _stab?.LongStats; }
        catch (Exception ex) { Log.Debug(Src, "Langzeit-Statistik nicht lesbar: " + ex.Message); return null; }
    }

    /// <summary>Latest kernel scheduler window (input of the bottleneck classification), null before the first one.</summary>
    public SchedulerStats? LastScheduler
    {
        get { lock (_state) return _lastStats; }
    }

    // =====================================================================================================
    // main loop
    // =====================================================================================================
    /// <summary>Long-running loop owned by the boost session. Ends on cancellation, BeginStop or game exit. Never throws.</summary>
    public async Task RunAsync(GameProcessInfo game, CancellationToken ct)
    {
        if (game is null) return;
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            Log.Warn(Src, "RunAsync läuft bereits – zweiter Aufruf ignoriert.");
            return;
        }

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
            var token = linked.Token;

            SetPhase("Kernel-Analyse wird vorbereitet …");
            bool kernelOk = !_stopping && await Task.Run(() => _kernel.Start(game.Pid), token).ConfigureAwait(false);
            if (!kernelOk)
            {
                string why = _kernel.LastError ?? "unbekannter Grund";
                Log.Info(Src, $"Kernel-Analyse nicht verfügbar ({why}) – Experimente nur mit Frame-Daten.");
                lock (_state) _lastStats = KernelSchedulerMonitor.Unavailable(why);
            }
            _kernelOk = kernelOk;

            if (!_cfg.EnableAdaptive)
            {
                await ObserveOnlyAsync(game, kernelOk, token).ConfigureAwait(false);
                return;
            }

            while (!token.IsCancellationRequested && !_stopping)
            {
                if (!IsAlive(game))
                {
                    SetPhase("nanos world wurde beendet – Adaptive Core Engine angehalten.");
                    break;
                }
                if (!await WaitForGameReadyAsync(game, kernelOk, token).ConfigureAwait(false)) break;

                // 0) laptop unplugged while a power-plan change is kept → take it back (it also affects battery operation);
                //    a kept change that the current bottleneck makes counterproductive → take it back as well
                RevertPowerPlanOnBattery();
                RollBackCounterproductive();
                GuardKeptChanges();

                // 1) re-validate kept changes that are due
                KeptChange? due = NextDueKept();
                if (due != null)
                {
                    await RevalidateAsync(due, game, kernelOk, token).ConfigureAwait(false);
                    await PauseAsync(game, PauseBetweenExperiments, "Pause nach der Überprüfung", token).ConfigureAwait(false);
                    continue;
                }

                // 2) what limits the game → which actions are worth testing at all
                ActionPlan plan = UpdatePlan();
                if (!plan.AnyAllowed)
                {
                    await IdleAsync(game, token, plan).ConfigureAwait(false);
                    continue;
                }

                // 3) scheduler analysis (3 s kernel window) – only when a CPU-side candidate needs it
                SchedulerStats? stats = kernelOk && NeedsKernelWindow(plan)
                    ? await AnalyzeAsync("Analysiere Scheduler (Kernel-ETW, 3 s) …", token).ConfigureAwait(false)
                    : null;

                // 4) best remaining candidate for this bottleneck
                Candidate? candidate = await PickCandidateAsync(game, stats, plan, token).ConfigureAwait(false);
                if (candidate == null)
                {
                    await IdleAsync(game, token, plan).ConfigureAwait(false);
                    continue;
                }

                RunResult result = await RunExperimentAsync(candidate, game, kernelOk, revalidation: null, token).ConfigureAwait(false);
                if (result == RunResult.NotKept) StartCooldown(candidate.Id);
                await PauseAsync(game, PauseBetweenExperiments, "Pause zwischen Experimenten", token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // normal stop
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Adaptive Core Engine unerwartet beendet", ex);
            SetPhase("Adaptive Core Engine angehalten (Fehler – Details im Log).");
        }
        finally
        {
            try { _kernel.Stop(); } catch (Exception ex) { Log.Warn(Src, "Kernel-Analyse konnte nicht beendet werden", ex); }
            if (_stopping) SetPhase("Beendet – alle Änderungen werden zurückgesetzt.");
            linked?.Dispose();
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>EnableAdaptive = false: analysis only, no changes.</summary>
    private async Task ObserveOnlyAsync(GameProcessInfo game, bool kernelOk, CancellationToken token)
    {
        Log.Info(Src, "Experimente in der Konfiguration deaktiviert – nur Analyse.");
        while (!token.IsCancellationRequested && !_stopping && IsAlive(game))
        {
            if (kernelOk && IsForeground(game))
                await AnalyzeAsync("Analysiere Scheduler (nur Beobachtung) …", token).ConfigureAwait(false);
            for (int s = (int)ObserveInterval.TotalSeconds; s > 0 && !token.IsCancellationRequested; s--)
            {
                SetPhase(kernelOk
                    ? $"Nur Beobachtung (Experimente deaktiviert) – nächste Analyse in {s} s"
                    : "Nur Beobachtung (Experimente deaktiviert) – Kernel-Analyse nicht verfügbar");
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
    }

    // =====================================================================================================
    // experiment
    // =====================================================================================================
    private async Task<RunResult> RunExperimentAsync(Candidate candidate, GameProcessInfo game, bool kernelOk,
        KeptChange? revalidation, CancellationToken token)
    {
        bool frameMode = HasFrameData();
        bool kernelMode = !frameMode && kernelOk;
        if (!frameMode && !kernelMode) return RunResult.NotStarted;
        string prefix = revalidation != null ? $"Überprüfung „{candidate.Name}“" : $"Experiment „{candidate.Name}“";

        // ---- A: baseline (without the change)
        // AC ↔ battery switches change CPU/GPU limits far more than any tested change: windows measured on different power
        // sources are never compared (laptops; desktops always report AC).
        PowerSource powerAtStart = CurrentPowerSource();
        // SMART FPS STABILIZER: stability objective (spikes/jitter, longer windows) when stutter is active, for actions that
        // address a stutter cause and always for the limiter (it lowers the mean FPS on purpose).
        ExperimentObjective objective = ObjectiveFor(candidate, frameMode);
        bool stab = objective == ExperimentObjective.Stability;
        double? cap = candidate.Kind == CandidateKind.SmartLimiter ? candidate.LimiterFps : null;
        int baseSec = stab ? SmartStabilizer.StabilityBaselineSeconds : BaselineSeconds;
        int trialSec = stab ? SmartStabilizer.StabilityTrialSeconds : TrialSeconds;
        int controlSec = stab ? SmartStabilizer.StabilityControlSeconds : ControlSeconds;
        if (stab) prefix += " (Stabilität)";
        int epoch0 = Volatile.Read(ref _changeEpoch);
        MeasurementWindow baseline = await MeasureAsync(baseSec, $"{prefix}: Basislinie", kernelMode, game, token).ConfigureAwait(false);
        string? invalid = ExperimentDecision.Validate(baseline) ?? PowerChangedText(powerAtStart);
        if (invalid != null)
        {
            Log.Info(Src, $"{prefix}: Basislinie verworfen – {invalid}");
            SetPhase($"{prefix}: Basislinie verworfen – {invalid}");
            return RunResult.NotStarted;
        }
        if (_stopping || token.IsCancellationRequested) return RunResult.NotStarted;

        // ---- apply
        string recordId = Guid.NewGuid().ToString("N")[..12];
        AddRecord(new ExperimentRecord(recordId, candidate.Name, candidate.Description, DateTime.UtcNow, ExperimentOutcome.Running,
            baseline.MeanFps, null, baseline.Low1Fps, null, null, revalidation != null ? "Erneute Überprüfung läuft …" : "Läuft …"));

        var (applied, ids) = Apply(candidate, game);
        if (ids.Count == 0)
        {
            if (IsContenderKind(candidate.Kind))
            {
                // The measured processes ended, are protected or already throttled – the contender set changes over time,
                // so this counts as an attempt instead of excluding the candidate for the whole session.
                if (revalidation == null) CountAttempt(candidate.Id);
                UpdateRecord(recordId, ExperimentOutcome.Skipped, null, null,
                    "Keiner der gemessenen Prozesse konnte geändert werden (beendet, geschützt oder bereits gedrosselt).");
            }
            else if (applied)
            {
                lock (_state) _notApplicable.Add(candidate.Id);
                UpdateRecord(recordId, ExperimentOutcome.Skipped, null, null, "Keine Änderung nötig – Einstellung ist bereits aktiv.");
            }
            else
            {
                if (revalidation == null) CountAttempt(candidate.Id);
                UpdateRecord(recordId, ExperimentOutcome.Failed, null, null, "Änderung konnte nicht angewendet werden (Details im Log).");
            }
            return RunResult.NotKept;
        }
        if (revalidation == null) CountAttempt(candidate.Id);
        Log.Info(Src, $"{prefix}: angewendet ({ids.Count} Journal-Eintrag/-Einträge).");

        try
        {
            // ---- B: trial (with the change)
            await SettleAsync($"{prefix}: Einschwingen", game, token).ConfigureAwait(false);
            MeasurementWindow trial = await MeasureAsync(trialSec, $"{prefix}: Testphase (mit Änderung)", kernelMode, game, token).ConfigureAwait(false);
            if (EpochChanged(epoch0, recordId, baseline, trial, revertCandidate: candidate, revertIds: ids)) return RunResult.NotKept;
            var stage1 = ExperimentDecision.Evaluate(baseline, trial, null, objective, cap);
            if (cap != null && stage1.Outcome == ExperimentOutcome.Failed)
            {
                // The driver did not apply the cap to the running game – retrying in this session cannot work.
                lock (_state) { _notApplicable.Add(candidate.Id); _limiterNote = "wirkt erst nach einem Spielneustart"; }
            }

            bool reverted = Revert(candidate, ids);
            ids = Array.Empty<string>();
            if (PowerChangedText(powerAtStart) is { } powerTrial)
            {
                FinishRecord(recordId, ExperimentOutcome.Inconclusive, baseline, trial, stage1.DeltaPercent,
                    powerTrial + (reverted ? " Änderung zurückgenommen." : RevertFailedText));
                Log.Info(Src, $"{prefix}: Inconclusive – {powerTrial}");
                return RunResult.NotKept;
            }
            if (stage1.Outcome != ExperimentOutcome.Running)
            {
                FinishRecord(recordId, stage1.Outcome, baseline, trial, stage1.DeltaPercent,
                    stage1.Verdict + (reverted ? " Änderung zurückgenommen." : RevertFailedText));
                Log.Info(Src, $"{prefix}: {stage1.Outcome} – {stage1.Verdict}");
                return RunResult.NotKept;
            }
            if (!reverted)
            {
                // The control window must run WITHOUT the change – with a (partly) failed revert it would measure the change
                // again and the A/B/A confirmation would be meaningless. The entries stay journaled (restored at session end).
                FinishRecord(recordId, ExperimentOutcome.Inconclusive, baseline, trial, stage1.DeltaPercent,
                    stage1.Verdict + " Kontrollmessung nicht möglich, weil die Zurücknahme fehlschlug – Änderung verworfen." + RevertFailedText);
                Log.Warn(Src, $"{prefix}: Zurücknahme vor der Kontrollmessung fehlgeschlagen – Ergebnis nicht bestätigbar.");
                return RunResult.NotKept;
            }

            // ---- A': control (change reverted)
            await SettleAsync($"{prefix}: Rücknahme, Einschwingen", game, token).ConfigureAwait(false);
            MeasurementWindow control = await MeasureAsync(controlSec, $"{prefix}: Kontrollmessung (ohne Änderung)", kernelMode, game, token).ConfigureAwait(false);
            if (EpochChanged(epoch0, recordId, baseline, trial)) return RunResult.NotKept;
            var stage2 = ExperimentDecision.Evaluate(baseline, trial, control, objective, cap);
            if (PowerChangedText(powerAtStart) is { } powerControl)
                stage2 = (ExperimentOutcome.Inconclusive, stage2.DeltaPercent, powerControl + " Änderung verworfen.");
            Log.Info(Src, $"{prefix}: {stage2.Outcome} – {stage2.Verdict}");

            if (stage2.Outcome != ExperimentOutcome.Kept)
            {
                FinishRecord(recordId, stage2.Outcome, baseline, trial, stage2.DeltaPercent, stage2.Verdict);
                return RunResult.NotKept;
            }
            if (_stopping || token.IsCancellationRequested)
            {
                FinishRecord(recordId, ExperimentOutcome.Inconclusive, baseline, trial, stage2.DeltaPercent, "Abgebrochen – der Boost wird beendet.");
                return RunResult.NotKept;
            }

            // ---- keep: re-apply
            var (reapplied, keptIds) = Apply(candidate, game);
            if (keptIds.Count == 0)
            {
                FinishRecord(recordId, ExperimentOutcome.Failed, baseline, trial, stage2.DeltaPercent,
                    stage2.Verdict + (reapplied ? " Erneutes Anwenden war nicht mehr nötig." : " Erneutes Anwenden fehlgeschlagen."));
                return RunResult.NotKept;
            }
            lock (_state)
            {
                _kept.Add(new KeptChange
                {
                    Candidate = candidate,
                    EntryIds = keptIds.ToList(),
                    DeltaPercent = stage2.DeltaPercent,
                    ValidatedMs = Environment.TickCount64,
                    FocusAtKeep = CurrentFocus(),
                    Effect = SmartStabilizer.EffectText(baseline, trial),
                    Reference = trial.Low1Fps is > 0 && trial.SpikeCount is { } sc && trial.JitterMs is { } jit
                        ? new SmartStabilizer.GuardReference(trial.Low1Fps.Value, sc * 60.0 / Math.Max(1, trial.Seconds), jit)
                        : null,
                    GuardSinceMs = 0
                });
            }
            FinishRecord(recordId, ExperimentOutcome.Kept, baseline, trial, stage2.DeltaPercent, stage2.Verdict);
            return RunResult.Kept;
        }
        catch (OperationCanceledException)
        {
            // Changes still applied stay journaled – the session restore right after this reverts them.
            FinishRecord(recordId, ExperimentOutcome.Inconclusive, baseline, null, null,
                "Abgebrochen – der Boost wird beendet, alle Änderungen werden zurückgesetzt.");
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"{prefix} fehlgeschlagen", ex);
            if (ids.Count > 0) Revert(candidate, ids);
            FinishRecord(recordId, ExperimentOutcome.Failed, baseline, null, null, "Experiment fehlgeschlagen: " + ex.Message);
            return RunResult.NotKept;
        }
    }

    private const string RevertFailedText = " Zurücknahme fehlgeschlagen – wird beim Beenden des Boosts erneut versucht.";

    // =====================================================================================================
    // SMART FPS STABILIZER – objective, guard, spike-triggered kernel windows
    // =====================================================================================================
    private ExperimentObjective ObjectiveFor(Candidate c, bool frameMode)
    {
        if (!frameMode) return ExperimentObjective.Throughput;
        if (c.Kind == CandidateKind.SmartLimiter) return ExperimentObjective.Stability;
        if (!_stabilizerEnabled) return ExperimentObjective.Throughput;
        var st = CurrentStutter();
        if (st is not { Active: true }) return ExperimentObjective.Throughput;
        // Under active stutter every experiment is judged by stability first (the throughput rules remain the fallback).
        return ExperimentObjective.Stability;
    }

    /// <summary>
    /// Guard for kept changes (SMART FPS STABILIZER): compares the last minute with the change's own trial window. A sustained
    /// degradation (60 s) makes the change due for an immediate A/B/A re-validation (which reverts it when it no longer
    /// helps); a severe one (30 s) reverts it at once. Not within 60 s after keeping, at most once per 5 min per change, never
    /// while the primary limit changed (that has its own early re-validation) – no flapping.
    /// </summary>
    private void GuardKeptChanges()
    {
        if (!_stabilizerEnabled || _stab == null) return;
        FrameStats? now = CurrentLongStats();
        if (now == null) return;
        long t = Environment.TickCount64;
        LimitKind focus = CurrentFocus();
        KeptChange? severe = null;
        lock (_state)
        {
            foreach (var k in _kept)
            {
                if (k.Reference is not { } r) continue;
                if (t - k.ValidatedMs < (long)SmartStabilizer.GuardGrace.TotalMilliseconds) { k.GuardSinceMs = 0; continue; }
                if (t - k.GuardLastActionMs < (long)SmartStabilizer.GuardCooldown.TotalMilliseconds) continue;
                if (focus != LimitKind.Unknown && k.FocusAtKeep != LimitKind.Unknown && focus != k.FocusAtKeep) { k.GuardSinceMs = 0; continue; }
                var v = SmartStabilizer.Guard(r, now);
                if (v == SmartStabilizer.GuardVerdict.Ok) { k.GuardSinceMs = 0; continue; }
                if (k.GuardSinceMs == 0) k.GuardSinceMs = t;
                long held = t - k.GuardSinceMs;
                if (v == SmartStabilizer.GuardVerdict.Severe && held >= (long)SmartStabilizer.GuardSevereSustain.TotalMilliseconds)
                {
                    severe = k;
                    break;
                }
                if (held >= (long)SmartStabilizer.GuardSustain.TotalMilliseconds)
                {
                    k.GuardLastActionMs = t;
                    k.GuardSinceMs = 0;
                    k.ValidatedMs = t - (long)RevalidateInterval.TotalMilliseconds; // due now → A/B/A decides
                    Log.Info(Src, $"Wächter: „{k.Candidate.Name}“ – Frametimes seit 60 s schlechter als beim Behalten " +
                                  $"(1 % Low {now.OnePercentLowFps:0} statt {r.Low1Fps:0}, {now.SpikesPerMinute:0.#} statt {r.SpikesPerMin:0.#} Ruckler/min) – sofortige Überprüfung.");
                }
            }
            if (severe != null) _kept.Remove(severe);
        }
        if (severe == null) return;
        if (!Revert(severe.Candidate, severe.EntryIds))
        {
            lock (_state) _kept.Add(severe);
            return;
        }
        StartCooldown(severe.Candidate.Id);
        string why = $"Wächter: deutliche Verschlechterung seit 30 s (1 % Low {now.OnePercentLowFps:0} statt {severe.Reference!.Low1Fps:0} FPS, " +
                     $"{now.SpikesPerMinute:0.#} statt {severe.Reference.SpikesPerMin:0.#} Ruckler/min) – sofort zurückgenommen.";
        Log.Info(Src, $"„{severe.Candidate.Name}“: {why}");
        AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12], severe.Candidate.Name, severe.Candidate.Description,
            DateTime.UtcNow, ExperimentOutcome.Reverted, null, null, null, null, severe.DeltaPercent, why));
    }

    private void ForwardKernelWindow(SchedulerStats stats, bool spikeTriggered)
    {
        if (_stab == null || stats is not { Available: true }) return;
        try { _stab.OnKernelWindow(stats, spikeTriggered); }
        catch (Exception ex) { Log.Debug(Src, "Kernel-Fenster konnte nicht weitergegeben werden: " + ex.Message); }
    }

    /// <summary>
    /// Spike-triggered kernel window: while a spike cluster is happening (≥ 3 spikes in 5 s), a 3-s kernel capture shows which
    /// driver (DPC/ISR) or process takes the CPU at that moment. Only outside measurement windows (it would bias them), at
    /// least 20 s apart and at most 6 per 5 minutes – the measurement load stays bounded.
    /// </summary>
    private async Task MaybeSpikeCaptureAsync(CancellationToken token)
    {
        if (!_kernelOk || !_stabilizerEnabled || _stab == null || _stopping) return;
        if (CurrentStutter() is not { SpikeClusterNow: true }) return;
        long now = Environment.TickCount64;
        lock (_state)
        {
            _spikeCapturesMs.RemoveAll(x => now - x > (long)SmartStabilizer.SpikeCaptureBudgetWindow.TotalMilliseconds);
            if (_spikeCapturesMs.Count >= SmartStabilizer.SpikeCaptureBudget) return;
            if (now - _lastKernelCaptureMs < (long)SmartStabilizer.SpikeCaptureMinSpacing.TotalMilliseconds) return;
            _spikeCapturesMs.Add(now);
        }
        _lastKernelCaptureMs = now;
        string before;
        lock (_state) before = _phase;
        SetPhase("Ruckler erkannt – Kernel-Messung (3 s) zur Ursachenanalyse …");
        SchedulerStats stats = await _kernel.CaptureAsync(KernelSchedulerMonitor.DefaultWindow, token).ConfigureAwait(false);
        if (stats.Available)
        {
            lock (_state) _lastStats = stats;
            ForwardKernelWindow(stats, spikeTriggered: true);
            Log.Info(Src, $"Spike-Kernelmessung: DPC/ISR max. {stats.DpcIsrPercentMaxCpu:0.#} % je CPU, " +
                          $"Konkurrenz {stats.TopContenders.Sum(c => c.SharePercent):0.#} %" +
                          (stats.TopDrivers.Count > 0 ? $", Treiber {stats.TopDrivers[0].Module}" : "") + ".");
        }
        SetPhase(before);
    }

    private async Task RevalidateAsync(KeptChange kept, GameProcessInfo game, bool kernelOk, CancellationToken token)
    {
        Candidate c = kept.Candidate;
        Log.Info(Src, $"Überprüfe aktive Optimierung „{c.Name}“ (alle {RevalidateInterval.TotalMinutes:0} min).");
        SetPhase($"Überprüfung „{c.Name}“: Änderung wird vorübergehend zurückgenommen …");

        lock (_state) _kept.Remove(kept);
        if (!Revert(c, kept.EntryIds))
        {
            // Entries are still journaled (restored at session end). Keep tracking them and try again later.
            lock (_state)
            {
                kept.ValidatedMs = Environment.TickCount64 - (long)(RevalidateInterval - RevalidateRetry).TotalMilliseconds;
                _kept.Add(kept);
            }
            return;
        }

        await SettleAsync($"Überprüfung „{c.Name}“: Einschwingen", game, token).ConfigureAwait(false);
        RunResult result = await RunExperimentAsync(c, game, kernelOk, kept, token).ConfigureAwait(false);
        // Kept → re-added with fresh entries; NotKept → stays reverted (ineffective now) and is not retried for a while
        if (result == RunResult.NotKept) StartCooldown(c.Id);
        if (result != RunResult.NotStarted) return;

        // The baseline could not be measured (alt-tab, loading …): put the change back and try again in 2 minutes.
        if (_stopping || token.IsCancellationRequested) return;
        if (c.Kind == CandidateKind.PowerPlan && CurrentPowerSource() == PowerSource.Battery)
        {
            Log.Info(Src, $"„{c.Name}“ wird im Akkubetrieb nicht erneut angewendet.");
            return;
        }
        var (_, ids) = Apply(c, game);
        if (ids.Count == 0)
        {
            Log.Warn(Src, $"„{c.Name}“ konnte nach abgebrochener Überprüfung nicht erneut angewendet werden.");
            return;
        }
        lock (_state)
        {
            _kept.Add(new KeptChange
            {
                Candidate = c,
                EntryIds = ids.ToList(),
                DeltaPercent = kept.DeltaPercent,
                ValidatedMs = Environment.TickCount64 - (long)(RevalidateInterval - RevalidateRetry).TotalMilliseconds,
                FocusAtKeep = kept.FocusAtKeep,
                Effect = kept.Effect,
                Reference = kept.Reference,
                GuardLastActionMs = kept.GuardLastActionMs
            });
        }
        Publish();
    }

    /// <summary>
    /// A kept change is due every <see cref="RevalidateInterval"/>, or after <see cref="RevalidateOnFocusChange"/> when the
    /// primary limit is now a different, known one than when it was kept (the change may no longer pay off).
    /// </summary>
    private KeptChange? NextDueKept()
    {
        long now = Environment.TickCount64;
        LimitKind focus = CurrentFocus();
        lock (_state)
        {
            return _kept.FirstOrDefault(k =>
                now - k.ValidatedMs >= (long)RevalidateInterval.TotalMilliseconds
                || (focus != LimitKind.Unknown && k.FocusAtKeep != LimitKind.Unknown && focus != k.FocusAtKeep
                    && now - k.ValidatedMs >= (long)RevalidateOnFocusChange.TotalMilliseconds));
        }
    }

    // =====================================================================================================
    // bottleneck → action plan
    // =====================================================================================================
    private BottleneckReport? CurrentReport()
    {
        try { return _bottleneck(); }
        catch (Exception ex)
        {
            Log.Debug(Src, "Engpass-Bericht nicht verfügbar: " + ex.Message);
            return null;
        }
    }

    private LimitKind CurrentFocus() => CurrentReport()?.Primary ?? LimitKind.Unknown;

    /// <summary>Builds the plan for the current report, publishes it and logs/records it once per change.</summary>
    private ActionPlan UpdatePlan()
    {
        BottleneckReport? report = CurrentReport();
        bool ownCap = OwnLimiterKept();
        bool elite = _elite is { Active: true };
        ActionPlan plan = elite ? BottleneckActionPolicy.PlanElite(report, ownCap) : BottleneckActionPolicy.Plan(report, ownCap);
        if (_stabilizerEnabled && _stab != null)
        {
            var lim = SafeLimiter();
            bool limiterAllowed = _limiterEnabled && lim is { Supported: true, ExistingCapFps: null };
            plan = BottleneckActionPolicy.WithStutter(plan, CurrentStutter(), elite, limiterAllowed, report);
        }
        string key = plan.Focus + "|" + plan.StutterFocus + "|" + string.Join(",", plan.Allowed.OrderBy(a => a)) + "|" + string.Join("|", plan.Notes);
        bool changed;
        lock (_state)
        {
            _plan = plan;
            changed = key != _lastPlanRecordKey;
            _lastPlanRecordKey = key;
        }
        if (changed)
        {
            string allowed = plan.AnyAllowed ? string.Join(", ", plan.Allowed.OrderBy(a => a)) : "keine";
            Log.Info(Src, $"Engpass „{ZenkaiBooster.Monitoring.BottleneckClassifier.Title(plan.Focus)}“" +
                          $"{(plan.FromReport ? "" : " (noch kein Bericht)")} – passende Experimente: {allowed}." +
                          (plan.Notes.Count > 0 ? " " + string.Join(" ", plan.Notes) : ""));
            if (!plan.AnyAllowed && plan.Notes.Count > 0)
            {
                AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12],
                    ZenkaiBooster.Monitoring.BottleneckClassifier.Title(plan.Focus),
                    "Keine passende Änderung für diesen Engpass.", DateTime.UtcNow, ExperimentOutcome.Skipped,
                    null, null, null, null, null, string.Join(" ", plan.Notes)));
            }
            Publish();
        }
        return plan;
    }

    /// <summary>The kernel window feeds the game-priority score and the CPU contender list only.</summary>
    private static bool NeedsKernelWindow(ActionPlan plan) =>
        plan.Allowed.Contains(CandidateKind.GamePriority) || plan.Allowed.Contains(CandidateKind.ContenderEcoQos)
        || plan.Allowed.Contains(CandidateKind.ContenderCpuSets);

    private static bool IsContenderKind(CandidateKind k) =>
        k is CandidateKind.ContenderEcoQos or CandidateKind.ContenderCpuSets or CandidateKind.ContenderMemoryPriority
            or CandidateKind.DiskContenderThrottle or CandidateKind.GpuContenderThrottle;

    private void StartCooldown(string id)
    {
        lock (_state) _cooldownUntilMs[id] = Environment.TickCount64 + (long)ActionCooldown.TotalMilliseconds;
    }

    /// <summary>
    /// Kept changes that the current bottleneck makes counterproductive (power plan under a sustained thermal/power/CPU
    /// clock limit, <see cref="BottleneckActionPolicy.ShouldRollBack"/>) are taken back at once and put on cooldown.
    /// </summary>
    private void RollBackCounterproductive()
    {
        BottleneckReport? report = CurrentReport();
        if (report == null) return;
        List<(KeptChange Kept, string Why)> victims = new();
        lock (_state)
        {
            foreach (var k in _kept)
                if (BottleneckActionPolicy.ShouldRollBack(k.Candidate.Kind, report, out string why)) victims.Add((k, why));
            foreach (var v in victims) _kept.Remove(v.Kept);
        }
        foreach (var (kept, why) in victims)
        {
            if (!Revert(kept.Candidate, kept.EntryIds))
            {
                lock (_state) _kept.Add(kept); // still journaled; retried on the next pass
                continue;
            }
            StartCooldown(kept.Candidate.Id);
            Log.Info(Src, $"„{kept.Candidate.Name}“ zurückgenommen: {why}");
            AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12], kept.Candidate.Name, kept.Candidate.Description,
                DateTime.UtcNow, ExperimentOutcome.Reverted, null, null, null, null, kept.DeltaPercent,
                "Kontraproduktiv geworden – " + why));
        }
    }

    // =====================================================================================================
    // candidates
    // =====================================================================================================
    /// <summary>
    /// Best remaining candidate among the actions the bottleneck plan allows (score + bonus for the action that targets the
    /// primary limit). Process resource sampling (1 s) runs only when a RAM/storage action is allowed.
    /// </summary>
    private async Task<Candidate?> PickCandidateAsync(GameProcessInfo game, SchedulerStats? stats, ActionPlan plan, CancellationToken token)
    {
        var list = new List<Candidate>();
        try
        {
            AddResourceCandidates(list, await SampleResourcesIfNeededAsync(game, plan, token).ConfigureAwait(false), game, plan);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn(Src, "Ressourcen-Kandidaten konnten nicht ermittelt werden", ex);
        }
        AddCpuCandidates(list, game, stats, plan);
        AddStabilizerCandidates(list, game, plan);
        return list
            .Where(c => plan.Allowed.Contains(c.Kind) && !ConflictsWithKept(c.Kind))
            .OrderByDescending(c => c.Score + BottleneckActionPolicy.FocusBonus(c.Kind, plan.Focus)
                                    + BottleneckActionPolicy.StutterBonus(c.Kind, plan.StutterFocus))
            .FirstOrDefault();
    }

    /// <summary>SMART FPS STABILIZER candidates: GPU contenders (measured per process) and the opt-in limiter.</summary>
    private void AddStabilizerCandidates(List<Candidate> list, GameProcessInfo game, ActionPlan plan)
    {
        if (_stab == null) return;
        try
        {
            if (plan.Allowed.Contains(CandidateKind.GpuContenderThrottle) && _cfg.DeprioritizeBackgroundProcesses && Allowed(GpuContenderId))
            {
                var eligible = new List<(ContenderInfo Info, string Name)>();
                foreach (var c in _stab.GpuContenders(MaxResourceContenders * 2))
                {
                    if (eligible.Count >= MaxResourceContenders) break;
                    if (c.GpuPercent is not >= GpuContenderMinPercent) continue;
                    if (!ProcessIdentity.IsSameProcess(c.Pid, c.StartTime)) continue;
                    if (_contenders.IsEligibleContender(c.Pid, game, out string name)) eligible.Add((c, name));
                }
                if (eligible.Count > 0)
                {
                    double total = eligible.Sum(e => e.Info.GpuPercent ?? 0);
                    string who = string.Join(", ", eligible.Take(4).Select(e => $"{e.Name} ({(e.Info.GpuPercent ?? 0).ToString("0", De)} % GPU)"));
                    list.Add(new Candidate(GpuContenderId, CandidateKind.GpuContenderThrottle, "GPU-Konkurrenten drosseln",
                        $"EcoQoS und niedrigere Priorität für Programme mit GPU-Last: {who}.", 2 + total / 10,
                        eligible.Select(e => (e.Info.Pid, e.Info.StartTime)).ToArray()));
                }
            }

            if (plan.Allowed.Contains(CandidateKind.SmartLimiter) && _limiterEnabled && Allowed(SmartLimiterId)
                && SafeLimiter() is { Supported: true, ExistingCapFps: null } lim)
            {
                var (fps, why) = SmartStabilizer.LimiterTarget(CurrentLongStats(), _stab.GpuUtilization, _stab.RefreshHz,
                    lim.VrrEnabled, lim.MinFps, lim.MaxFps);
                lock (_state) _limiterNote = fps is null ? why : null;
                if (fps is int f)
                    list.Add(new Candidate(SmartLimiterId, CandidateKind.SmartLimiter, $"SMART-Limiter {f} FPS",
                        $"Bildrate über {lim.Name} auf {f} FPS begrenzen ({why}) – gleichmäßigere Frametimes, keine Grafikänderung.",
                        3, NoTargets, f));
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Stabilizer-Kandidaten konnten nicht ermittelt werden", ex);
        }
    }

    private async Task<IReadOnlyList<ProcessResourceUsage>?> SampleResourcesIfNeededAsync(GameProcessInfo game, ActionPlan plan, CancellationToken token)
    {
        bool memory = plan.Allowed.Contains(CandidateKind.ContenderMemoryPriority) && Allowed(ContenderMemoryPriorityId);
        bool disk = plan.Allowed.Contains(CandidateKind.DiskContenderThrottle) && Allowed(DiskContenderThrottleId)
                    && _cfg.DeprioritizeBackgroundProcesses;
        if (memory && !_contenders.SupportsMemoryPriority)
        {
            memory = false;
            if (!_memoryPriorityUnsupportedReported)
            {
                _memoryPriorityUnsupportedReported = true;
                const string why = "RAM-Druck erkannt, aber die Speicherpriorität von Hintergrundprozessen kann in dieser Version " +
                                   "nicht geändert werden – der Engpass wird nur angezeigt.";
                Log.Info(Src, why);
                AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12], "Speicherpriorität", "Experiment übersprungen.",
                    DateTime.UtcNow, ExperimentOutcome.Skipped, null, null, null, null, null, why));
            }
        }
        if (!memory && !disk) return null;
        SetPhase("Ermittle speicher- und datenträgerintensive Prozesse (1 s) …");
        return await ProcessResourceSampler.SampleAsync(TimeSpan.FromSeconds(1), game.Pid, token).ConfigureAwait(false);
    }

    /// <summary>RAM pressure → memory priority of memory-heavy processes; storage → throttle the disk-heavy ones.</summary>
    private void AddResourceCandidates(List<Candidate> list, IReadOnlyList<ProcessResourceUsage>? usage, GameProcessInfo game, ActionPlan plan)
    {
        if (usage == null) return;

        if (plan.Allowed.Contains(CandidateKind.ContenderMemoryPriority) && _contenders.SupportsMemoryPriority && Allowed(ContenderMemoryPriorityId))
        {
            var heavy = Eligible(ProcessResourceSampler.RankByMemory(usage, MemoryContenderMinMb, MaxResourceContenders * 2), game);
            if (heavy.Count > 0)
            {
                string who = string.Join(", ", heavy.Take(4).Select(h => $"{h.Name} ({FormatMb(h.Usage.PrivateMb)})"));
                list.Add(new Candidate(ContenderMemoryPriorityId, CandidateKind.ContenderMemoryPriority, "Speicherpriorität senken",
                    $"Niedrige Speicherpriorität für: {who} – ihre Seiten werden bei RAM-Knappheit vor denen des Spiels ausgelagert.",
                    4, heavy.Select(h => (h.Usage.Pid, h.Usage.StartTime)).ToArray()));
            }
        }

        if (plan.Allowed.Contains(CandidateKind.DiskContenderThrottle) && _cfg.DeprioritizeBackgroundProcesses && Allowed(DiskContenderThrottleId))
        {
            var heavy = Eligible(ProcessResourceSampler.RankByDiskIo(usage, DiskContenderMinMbPerSec, MaxResourceContenders * 2), game);
            if (heavy.Count > 0)
            {
                string who = string.Join(", ", heavy.Take(4).Select(h => $"{h.Name} ({h.Usage.DiskMbPerSec.ToString("0.#", De)} MB/s)"));
                string how = _contenders.SupportsMemoryPriority ? "EcoQoS, niedrigere Priorität und Speicherpriorität" : "EcoQoS und niedrigere Priorität";
                list.Add(new Candidate(DiskContenderThrottleId, CandidateKind.DiskContenderThrottle, "Datenträger-Konkurrenten drosseln",
                    $"{how} für die Prozesse mit der meisten Datenträgerlast: {who}.",
                    4, heavy.Select(h => (h.Usage.Pid, h.Usage.StartTime)).ToArray()));
            }
        }
    }

    private List<(ProcessResourceUsage Usage, string Name)> Eligible(IReadOnlyList<ProcessResourceUsage> ranked, GameProcessInfo game)
    {
        var result = new List<(ProcessResourceUsage, string)>(MaxResourceContenders);
        foreach (var u in ranked)
        {
            if (result.Count >= MaxResourceContenders) break;
            if (_contenders.IsEligibleContender(u.Pid, game, out string name)) result.Add((u, name));
        }
        return result;
    }

    private static string FormatMb(double mb) =>
        mb >= 1024 ? (mb / 1024).ToString("0.0", De) + " GB" : mb.ToString("0", De) + " MB";

    private void AddCpuCandidates(List<Candidate> list, GameProcessInfo game, SchedulerStats? stats, ActionPlan plan)
    {
        try
        {
            // Battery: a high-performance plan drains the battery and the 100 % processor state only applies to AC
            // (PowerManager never touches DC values) – the experiment would measure nothing it could keep. Skipped, and
            // said so once per battery period.
            bool powerPlanWanted = plan.Allowed.Contains(CandidateKind.PowerPlan) && Allowed(PowerPlanId)
                                   && (_cfg.SwitchToHighPerformancePlan || _cfg.ForceMinProcessorState100);
            bool onBattery = CurrentPowerSource() == PowerSource.Battery;
            ReportBatterySkip(powerPlanWanted && onBattery);

            if (powerPlanWanted && !onBattery
                && PowerManager.IsActivePlanHighPerformance() == false
                && _power.PlannedActions() is { Any: true } powerActions)
            {
                // Name and text follow what PowerManager.Apply will actually do – e.g. no "Höchstleistung" on systems that
                // only ship "Balanced" (then only the processor states of the active plan change).
                string what = powerActions.SwitchScheme
                    ? _cfg.ForceMinProcessorState100
                        ? "Wechsel auf „Höchstleistung“, minimaler/maximaler Prozessorzustand 100 % (nur Netzbetrieb)."
                        : "Wechsel auf den Energiesparplan „Höchstleistung“."
                    : "Minimaler/maximaler Prozessorzustand des aktiven Energiesparplans auf 100 % (nur Netzbetrieb).";
                list.Add(new Candidate(PowerPlanId, CandidateKind.PowerPlan,
                    powerActions.SwitchScheme ? "Energiesparplan Höchstleistung" : "Prozessorzustand 100 %",
                    what, 5, NoTargets));
            }

            if (plan.Allowed.Contains(CandidateKind.GamePriority) && Allowed(GamePriorityId) && _cpu.NeedsGamePriority(game))
            {
                double score = 3;
                if (stats is { Available: true })
                {
                    score += Math.Min(3, stats.GameInvoluntaryPreemptionsPerSec / 100.0);
                    if (stats.ReadyLatencyP99Us > 500) score += 1;
                }
                list.Add(new Candidate(GamePriorityId, CandidateKind.GamePriority, "Spielpriorität",
                    $"Prozesspriorität von {game.Name} auf „{PriorityText(_cfg.GamePriority)}“.", score, NoTargets));
            }

            if (plan.Allowed.Contains(CandidateKind.GameQos) && Allowed(GameQosId) && _cpu.NeedsGameQos(game, out bool ecoQos))
            {
                list.Add(new Candidate(GameQosId, CandidateKind.GameQos, "Hohe QoS für das Spiel",
                    "Energiedrosselung (EcoQoS) für den Spielprozess und alle Spiel-Threads abgeschaltet.", ecoQos ? 6 : 2, NoTargets));
            }

            // Contender actions are gated by the configuration: DeprioritizeBackgroundProcesses → EcoQoS + lower priority,
            // UseCpuSetsForBackground → CPU-set confinement. A disabled action is never tried.
            bool ecoQosEnabled = plan.Allowed.Contains(CandidateKind.ContenderEcoQos) && _cfg.DeprioritizeBackgroundProcesses && Allowed(ContenderEcoQosId);
            bool cpuSetsEnabled = plan.Allowed.Contains(CandidateKind.ContenderCpuSets) && _cfg.UseCpuSetsForBackground && Allowed(ContenderCpuSetsId);
            if (ecoQosEnabled || cpuSetsEnabled)
            {
                // Source: the kernel scheduler window (CPU time actually taken from the game's hot threads). Without one
                // (kernel ETW unavailable), the CPU load of the configured background processes (BackgroundProcessesToDeprioritize)
                // – the A/B/A frame measurement then decides whether throttling them helps.
                bool fromKernel = stats is { Available: true };
                IReadOnlyList<ContentionSample> samples = fromKernel ? stats!.TopContenders : _bg.SampleConfiguredBackgroundLoad(game);

                var eligible = new List<(ContentionSample Sample, string Name, long Start)>();
                foreach (var s in samples)
                {
                    if (!_bg.IsEligibleContender(s.Pid, game, out string name)) continue;
                    long start = ProcessIdentity.GetStartTime(s.Pid);
                    if (start != 0) eligible.Add((s, name, start));
                }
                double share = eligible.Sum(e => e.Sample.SharePercent);
                // Contender actions only pay off when other processes really take CPU time from the game's hot threads
                // and interrupts/DPCs (which no process setting can move) are not the larger cause.
                bool dpcDominant = fromKernel && stats!.DpcIsrPercentMaxCpu > share;
                if (eligible.Count > 0 && share >= ContenderMinSharePercent && !dpcDominant)
                {
                    var targets = eligible.Select(e => (e.Sample.Pid, e.Start)).ToArray();
                    string unit = fromKernel ? "ms/s" : "ms/s CPU";
                    string who = string.Join(", ", eligible.Take(4).Select(e =>
                        $"{e.Name} ({e.Sample.StolenMsPerSec.ToString("0.#", De)} {unit})"));
                    if (!fromKernel) who = "konfigurierte Hintergrundprozesse mit CPU-Last – " + who;
                    if (ecoQosEnabled)
                    {
                        list.Add(new Candidate(ContenderEcoQosId, CandidateKind.ContenderEcoQos, "Konkurrenten drosseln",
                            BackgroundManager.EcoQosSupported
                                ? $"EcoQoS und niedrigere Priorität für: {who}."
                                : $"Niedrigere Priorität für: {who} (EcoQoS ist auf diesem Windows nicht verfügbar).",
                            2 + share / 2, targets));
                    }
                    if (cpuSetsEnabled)
                    {
                        // Topology decides where contenders go (E-cores, the smaller-L3 CCD, the last CCD or the last N
                        // logical processors). Below 4 logical processors there is no split that leaves the game enough room.
                        BackgroundCpuSetPlan? cpuPlan = _bg.ConfinementPlan;
                        if (cpuPlan != null && _cpu.Topology.LogicalProcessors >= 4)
                        {
                            list.Add(new Candidate(ContenderCpuSetsId, CandidateKind.ContenderCpuSets, "Konkurrenten auslagern",
                                $"{who} – begrenzt auf {cpuPlan.Description}.", 1 + share / 3, targets));
                        }
                        else
                        {
                            lock (_state) _notApplicable.Add(ContenderCpuSetsId);
                            if (!_cpuSetSplitReported)
                            {
                                _cpuSetSplitReported = true;
                                Log.Info(Src, $"CPU-Sets-Experiment übersprungen: Die Prozessortopologie ({_cpu.Topology.LogicalProcessors} " +
                                              "logische Prozessoren) erlaubt keine sinnvolle Aufteilung zwischen Spiel und Hintergrund.");
                            }
                        }
                    }
                }
            }

            AddEliteCandidates(list, game, stats, plan, onBattery);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Kandidatenauswahl fehlgeschlagen", ex);
        }
    }

    // =====================================================================================================
    // ELITE SYSTEM MODE candidates (only while the user activated the mode; each one A/B/A-tested like all others)
    // =====================================================================================================
    public const string EliteGpuPriorityId = ZenkaiBooster.Elite.EliteSystemMode.GpuPriorityId;
    public const string EliteCorePartitionId = ZenkaiBooster.Elite.EliteSystemMode.CorePartitionId;
    public const string EliteCpuPowerId = ZenkaiBooster.Elite.EliteSystemMode.CpuPowerId;

    private static bool IsEliteKind(CandidateKind k) =>
        k is CandidateKind.EliteGpuPriority or CandidateKind.EliteCorePartition or CandidateKind.EliteCpuPower;

    private void AddEliteCandidates(List<Candidate> list, GameProcessInfo game, SchedulerStats? stats, ActionPlan plan, bool onBattery)
    {
        if (_elite is not { Active: true }) return;

        if (plan.Allowed.Contains(CandidateKind.EliteGpuPriority) && Allowed(EliteGpuPriorityId) && _elite.NeedsGpuPriority(game))
        {
            list.Add(new Candidate(EliteGpuPriorityId, CandidateKind.EliteGpuPriority, "ELITE: GPU-Scheduling-Priorität",
                $"GPU-Scheduling-Prioritätsklasse von {game.Name} auf „Hoch“ (D3DKMT).", plan.Focus == LimitKind.Gpu ? 5 : 3, NoTargets));
        }

        if (plan.Allowed.Contains(CandidateKind.EliteCorePartition) && Allowed(EliteCorePartitionId) && _elite.CorePlan is { } core)
        {
            double score = 3;
            if (stats is { Available: true })
            {
                score += Math.Min(3, stats.GameInvoluntaryPreemptionsPerSec / 100.0);
                if (stats.DpcIsrPercentMaxCpu > 5) score += 1;
            }
            list.Add(new Candidate(EliteCorePartitionId, CandidateKind.EliteCorePartition, "ELITE: Kern-Aufteilung",
                core.Description + ".", score, NoTargets));
        }

        if (plan.Allowed.Contains(CandidateKind.EliteCpuPower) && Allowed(EliteCpuPowerId) && !onBattery)
        {
            var changes = _elite.PlannedPowerChanges();
            if (changes.Count > 0)
                list.Add(new Candidate(EliteCpuPowerId, CandidateKind.EliteCpuPower, "ELITE: Prozessor-Energieverwaltung",
                    string.Join("; ", changes.Select(c => $"{c.Name}: {c.Why}")) + " (nur Netzbetrieb).", 4, NoTargets));
            else
                lock (_state) _notApplicable.Add(EliteCpuPowerId);
        }
    }

    /// <summary>
    /// Takes back every kept Elite change (Elite mode switched off by the user or by the emergency stop). Entries that
    /// cannot be restored right now stay journaled and are restored at session end at the latest. Returns the number of
    /// changes reverted.
    /// </summary>
    public int RevertElite(string why)
    {
        List<KeptChange> elite;
        lock (_state)
        {
            elite = _kept.Where(k => IsEliteKind(k.Candidate.Kind)).ToList();
            foreach (var k in elite) _kept.Remove(k);
        }
        int n = 0;
        foreach (var kept in elite)
        {
            if (Revert(kept.Candidate, kept.EntryIds)) n++;
            AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12], kept.Candidate.Name, kept.Candidate.Description,
                DateTime.UtcNow, ExperimentOutcome.Reverted, null, null, null, null, kept.DeltaPercent, why));
        }
        // Elite entries of a running experiment are reverted by that experiment (Apply refuses while inactive).
        Interlocked.Increment(ref _changeEpoch); // Elite off (also emergency stop) changes the system state of any running window
        Publish();
        return n;
    }

    private bool Allowed(string id)
    {
        lock (_state)
        {
            if (_notApplicable.Contains(id)) return false;
            if (_attempts.TryGetValue(id, out int n) && n >= MaxAttemptsPerCandidate) return false;
            if (_cooldownUntilMs.TryGetValue(id, out long until) && Environment.TickCount64 < until) return false;
            return !_kept.Any(k => k.Candidate.Id == id);
        }
    }

    private void CountAttempt(string id)
    {
        lock (_state) _attempts[id] = (_attempts.TryGetValue(id, out int n) ? n : 0) + 1;
    }

    // =====================================================================================================
    // power source (laptops)
    // =====================================================================================================
    private static PowerSource CurrentPowerSource()
    {
        try { return HardwareDetector.ReadPowerSource().Source; }
        catch { return PowerSource.Unknown; }
    }

    /// <summary>German reason when the power source changed since <paramref name="start"/> (unknown on either side = no change).</summary>
    private static string? PowerChangedText(PowerSource start)
    {
        PowerSource now = CurrentPowerSource();
        if (start == PowerSource.Unknown || now == PowerSource.Unknown || now == start) return null;
        return now == PowerSource.Battery
            ? "Netzteil wurde während der Messung getrennt (Akkubetrieb) – Messungen nicht vergleichbar."
            : "Netzteil wurde während der Messung angeschlossen – Messungen nicht vergleichbar.";
    }

    /// <summary>One "skipped" entry per battery period for the power-plan experiment; reset when AC returns.</summary>
    private void ReportBatterySkip(bool skippedNow)
    {
        bool add;
        lock (_state)
        {
            add = skippedNow && !_batterySkipReported;
            _batterySkipReported = skippedNow;
        }
        if (!add) return;
        const string why = "Akkubetrieb: Energiesparplan und Prozessorzustand werden nicht verändert – ein Höchstleistungsplan " +
                           "entlädt den Akku schnell, und der Prozessorzustand 100 % gilt nur im Netzbetrieb. Nach dem Anschließen " +
                           "des Netzteils wird das Experiment wieder angeboten.";
        Log.Info(Src, why);
        AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12], "Energiesparplan", "Experiment im Akkubetrieb übersprungen.",
            DateTime.UtcNow, ExperimentOutcome.Skipped, null, null, null, null, null, why));
    }

    /// <summary>
    /// A kept power-plan change (scheme switch also changes battery behaviour) is taken back as soon as the PC runs on
    /// battery. Entries that cannot be restored right now stay journaled and tracked; retried on the next loop pass.
    /// </summary>
    private void RevertPowerPlanOnBattery()
    {
        KeptChange? kept;
        lock (_state) kept = _kept.FirstOrDefault(k => k.Candidate.Kind is CandidateKind.PowerPlan or CandidateKind.EliteCpuPower);
        if (kept == null || CurrentPowerSource() != PowerSource.Battery) return;

        lock (_state) _kept.Remove(kept);
        if (!Revert(kept.Candidate, kept.EntryIds))
        {
            lock (_state) _kept.Add(kept);
            return;
        }
        const string why = "Netzteil getrennt (Akkubetrieb) – Änderung am Energiesparplan zurückgenommen.";
        Log.Info(Src, why);
        AddRecord(new ExperimentRecord(Guid.NewGuid().ToString("N")[..12], kept.Candidate.Name, kept.Candidate.Description,
            DateTime.UtcNow, ExperimentOutcome.Reverted, null, null, null, null, kept.DeltaPercent, why));
    }

    private (bool Ok, IReadOnlyList<string> EntryIds) Apply(Candidate c, GameProcessInfo game)
    {
        if (_stopping) return (false, Array.Empty<string>());
        try
        {
            IReadOnlyList<string> ids;
            bool ok;
            switch (c.Kind)
            {
                case CandidateKind.PowerPlan:
                    ok = _power.Apply(_journal, out ids);
                    break;
                case CandidateKind.GamePriority:
                    ok = _cpu.ApplyGamePriority(game, _journal, out ids);
                    break;
                case CandidateKind.GameQos:
                    ok = _cpu.ApplyGameQos(game, _journal, out ids);
                    break;
                case CandidateKind.ContenderEcoQos:
                    // BackgroundManager itself refuses when DeprioritizeBackgroundProcesses is off (and PickCandidate never offers it).
                    ok = _bg.ApplyEcoQos(LiveTargets(c), game, _journal, out ids) > 0;
                    break;
                case CandidateKind.ContenderCpuSets:
                    // BackgroundManager itself refuses when UseCpuSetsForBackground is off (and PickCandidate never offers it).
                    ok = _bg.ConfineProcesses(LiveTargets(c), game, _journal, out ids) > 0;
                    break;
                case CandidateKind.ContenderMemoryPriority:
                    ok = _contenders.LowerMemoryPriority(LiveTargets(c), game, _journal, out ids) > 0;
                    break;
                // ELITE: refused as soon as the mode is off (the implementations check Active themselves as well).
                case CandidateKind.EliteGpuPriority when _elite is { Active: true }:
                    ok = _elite.ApplyGpuPriority(game, _journal, out ids);
                    break;
                case CandidateKind.EliteCorePartition when _elite is { Active: true }:
                    ok = _elite.ApplyCorePartition(game, _journal, out ids);
                    break;
                case CandidateKind.EliteCpuPower when _elite is { Active: true }:
                    ok = _elite.ApplyCpuPower(_journal, out ids);
                    break;
                case CandidateKind.GpuContenderThrottle:
                    ok = _contenders.ApplyEcoQos(LiveTargets(c), game, _journal, out ids) > 0;
                    break;
                case CandidateKind.SmartLimiter when _limiterEnabled && _stabilizerEnabled && c.LimiterFps is int capFps:
                {
                    var lim = SafeLimiter();
                    if (lim is not { Supported: true, ExistingCapFps: null }) return (false, Array.Empty<string>());
                    ok = lim.Apply(capFps, _journal, out ids);
                    break;
                }
                case CandidateKind.DiskContenderThrottle:
                {
                    int[] live = LiveTargets(c);
                    var all = new List<string>();
                    int n = _contenders.ApplyEcoQos(live, game, _journal, out var ecoIds);
                    all.AddRange(ecoIds);
                    if (_contenders.SupportsMemoryPriority && !_stopping)
                    {
                        n += _contenders.LowerMemoryPriority(live, game, _journal, out var memIds);
                        all.AddRange(memIds);
                    }
                    ids = all;
                    ok = n > 0;
                    break;
                }
                default:
                    return (false, Array.Empty<string>());
            }
            // Contender actions: "nothing changed" means the processes are gone/protected → not applicable, not an error.
            if (ids.Count == 0 && IsContenderKind(c.Kind)) ok = true;
            return (ok, ids);
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"„{c.Name}“ konnte nicht angewendet werden", ex);
            return (false, Array.Empty<string>());
        }
    }

    /// <summary>Pids of the candidate's contender processes that are still the measured instances (pid not recycled).</summary>
    private static int[] LiveTargets(Candidate c) =>
        c.Targets.Where(t => ProcessIdentity.IsSameProcess(t.Pid, t.StartTime)).Select(t => t.Pid).ToArray();

    /// <summary>Restores exactly the given entries. True when everything was reverted.</summary>
    private bool Revert(Candidate c, IReadOnlyCollection<string> entryIds)
    {
        try
        {
            var ids = new List<string>(entryIds);
            if (c.Kind == CandidateKind.GameQos)
            {
                // Threads tagged later by RefreshGameThreads share one journal entry – include it and stop tagging first.
                string? threadEntry = _cpu.StopGameThreadTagging();
                if (threadEntry != null && !ids.Contains(threadEntry)) ids.Add(threadEntry);
            }
            if (ids.Count == 0) return true;
            RestoreReport report = RestoreCoordinator.RestoreEntries(_journal, _handlers, ids);
            if (report.Failed > 0)
            {
                Log.Warn(Src, $"„{c.Name}“: {report.Failed} Änderung(en) konnten nicht sofort zurückgenommen werden (bleiben im Journal).");
                return false;
            }
            Log.Info(Src, $"„{c.Name}“ zurückgenommen ({report.Restored} Änderung(en)).");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"„{c.Name}“ konnte nicht zurückgenommen werden", ex);
            return false;
        }
    }

    // =====================================================================================================
    // measurement & waiting
    // =====================================================================================================
    private async Task<MeasurementWindow> MeasureAsync(int seconds, string label, bool kernelMode, GameProcessInfo game, CancellationToken token)
    {
        // Alt-Tab right before the window: wait for the game to return, then let it settle again (the first frames after
        // regaining focus are often slower or faster – menus, re-created swap chain) instead of measuring them.
        await RefocusAsync(game, label, token).ConfigureAwait(false);

        bool foreground = true;
        int half = seconds / 2;
        FrameStats? firstHalf = null;
        var captures = new List<Task<SchedulerStats>>(2);
        for (int i = 1; i <= seconds; i++)
        {
            // Fallback objective only: two 3-s kernel windows inside a long phase, one inside a short phase.
            if (kernelMode && (i == 2 || (seconds >= 12 && i == seconds - 5)))
                captures.Add(_kernel.CaptureAsync(KernelSchedulerMonitor.DefaultWindow, token));
            SetPhase($"{label} ({i}/{seconds} s)");
            // Focus is checked four times per second so even a short Alt-Tab invalidates the window.
            for (int q = 0; q < 4; q++)
            {
                await Task.Delay(250, token).ConfigureAwait(false);
                if (!IsForeground(game)) foreground = false;
            }
            Housekeeping(game);
            if (!kernelMode && i == half) firstHalf = SafeFrameStats(TimeSpan.FromSeconds(half));
        }

        FrameStats? f = kernelMode ? null : SafeFrameStats(TimeSpan.FromSeconds(seconds));
        FrameStats? secondHalf = kernelMode || half <= 0 ? null : SafeFrameStats(TimeSpan.FromSeconds(seconds - half));
        bool capped = f != null && ExperimentDecision.LooksFrameCapped(f.RecentFrameTimesMs);
        double? coverage = null;
        if (f != null && f.SampleCount > 0 && f.AvgFrameTimeMs > 0)
        {
            coverage = Math.Min(1.0, f.AvgFrameTimeMs * f.SampleCount / (seconds * 1000.0));
        }

        double? p99 = null, pre = null;
        if (captures.Count > 0)
        {
            SchedulerStats[] results = await Task.WhenAll(captures).ConfigureAwait(false);
            var ok = results.Where(r => r.Available && r.GameContextSwitchesPerSec > 0 && r.ReadyLatencyP99Us > 0).ToList();
            if (ok.Count > 0)
            {
                p99 = ok.Average(r => r.ReadyLatencyP99Us);
                pre = ok.Average(r => r.GameInvoluntaryPreemptionsPerSec);
                lock (_state) _lastStats = ok[^1];
            }
        }

        return new MeasurementWindow(seconds, foreground, f?.SampleCount ?? 0, f?.Fps, f?.OnePercentLowFps,
            f?.MaxFrameTimeMs, coverage, p99, pre, firstHalf?.Fps, secondHalf?.Fps, capped)
        {
            // Stability metrics (SMART FPS STABILIZER) and the hitch share: real stutter is measured instead of
            // invalidating the window; only hitch-dominated windows (loading) are rejected.
            SpikeCount = f?.SpikeCount,
            JitterMs = f is { JitterMs: > 0 } ? f.JitterMs : null,
            P99FrameMs = f is { P99FrameTimeMs: > 0 } ? f.P99FrameTimeMs : null,
            HitchTimeMs = f?.HitchTimeMs
        };
    }

    /// <summary>Max. wait for the game to come back to the foreground before a measurement window.</summary>
    private const int RefocusMaxSeconds = 60;

    /// <summary>
    /// When the game is not in the foreground, waits (up to <see cref="RefocusMaxSeconds"/>) until it is, then settles for
    /// <see cref="SettleSeconds"/>. If it does not return, the following window is marked as not in the foreground (invalid).
    /// </summary>
    private async Task RefocusAsync(GameProcessInfo game, string label, CancellationToken token)
    {
        if (IsForeground(game)) return;
        for (int s = 1; s <= RefocusMaxSeconds && !token.IsCancellationRequested && !_stopping; s++)
        {
            SetPhase($"{label}: pausiert – nanos world ist nicht im Vordergrund ({s}/{RefocusMaxSeconds} s)");
            await Task.Delay(1000, token).ConfigureAwait(false);
            Housekeeping(game);
            if (IsForeground(game))
            {
                await SettleAsync($"{label}: Spiel wieder im Vordergrund, Einschwingen", game, token).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task<SchedulerStats?> AnalyzeAsync(string phase, CancellationToken token)
    {
        SetPhase(phase);
        SchedulerStats stats = await _kernel.CaptureAsync(KernelSchedulerMonitor.DefaultWindow, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        lock (_state) _lastStats = stats;
        _lastKernelCaptureMs = Environment.TickCount64;
        ForwardKernelWindow(stats, spikeTriggered: false);
        Publish();
        if (!stats.Available) Log.Debug(Src, "Kernel-Fenster nicht verfügbar: " + stats.Error);
        return stats.Available ? stats : null;
    }

    private async Task SettleAsync(string label, GameProcessInfo game, CancellationToken token)
    {
        for (int i = 1; i <= SettleSeconds; i++)
        {
            SetPhase($"{label} ({i}/{SettleSeconds} s)");
            await Task.Delay(1000, token).ConfigureAwait(false);
            Housekeeping(game);
        }
    }

    private async Task PauseAsync(GameProcessInfo game, TimeSpan pause, string label, CancellationToken token)
    {
        int total = (int)pause.TotalSeconds;
        for (int i = 1; i <= total && !token.IsCancellationRequested && !_stopping; i++)
        {
            SetPhase($"{label} ({i}/{total} s)");
            await Task.Delay(1000, token).ConfigureAwait(false);
            Housekeeping(game);
            GuardKeptChanges();
            await MaybeSpikeCaptureAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits up to <see cref="IdleInterval"/>; returns early when a kept change is due or the primary limit changed (the new
    /// bottleneck may allow other actions).
    /// </summary>
    private async Task IdleAsync(GameProcessInfo game, CancellationToken token, ActionPlan plan)
    {
        int total = (int)IdleInterval.TotalSeconds;
        string title = ZenkaiBooster.Monitoring.BottleneckClassifier.Title(plan.Focus);
        for (int s = total; s > 0 && !token.IsCancellationRequested && !_stopping; s--)
        {
            int kept;
            lock (_state) kept = _kept.Count;
            string active = kept > 0 ? $"{kept} Optimierung(en) aktiv" : "keine Änderung aktiv";
            SetPhase(!plan.AnyAllowed
                ? $"Engpass „{title}“ – keine passende CPU-/System-Änderung, {active}, Überwachung (nächste Prüfung in {s} s)"
                : kept > 0
                    ? $"Alle passenden Kandidaten geprüft – {active}, Überwachung (nächste Analyse in {s} s)"
                    : $"Alle passenden Kandidaten geprüft – keine Änderung brachte messbaren Vorteil, Überwachung (nächste Analyse in {s} s)");
            await Task.Delay(1000, token).ConfigureAwait(false);
            Housekeeping(game);
            GuardKeptChanges();
            if (NextDueKept() != null) return;
            await MaybeSpikeCaptureAsync(token).ConfigureAwait(false);
            // stutter appeared/changed cause → the plan may now allow other actions
            if (_stabilizerEnabled && CurrentStutter() is { Active: true } st && st.Cause != plan.StutterFocus
                && st.Cause != StutterCause.None && StutterAnalyzer.IsFixableBySystem(st.Cause)) return;
            if (plan.FromReport && CurrentFocus() is var f && f != LimitKind.Unknown && f != plan.Focus) return;
        }
    }

    /// <summary>Waits until the game is in the foreground and a measurement source delivers data. False = stop.</summary>
    private async Task<bool> WaitForGameReadyAsync(GameProcessInfo game, bool kernelOk, CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_stopping)
        {
            if (!IsAlive(game)) return false;
            bool fg = IsForeground(game);
            bool data = HasFrameData() || kernelOk;
            if (fg && data) return true;
            SetPhase(!fg
                ? "Warte, bis nanos world im Vordergrund ist …"
                : "Warte auf Messdaten (Frame-Messung) …");
            await Task.Delay(1000, token).ConfigureAwait(false);
            Housekeeping(game);
        }
        return false;
    }

    /// <summary>Per-second chores while waiting: High-QoS for new game threads (only active while game-qos is applied).</summary>
    private void Housekeeping(GameProcessInfo game)
    {
        long now = Environment.TickCount64;
        if (now - _lastThreadRefreshMs < (long)ThreadRefreshInterval.TotalMilliseconds) return;
        _lastThreadRefreshMs = now;
        if (_stopping) return;
        try
        {
            int n = _cpu.RefreshGameThreads(game);
            if (n > 0) Log.Info(Src, $"{n} neue Spiel-Thread(s) auf hohe QoS gesetzt.");
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Aktualisierung der Spiel-Threads fehlgeschlagen: " + ex.Message);
        }
    }

    private bool HasFrameData()
    {
        FrameStats? f = SafeFrameStats(TimeSpan.FromSeconds(2));
        return f is { SampleCount: > 1, Fps: > 0 };
    }

    private FrameStats? SafeFrameStats(TimeSpan window)
    {
        try { return _frameStats(window); }
        catch (Exception ex)
        {
            Log.Debug(Src, "Frame-Statistik nicht verfügbar: " + ex.Message);
            return null;
        }
    }

    private static bool IsForeground(GameProcessInfo game) => AdaptiveNative.ForegroundProcessId() == game.Pid;

    private static bool IsAlive(GameProcessInfo game)
    {
        if (game.StartTime != 0) return ProcessIdentity.IsSameProcess(game.Pid, game.StartTime);
        try
        {
            using var p = Process.GetProcessById(game.Pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    // =====================================================================================================
    // status
    // =====================================================================================================
    private void AddRecord(ExperimentRecord r)
    {
        lock (_state)
        {
            _experiments.Add(r);
            if (_experiments.Count > MaxHistory) _experiments.RemoveRange(0, _experiments.Count - MaxHistory);
        }
        Publish();
    }

    private void UpdateRecord(string id, ExperimentOutcome outcome, double? trialFps, double? delta, string verdict)
    {
        lock (_state)
        {
            int i = _experiments.FindIndex(e => e.Id == id);
            if (i >= 0) _experiments[i] = _experiments[i] with { Outcome = outcome, TrialFps = trialFps ?? _experiments[i].TrialFps, DeltaPercent = delta, Verdict = verdict };
        }
        Log.Info(Src, $"Experiment {id}: {outcome} – {verdict}");
        Publish();
    }

    private void FinishRecord(string id, ExperimentOutcome outcome, MeasurementWindow baseline, MeasurementWindow? trial, double? delta, string verdict)
    {
        lock (_state)
        {
            int i = _experiments.FindIndex(e => e.Id == id);
            if (i >= 0)
            {
                _experiments[i] = _experiments[i] with
                {
                    Outcome = outcome,
                    BaselineFps = baseline.MeanFps,
                    BaselineLow1Fps = baseline.Low1Fps,
                    TrialFps = trial?.MeanFps,
                    TrialLow1Fps = trial?.Low1Fps,
                    DeltaPercent = delta,
                    Verdict = verdict
                };
            }
        }
        Publish();
    }

    private static string DescribeKept(KeptChange k)
    {
        string delta = k.DeltaPercent is { } d ? $" ({(d >= 0 ? "+" : "−")}{Math.Abs(d).ToString("0.0", De)} %)" : "";
        return k.Candidate.Name + delta + ": " + k.Candidate.Description;
    }

    private void SetPhase(string phase)
    {
        lock (_state)
        {
            if (_phase == phase) return;
            _phase = phase;
        }
        Publish();
    }

    /// <summary>
    /// Raises StatusChanged at most once per second; a change inside the interval is sent at its end (latest state).
    /// The snapshot is taken and raised under <see cref="_publishLock"/>, so the engine thread and the timer callback can
    /// never deliver an older snapshot after a newer one (the only subscriber, BoostSession, just enqueues it).
    /// </summary>
    private void Publish()
    {
        if (StatusChanged == null || _disposed) return;
        lock (_publishLock)
        {
            if (_disposed) return;
            long now = Environment.TickCount64;
            long due = _lastPublishMs + PublishIntervalMs;
            if (now < due)
            {
                if (!_publishScheduled)
                {
                    _publishScheduled = true;
                    try { _publishTimer.Change(due - now, Timeout.Infinite); }
                    catch (ObjectDisposedException) { _publishScheduled = false; }
                }
                return;
            }
            _lastPublishMs = now;
            Raise(GetStatus());
        }
    }

    private void PublishScheduled()
    {
        lock (_publishLock)
        {
            _publishScheduled = false;
            if (_disposed) return;
            long now = Environment.TickCount64;
            long due = _lastPublishMs + PublishIntervalMs;
            if (due - now > 50)
            {
                // An immediate publish happened after this timer was armed → keep the ≤ 1 Hz limit, send at the new due time.
                _publishScheduled = true;
                try { _publishTimer.Change(due - now, Timeout.Infinite); }
                catch (ObjectDisposedException) { _publishScheduled = false; }
                return;
            }
            _lastPublishMs = now;
            Raise(GetStatus());
        }
    }

    private void Raise(AdaptiveCoreStatus status)
    {
        try { StatusChanged?.Invoke(status); }
        catch (Exception ex) { Log.Warn(Src, "Status-Handler hat eine Ausnahme ausgelöst", ex); }
    }

    private static string PriorityText(string p) => p switch
    {
        "High" => "Hoch",
        "AboveNormal" => "Höher als normal",
        _ => p
    };

    public void Dispose()
    {
        if (_disposed) return;
        BeginStop();
        _disposed = true;
        lock (_publishLock)
        {
            try { _publishTimer.Dispose(); } catch { /* ignore */ }
        }
        try { _stopCts.Dispose(); } catch { /* ignore */ }
    }
}
