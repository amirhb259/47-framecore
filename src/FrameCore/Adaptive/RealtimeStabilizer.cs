using System.Globalization;
using FrameCore.Core;

namespace FrameCore.Adaptive;

/// <summary>Kind of disturbance the realtime layer can act on (each has a safe, journaled, reversible counter-measure).</summary>
public enum RealtimeCause
{
    /// <summary>Sudden CPU load of one background process → EcoQoS + one priority step lower.</summary>
    Cpu,
    /// <summary>Disk latency/busy caused by one process' I/O → one priority step lower + memory priority low.</summary>
    Disk,
    /// <summary>Hard page faults while one process grows its memory → memory priority low.</summary>
    Memory,
    /// <summary>Another process uses the busy GPU → its GPU scheduling priority class Normal → Below normal (D3DKMT).</summary>
    Gpu
}

/// <summary>What the monitoring loop measured in one tick (every value may be null when the sensor is missing).</summary>
/// <param name="Tick">Frame statistics of this tick only.</param>
/// <param name="Short">Last <see cref="RealtimeStabilizer.ShortWindow"/> (recent pacing).</param>
/// <param name="Recent">Last <see cref="RealtimeStabilizer.ReferenceWindow"/>.</param>
/// <param name="Window">Live frame statistics for a window ending at the moment of the call (confirmation, verification).</param>
public sealed record RealtimeSignals(
    DateTime Time,
    bool GameAlive,
    bool GameForeground,
    GameProcessInfo? Game,
    FrameStats? Tick,
    FrameStats? Short,
    FrameStats? Recent,
    Func<TimeSpan, FrameStats?> Window,
    double? TotalCpuPercent,
    double? BackgroundCpuPercent,
    double? DiskLatencyMs,
    double? DiskBusyPercent,
    double? HardFaultsPerSec,
    double? DpcIsrPercent,
    double? VramPercent)
{
    /// <summary>Read rate of the game itself (asset streaming) – evidence for game-internal stutter.</summary>
    public double? GameReadMbPerSec { get; init; }
    /// <summary>3D utilization of the GPU that renders the game.</summary>
    public double? GpuUtilizationPercent { get; init; }
    /// <summary>Background programs with CPU load (contender monitor, 5–30 s average) – used for session learning.</summary>
    public IReadOnlyList<ContenderInfo>? CpuContenders { get; init; }
    /// <summary>Background programs using the GPU (contender monitor) – null while per-process GPU sampling is off.</summary>
    public IReadOnlyList<ContenderInfo>? GpuContenders { get; init; }
    /// <summary>Driver with the most DPC/ISR time in the latest kernel window (diagnosis only).</summary>
    public string? TopDpcDriver { get; init; }
}

/// <summary>Cumulative counters of one process instance (pid + start time) at one moment.</summary>
public readonly record struct ProcessCounters(int Pid, long Start, string Name, long Cpu100ns, ulong IoBytes, double PrivateMb);

/// <summary>Cheap process snapshot (only taken while a disturbance is being confirmed or an action verified).</summary>
public interface IRealtimeProbe
{
    IReadOnlyList<ProcessCounters> Snapshot(int excludePid);

    /// <summary>Cumulative system idle and total (kernel + user) time in 100-ns units (GetSystemTimes); null if unknown.</summary>
    (long Idle, long Total)? SystemTimes() => null;
}

/// <summary>The journaled, reversible actions (implemented on top of the background manager in the boost session).</summary>
public interface IRealtimeActuator
{
    /// <summary>Same eligibility rules as every other contender action (not the game, not protected/never-touch, own session).</summary>
    bool IsEligible(int pid, GameProcessInfo game, out string name);

    /// <summary>True when the journal already holds a change for this process instance (engine, ELITE, earlier action).</summary>
    bool HasPendingChanges(int pid, long start);

    /// <summary>Applies the counter-measure for <paramref name="cause"/>; returns the action id or null when nothing changed.</summary>
    string? Apply(RealtimeCause cause, int pid, GameProcessInfo game);

    /// <summary>Reverts exactly the changes filed under <paramref name="actionId"/>.</summary>
    void Revert(string actionId);

    /// <summary>The system state changed outside the A/B/A protocol – a running experiment must not compare across it.</summary>
    void OnSystemStateChanged();
}

/// <summary>Session counters of the realtime layer (dashboard/log).</summary>
public sealed record RealtimeStatus(int Applied, int Kept, int Reverted, int Skipped, double? LastReactionMs, double? MedianReactionMs,
    string? Verifying)
{
    /// <summary>Actions applied preventively on the strength of an earlier confirmation in this session.</summary>
    public int Preventive { get; init; }
    /// <summary>Disturbances with a measured outside cause (culprit or pressure signal).</summary>
    public int ExternalEvents { get; init; }
    /// <summary>Disturbances without any outside signal – inside the game (shader compilation, streaming).</summary>
    public int InternalEvents { get; init; }
    /// <summary>Actions decided on the event path (spike events, no wait for the next tick).</summary>
    public int EventReactions { get; init; }
}

/// <summary>
/// ELITE REALTIME STABILIZER – the fast layer of the SMART FPS STABILIZER. Two entry points share one state behind a lock:
/// <see cref="Tick"/> (monitoring loop, normally 1 Hz) and <see cref="OnSpike"/> (frame-time spike events straight from the
/// DXGI ETW stream, so a burst is handled without waiting for the next tick). It reacts only to a <b>clearly attributable,
/// external</b> disturbance:
/// <list type="number">
/// <item><b>Detect</b> – a spike cluster (≥ <see cref="ClusterSpikes"/> spikes within 5 s) or a frame-pacing degradation
/// against the frozen calm reference (P99 of the last 3 s ≥ 1.3× and ≥ 3 ms above the P99 measured while the game ran
/// smoothly). Loading pauses (frames ≥ 1 s never reach the buffer, &lt; 5 frames per tick) and the game in the background
/// never count.</item>
/// <item><b>Confirm</b> – two process snapshots ≥ <see cref="FastConfirmDelay"/> (event path) or one tick (tick path) apart
/// with the disturbance still present. Exactly one process must be clearly ahead (≥ 1.5× the next): CPU (≥ 1 core, the
/// load is new – process younger than 60 s or ≥ 3× its lifetime average – and the system busy), disk I/O, memory growth with
/// hard faults, or GPU use while the GPU is saturated. Several possible culprits → nothing.</item>
/// <item><b>Classify</b> – no outside signal and no culprit → the stutter is game-internal (shader compilation, streaming
/// when the game itself reads heavily); counted and explained, never "treated". DPC/ISR load or nearly full VRAM →
/// diagnosis only (driver name, largest VRAM consumers), no change.</item>
/// <item><b>Act</b> on that process only (journaled), and discard a running A/B/A experiment.</item>
/// <item><b>Verify</b> after <see cref="Settle"/> for <see cref="VerifyWindow"/>: kept when P99 fell to ≤ 90 % (or the spike
/// rate halved without a P99 increase) without an FPS loss <b>while the culprit stayed active</b>; anything else is reverted.
/// Spike counts are only a secondary signal because a spike is relative to the current frame time and their number per
/// minute grows with the frame rate.</item>
/// </list>
/// <b>Session learning:</b> a program whose action was confirmed effective is throttled preventively when a new instance (or
/// the same one after a revert elsewhere) shows load again – no new stutter needed; such a preventive action is kept only if
/// the pacing does not get worse. A program whose action was measurably ineffective is not tried again for the same cause.
/// Anti-churn: one action at a time, ≥ <see cref="MinActionSpacing"/> between actions, 10-min cooldown per process and cause,
/// ≤ <see cref="MaxApplicationsPerProcess"/> per process instance, 5-min back-off after <see cref="BackoffAfterReverts"/>
/// reverts in a row, never a process that already carries another component's change. Never throws.
/// </summary>
public sealed class RealtimeStabilizer
{
    private const string Src = "Realtime";
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    public static readonly TimeSpan ShortWindow = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ReferenceWindow = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ClusterWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FastConfirmDelay = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan VerifyWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MinActionSpacing = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan RearmAfterNoCulprit = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ProcessCooldown = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Backoff = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan NoteInterval = TimeSpan.FromMinutes(2);
    public const int BackoffAfterReverts = 3;
    public const int MaxApplicationsPerProcess = 2;
    public const int MaxKept = 12;

    public const int ClusterTicks = 5;
    public const int ClusterSpikes = 3;
    public const int MinFramesPerTick = 5;
    public const int CalmTicksForReference = 8;
    public const double EarlyP99Ratio = 1.3, EarlyP99MinDeltaMs = 3;
    public const int MinShortFrames = 15;
    public const double CpuJumpCores = 1.0, CpuCulpritShareOfJump = 0.4, CpuSuddenFactor = 3;
    public static readonly TimeSpan NewProcessAge = TimeSpan.FromSeconds(60);
    public const double MinTotalCpuPercent = 50;
    public const double DiskLatencyMs = 20, DiskBusyPercent = 85, DiskCulpritMbPerSec = 5;
    public const double HardFaultsPerSec = 300, MemoryCulpritGrowthMb = 32;
    public const double GpuBusyPercent = 90, GpuCulpritPercent = 10;
    public const double GameStreamingMbPerSec = 30;
    public const double DpcBlockPercent = 10, VramBlockPercent = 92;
    public const double CulpritLead = 1.5;
    public const double HitchMs = 1000;
    public const double PreventiveCpuPercent = 50, PreventiveGpuPercent = 5;

    private readonly object _sync = new();
    private readonly IRealtimeProbe _probe;
    private readonly IRealtimeActuator _act;
    private readonly Action<string> _report;
    private readonly int _logicalCpus;
    private readonly TimeSpan _tick;
    private readonly Func<int, IReadOnlyList<(string Name, double Mb)>>? _vramConsumers;

    private readonly Queue<TickInfo> _history = new();
    private readonly Queue<DateTime> _spikeEvents = new();
    private readonly Queue<double> _calmBg = new();
    private double? _calmP99;
    private int _calmStreak;
    private RealtimeSignals? _last;
    private Armed? _armed;
    private Pending? _pending;
    private readonly List<KeptAction> _kept = new();
    private readonly Dictionary<(int Pid, long Start, RealtimeCause Cause), DateTime> _cooldown = new();
    private readonly Dictionary<(int Pid, long Start), int> _applications = new();
    private readonly Dictionary<string, RealtimeCause> _learnedEffective = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Name, RealtimeCause Cause)> _learnedIneffective = new();
    private readonly List<double> _reactionsMs = new();
    private DateTime _lastAction = DateTime.MinValue;
    private DateTime _backoffUntil = DateTime.MinValue;
    private DateTime _noRearmUntil = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _lastNote = new();
    private int _revertsInRow;
    private int _applied, _keptCount, _reverted, _skipped, _preventive, _external, _internal, _eventReactions;

    /// <param name="tick">Monitoring interval – a disturbance seen on a tick can have started up to one interval earlier,
    /// so the reaction time of the tick path is measured from one interval before the first tick that showed it.</param>
    /// <param name="vramConsumers">Largest other VRAM users (diagnosis), excluding the given game pid; optional.</param>
    public RealtimeStabilizer(IRealtimeProbe probe, IRealtimeActuator actuator, Action<string> report, int logicalCpus, TimeSpan tick,
        Func<int, IReadOnlyList<(string Name, double Mb)>>? vramConsumers = null)
    {
        _probe = probe;
        _act = actuator;
        _report = report;
        _logicalCpus = Math.Max(1, logicalCpus);
        _tick = tick;
        _vramConsumers = vramConsumers;
    }

    private readonly record struct TickInfo(DateTime Time, int Spikes, double? Background);

    private sealed record Armed(DateTime Onset, DateTime SnapshotTime, Dictionary<(int, long), ProcessCounters> Snapshot,
        (long Idle, long Total)? System, bool Cluster, int? GpuTop);

    private sealed class Pending
    {
        public required RealtimeCause Cause;
        public required int Pid;
        public required long Start;
        public required string Name;
        public required string ActionId;
        public required DateTime AppliedAt;
        public required bool Cluster;
        public required bool Preventive;
        public required double DisturbSpikesPerMin;
        public required double DisturbP99;
        public required double DisturbFps;
        public required double CulpritLoad;
        public DateTime? VerifyStart;
        public ProcessCounters? VerifyCounters;
    }

    private sealed record KeptAction(int Pid, long Start, string Name, RealtimeCause Cause, string ActionId, double DisturbP99);

    /// <summary>A kept measure counts as ineffective only when the stutter is (almost) as bad as before it – residual spikes are not.</summary>
    public const double IneffectiveP99Share = 0.9;
    public static readonly TimeSpan ResidualQuiet = TimeSpan.FromSeconds(30);

    private sealed record Culprit(RealtimeCause Cause, int Pid, long Start, string Name, double Load);

    public RealtimeStatus Status
    {
        get
        {
            lock (_sync)
                return new RealtimeStatus(_applied, _keptCount, _reverted, _skipped,
                    _reactionsMs.Count > 0 ? _reactionsMs[^1] : null, _reactionsMs.Count > 0 ? Median(_reactionsMs) : null,
                    _pending is { } p ? $"{p.Name} ({Title(p.Cause)})" : null)
                {
                    Preventive = _preventive, ExternalEvents = _external, InternalEvents = _internal, EventReactions = _eventReactions
                };
        }
    }

    // ==================================================================== entry points
    /// <summary>One monitoring tick. Never throws.</summary>
    public void Tick(RealtimeSignals s)
    {
        lock (_sync)
        {
            try { TickCore(s); }
            catch (Exception ex)
            {
                Log.Warn(Src, "Echtzeit-Stabilisierung: Fehler im Messtakt", ex);
                _armed = null;
            }
        }
    }

    /// <summary>
    /// A frame-time spike observed by the frame monitor (any thread; the caller must not hold locks of its own). Cheap unless
    /// it completes a cluster: then the first call arms (process snapshot) and a later one ≥ <see cref="FastConfirmDelay"/>
    /// confirms and may act – without waiting for the next monitoring tick. Never throws.
    /// </summary>
    public void OnSpike(DateTime time)
    {
        lock (_sync)
        {
            try
            {
                _spikeEvents.Enqueue(time);
                while (_spikeEvents.Count > 0 && time - _spikeEvents.Peek() > ClusterWindow) _spikeEvents.Dequeue();
                while (_spikeEvents.Count > 64) _spikeEvents.Dequeue();
                if (_pending is not null || _last is not { } s || _spikeEvents.Count < ClusterSpikes) return;
                if (!Usable(s) || !TimingAllowed(time) || Blocked(s)) return;
                var live = s with { Time = time };
                if (_armed is null) { Arm(live, cluster: true, onset: _spikeEvents.Peek()); return; }
                if (time - _armed.SnapshotTime >= FastConfirmDelay) Confirm(live, eventPath: true);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Echtzeit-Stabilisierung: Fehler bei einem Ruckler-Ereignis", ex);
                _armed = null;
            }
        }
    }

    // ==================================================================== tick
    private void TickCore(RealtimeSignals s)
    {
        if (!s.GameAlive || s.Game is null)
        {
            _armed = null;
            _last = null;
            _history.Clear();
            return;
        }
        _last = s;
        _history.Enqueue(new TickInfo(s.Time, s.Tick?.SpikeCount ?? 0, s.BackgroundCpuPercent));
        while (_history.Count > 12) _history.Dequeue();

        if (_pending is not null)
        {
            Verify(s, _pending);
            return;   // one thing at a time: no new detection while an action is being verified
        }
        if (!Usable(s)) { _armed = null; _calmStreak = 0; return; }

        bool cluster = TickSpikes() >= ClusterSpikes || SpikeEvents(s.Time) >= ClusterSpikes;
        bool degraded = Degraded(s);
        if (!cluster && !degraded)
        {
            _armed = null;
            UpdateCalm(s);
            Preventive(s);
            return;
        }
        _calmStreak = 0;

        if (Blocked(s)) { _armed = null; ExplainBlocked(s); return; }
        if (!TimingAllowed(s.Time)) { _armed = null; return; }
        if (_armed is null) { Arm(s, cluster, s.Time - _tick); return; }
        Confirm(s, eventPath: false);
    }

    private static bool Usable(RealtimeSignals s) =>
        s.GameAlive && s.Game is not null && s.GameForeground && s.Tick is { SampleCount: >= MinFramesPerTick } &&
        s.Short is { } sh && sh.MaxFrameTimeMs < HitchMs && s.Recent is not null;

    private bool Degraded(RealtimeSignals s)
    {
        if (_calmP99 is not double calm || s.Short is not { } sh || sh.SampleCount < MinShortFrames || sh.P99FrameTimeMs <= 0) return false;
        return sh.P99FrameTimeMs >= calm * EarlyP99Ratio && sh.P99FrameTimeMs - calm >= EarlyP99MinDeltaMs;
    }

    private static bool Blocked(RealtimeSignals s) => (s.DpcIsrPercent ?? 0) >= DpcBlockPercent || (s.VramPercent ?? 0) >= VramBlockPercent;

    private bool TimingAllowed(DateTime t) =>
        t >= _backoffUntil && t - _lastAction >= MinActionSpacing && t >= _noRearmUntil;

    private int TickSpikes() => _history.Reverse().Take(ClusterTicks).Sum(t => t.Spikes);

    private int SpikeEvents(DateTime now) => _spikeEvents.Count(t => now - t <= ClusterWindow);

    /// <summary>Calm references are only learned while the game runs smoothly – a disturbance can never become its own baseline.</summary>
    private void UpdateCalm(RealtimeSignals s)
    {
        if (TickSpikes() > 0) { _calmStreak = 0; return; }
        _calmStreak++;
        if (s.BackgroundCpuPercent is double bg)
        {
            _calmBg.Enqueue(bg);
            while (_calmBg.Count > 15) _calmBg.Dequeue();
        }
        if (_calmStreak >= CalmTicksForReference && s.Recent is { P99FrameTimeMs: > 0 } r) _calmP99 = r.P99FrameTimeMs;
    }

    private void Arm(RealtimeSignals s, bool cluster, DateTime onset)
    {
        _armed = new Armed(onset, s.Time, ToMap(_probe.Snapshot(s.Game!.Pid)), _probe.SystemTimes(), cluster, TopGpu(s)?.Pid);
    }

    // ==================================================================== confirmation
    private void Confirm(RealtimeSignals s, bool eventPath)
    {
        var armed = _armed!;
        _armed = null;
        var game = s.Game!;
        var now = _probe.Snapshot(game.Pid);
        var sys = _probe.SystemTimes();
        double dt = Math.Max(0.2, (s.Time - armed.SnapshotTime).TotalSeconds);
        long nowFileTime = s.Time.ToUniversalTime().ToFileTimeUtc();

        var deltas = new List<(ProcessCounters P, double Cores, double MbPerSec, double GrowthMb, bool Sudden)>();
        foreach (var p in now)
        {
            if (!armed.Snapshot.TryGetValue((p.Pid, p.Start), out var a)) continue;
            double cores = Math.Max(0, p.Cpu100ns - a.Cpu100ns) / 1e7 / dt;
            double mbps = p.IoBytes >= a.IoBytes ? (p.IoBytes - a.IoBytes) / 1048576.0 / dt : 0;
            deltas.Add((p, cores, mbps, p.PrivateMb - a.PrivateMb, Sudden(p, cores, nowFileTime)));
        }

        // Is the CPU busy at all? System times between the two snapshots, else the last tick.
        double? busy = armed.System is { } s0 && sys is { } s1 && s1.Total > s0.Total
            ? 100.0 * (1 - (double)(s1.Idle - s0.Idle) / (s1.Total - s0.Total)) : s.TotalCpuPercent;
        double jumpCores = CpuJump(s);
        bool cpuBusy = (busy ?? 0) >= MinTotalCpuPercent;
        bool disk = (s.DiskLatencyMs ?? 0) >= DiskLatencyMs || (s.DiskBusyPercent ?? 0) >= DiskBusyPercent;
        bool mem = (s.HardFaultsPerSec ?? 0) >= HardFaultsPerSec;
        bool gpuBusy = (s.GpuUtilizationPercent ?? 0) >= GpuBusyPercent;

        var found = new List<Culprit>();
        if (cpuBusy)
        {
            double min = Math.Max(CpuJumpCores, CpuCulpritShareOfJump * jumpCores);
            if (Lead(deltas.Select(d => (d.P, d.Cores)), min) is { } c && deltas.First(d => d.P.Pid == c.P.Pid && d.P.Start == c.P.Start).Sudden)
                found.Add(new Culprit(RealtimeCause.Cpu, c.P.Pid, c.P.Start, c.P.Name, c.Load));
        }
        if (disk && Lead(deltas.Select(d => (d.P, d.MbPerSec)), DiskCulpritMbPerSec) is { } d1)
            found.Add(new Culprit(RealtimeCause.Disk, d1.P.Pid, d1.P.Start, d1.P.Name, d1.Load));
        if (mem && Lead(deltas.Select(d => (d.P, d.GrowthMb)), MemoryCulpritGrowthMb) is { } m)
            found.Add(new Culprit(RealtimeCause.Memory, m.P.Pid, m.P.Start, m.P.Name, m.Load));
        if (gpuBusy && TopGpu(s) is { } g && armed.GpuTop == g.Pid)
            found.Add(new Culprit(RealtimeCause.Gpu, g.Pid, g.StartTime, g.ProcessName, g.GpuPercent ?? 0));

        if (found.Count == 0)
        {
            _noRearmUntil = s.Time + RearmAfterNoCulprit;
            bool external = (cpuBusy && jumpCores >= CpuJumpCores) || disk || mem;
            if (external)
            {
                _external++;
                Skip(null, "äußere Last messbar, aber kein einzelner Prozess eindeutig verantwortlich");
            }
            else
            {
                _internal++;
                bool streaming = (s.GameReadMbPerSec ?? 0) >= GameStreamingMbPerSec;
                NoteOnce("internal", s.Time, streaming
                    ? $"Echtzeit: Ruckler, während nanos world selbst viel lädt ({F0(s.GameReadMbPerSec ?? 0)} MB/s) – Streaming im Spiel, keine äußere Ursache, kein Eingriff."
                    : "Echtzeit: Ruckler ohne äußere Ursache (keine Hintergrund-, Datenträger- oder Speicherlast) – spielintern, z. B. Shader-Kompilierung. Kein Eingriff.");
            }
            return;
        }
        _external++;
        if (found.Select(f => f.Pid).Distinct().Count() > 1)
        {
            _noRearmUntil = s.Time + RearmAfterNoCulprit;
            Skip(null, "mehrere mögliche Verursacher gleichzeitig – keine eindeutige Zuordnung");
            return;
        }
        // one process behind several signals: disk measure also lowers memory priority; CPU before GPU before memory
        var pick = found.FirstOrDefault(f => f.Cause == RealtimeCause.Disk) ?? found.FirstOrDefault(f => f.Cause == RealtimeCause.Cpu)
                   ?? found.FirstOrDefault(f => f.Cause == RealtimeCause.Gpu) ?? found[0];
        // the disturbance itself: only the frames since its onset (1–3 s) – a longer window would mix in calm frames
        var span = s.Time - armed.Onset;
        var disturb = s.Window(span < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : span > ShortWindow ? ShortWindow : span) ?? s.Short!;
        int spikes = Math.Max(TickSpikes(), SpikeEvents(s.Time));
        ActOn(s, pick, armed.Onset, armed.Cluster, disturb, spikes, eventPath, preventive: false);
    }

    /// <summary>Applies the measure (all safety checks) and starts the verification. Returns true when something changed.</summary>
    private bool ActOn(RealtimeSignals s, Culprit pick, DateTime onset, bool cluster, FrameStats disturb, int spikes, bool eventPath, bool preventive)
    {
        var game = s.Game!;
        var keptSame = _kept.FirstOrDefault(k => k.Pid == pick.Pid && k.Start == pick.Start);
        if (keptSame is not null)
        {
            if (preventive) return false;
            if (disturb.P99FrameTimeMs < IneffectiveP99Share * keptSame.DisturbP99)
            {
                // still the main CPU user, but the stutter is much weaker than before the measure – keep it, look again later
                _noRearmUntil = s.Time + ResidualQuiet;
                Skip(keptSame.Name, $"Rest-Ruckler (P99 {F1(disturb.P99FrameTimeMs)} ms statt {F1(keptSame.DisturbP99)} ms vor der Maßnahme) – Maßnahme bleibt");
                return false;
            }
            // already throttled by us and still the culprit → the measure does not help (anymore)
            _act.Revert(keptSame.ActionId);
            _act.OnSystemStateChanged();
            _kept.Remove(keptSame);
            _reverted++;
            _cooldown[(pick.Pid, pick.Start, keptSame.Cause)] = s.Time + ProcessCooldown;
            _learnedEffective.Remove(keptSame.Name);
            _learnedIneffective.Add((keptSame.Name, keptSame.Cause));
            Note($"Echtzeit: {keptSame.Name} verursacht trotz Drosselung erneut Ruckler – Maßnahme unwirksam, zurückgenommen.");
            _lastAction = s.Time;
            return false;
        }
        if (_kept.Count >= MaxKept) { Skip(pick.Name, "Höchstzahl gehaltener Echtzeit-Maßnahmen erreicht"); return false; }
        if (_learnedIneffective.Contains((pick.Name, pick.Cause))) { Skip(pick.Name, "in dieser Sitzung bereits ohne Wirkung"); return false; }
        if (_cooldown.TryGetValue((pick.Pid, pick.Start, pick.Cause), out var until) && s.Time < until)
        {
            Skip(pick.Name, "nach einer wirkungslosen Maßnahme noch in der Sperrzeit"); return false;
        }
        if (_applications.GetValueOrDefault((pick.Pid, pick.Start)) >= MaxApplicationsPerProcess)
        {
            Skip(pick.Name, "schon zweimal versucht"); return false;
        }
        if (!_act.IsEligible(pick.Pid, game, out string name)) { Skip(pick.Name, "geschützter oder ausgenommener Prozess"); return false; }
        if (_act.HasPendingChanges(pick.Pid, pick.Start)) { Skip(name, "bereits von einer anderen Funktion angepasst"); return false; }

        string? actionId = _act.Apply(pick.Cause, pick.Pid, game);
        _lastAction = s.Time;
        _applications[(pick.Pid, pick.Start)] = _applications.GetValueOrDefault((pick.Pid, pick.Start)) + 1;
        if (actionId is null)
        {
            _cooldown[(pick.Pid, pick.Start, pick.Cause)] = s.Time + ProcessCooldown;
            Skip(name, "Änderung nicht möglich");
            return false;
        }
        _act.OnSystemStateChanged();
        _applied++;
        if (preventive) _preventive++;
        if (eventPath) _eventReactions++;
        double reactionMs = (s.Time - onset).TotalMilliseconds;
        if (!preventive)
        {
            _reactionsMs.Add(Math.Round(reactionMs));
            if (_reactionsMs.Count > 50) _reactionsMs.RemoveAt(0);
        }

        _pending = new Pending
        {
            Cause = pick.Cause, Pid = pick.Pid, Start = pick.Start, Name = name, ActionId = actionId, AppliedAt = s.Time,
            Cluster = cluster, Preventive = preventive,
            DisturbSpikesPerMin = spikes * 60.0 / ClusterWindow.TotalSeconds,
            DisturbP99 = disturb.P99FrameTimeMs, DisturbFps = disturb.Fps, CulpritLoad = pick.Load
        };
        Note(preventive
            ? $"Echtzeit: {name} wird wieder aktiv ({Describe(pick.Cause, name, pick.Load)}) – {Measure(pick.Cause)} vorbeugend, weil die Maßnahme in dieser Sitzung schon gewirkt hat."
            : $"Echtzeit: {(cluster ? "Ruckler" : "beginnende Frametime-Spitzen")} durch {Describe(pick.Cause, name, pick.Load)} – " +
              $"{Measure(pick.Cause)} nach {Ms(reactionMs)}{(eventPath ? " (Ereignis)" : "")}. Wirkung wird {VerifyWindow.TotalSeconds:F0} s lang geprüft.");
        return true;
    }

    // ==================================================================== session learning
    private void Preventive(RealtimeSignals s)
    {
        if (_learnedEffective.Count == 0 || !TimingAllowed(s.Time) || _kept.Count >= MaxKept) return;
        foreach (var (name, cause) in _learnedEffective.ToList())
        {
            var list = cause == RealtimeCause.Gpu ? s.GpuContenders : s.CpuContenders;
            if (list is null) continue;
            var hit = list.FirstOrDefault(c => string.Equals(c.ProcessName, name, StringComparison.OrdinalIgnoreCase) &&
                                               (cause == RealtimeCause.Gpu ? (c.GpuPercent ?? 0) >= PreventiveGpuPercent : c.CpuPercent >= PreventiveCpuPercent) &&
                                               !_kept.Any(k => k.Pid == c.Pid && k.Start == c.StartTime));
            if (hit is null) continue;
            double load = cause == RealtimeCause.Gpu ? hit.GpuPercent ?? 0 : hit.CpuPercent / 100.0;
            var reference = s.Recent ?? s.Short!;
            if (ActOn(s, new Culprit(cause, hit.Pid, hit.StartTime, hit.ProcessName, load), s.Time, false, reference, 0, false, preventive: true))
                return;
        }
    }

    // ==================================================================== verification
    private void Verify(RealtimeSignals s, Pending p)
    {
        var elapsed = s.Time - p.AppliedAt;
        if (elapsed < Settle) return;
        if (p.VerifyStart is null)
        {
            p.VerifyStart = s.Time;
            p.VerifyCounters = Find(_probe.Snapshot(s.Game!.Pid), p);
            return;
        }
        if (s.Time - p.VerifyStart.Value < VerifyWindow) return;

        var window = s.Time - p.VerifyStart.Value;
        var post = s.Window(window);
        var end = Find(_probe.Snapshot(s.Game!.Pid), p);
        double dt = Math.Max(0.5, window.TotalSeconds);

        string? inconclusive = null;
        if (!s.GameForeground) inconclusive = "Spiel war im Hintergrund";
        else if (post is null || post.SampleCount < MinFramesPerTick * dt) inconclusive = "zu wenige Frames";
        else if (post.MaxFrameTimeMs >= HitchMs) inconclusive = "Ladepause während der Prüfung";
        else if (p.Cause != RealtimeCause.Gpu && (p.VerifyCounters is null || end is null)) inconclusive = "Prozess wurde beendet";
        else if (!p.Preventive)
        {
            bool stillActive = p.Cause switch
            {
                RealtimeCause.Cpu => Math.Max(0, end!.Value.Cpu100ns - p.VerifyCounters!.Value.Cpu100ns) / 1e7 / dt >= Math.Min(0.25, 0.3 * p.CulpritLoad),
                RealtimeCause.Disk => IoRate(p.VerifyCounters!.Value, end!.Value, dt) >= Math.Min(1.0, 0.3 * p.CulpritLoad),
                RealtimeCause.Gpu => (s.GpuContenders?.FirstOrDefault(c => c.Pid == p.Pid)?.GpuPercent ?? 0) >= Math.Min(3, 0.3 * p.CulpritLoad),
                _ => true   // memory: the process still exists and keeps its memory
            };
            if (!stillActive) inconclusive = "Last des Prozesses endete von selbst – Wirkung nicht nachweisbar";
        }

        bool keep = false, measuredNoEffect = false;
        string verdict;
        if (inconclusive is not null) verdict = inconclusive;
        else
        {
            bool fpsOk = p.DisturbFps <= 0 || post!.Fps >= p.DisturbFps * 0.97;
            if (p.Preventive)
            {
                // the evidence came from the earlier confirmation – here the action only must not make things worse
                double reference = _calmP99 ?? p.DisturbP99;
                keep = post!.P99FrameTimeMs <= Math.Max(reference * 1.15, reference + 2) && fpsOk;
            }
            else
            {
                bool p99Better = post!.P99FrameTimeMs <= 0.9 * p.DisturbP99;
                bool spikesBetter = post.SpikesPerMinute <= 0.5 * p.DisturbSpikesPerMin && post.P99FrameTimeMs <= 1.05 * p.DisturbP99;
                keep = fpsOk && (p99Better || spikesBetter);
            }
            measuredNoEffect = !keep;
            verdict = $"P99 {F1(p.DisturbP99)} → {F1(post.P99FrameTimeMs)} ms, P99,9 {F1(post.P999FrameTimeMs)} ms, " +
                      $"FPS {F0(p.DisturbFps)} → {F0(post.Fps)}";
        }

        _pending = null;
        if (keep)
        {
            _kept.Add(new KeptAction(p.Pid, p.Start, p.Name, p.Cause, p.ActionId, p.DisturbP99));
            _keptCount++;
            _revertsInRow = 0;
            _learnedEffective[p.Name] = p.Cause;
            Note($"Echtzeit: {Measure(p.Cause)} für {p.Name} {(p.Preventive ? "vorbeugend gehalten" : "wirkt")} ({verdict}) – bleibt bis zum Ende des Boosts.");
            return;
        }
        _act.Revert(p.ActionId);
        _act.OnSystemStateChanged();
        _reverted++;
        _cooldown[(p.Pid, p.Start, p.Cause)] = s.Time + ProcessCooldown;
        if (measuredNoEffect) _learnedIneffective.Add((p.Name, p.Cause));
        if (++_revertsInRow >= BackoffAfterReverts)
        {
            _backoffUntil = s.Time + Backoff;
            _revertsInRow = 0;
            Note($"Echtzeit: {BackoffAfterReverts} Maßnahmen in Folge ohne Wirkung – Echtzeit-Eingriffe pausieren {Backoff.TotalMinutes:F0} Minuten.");
        }
        Note($"Echtzeit: {Measure(p.Cause)} für {p.Name} zurückgenommen – {(inconclusive is null ? "keine messbare Verbesserung (" + verdict + ")" : verdict)}.");
    }

    private static double IoRate(ProcessCounters a, ProcessCounters b, double dt) =>
        b.IoBytes >= a.IoBytes ? (b.IoBytes - a.IoBytes) / 1048576.0 / dt : 0;

    private static ProcessCounters? Find(IReadOnlyList<ProcessCounters> list, Pending p)
    {
        foreach (var c in list) if (c.Pid == p.Pid && c.Start == p.Start) return c;
        return null;
    }

    // ==================================================================== diagnosis only (DPC/ISR, VRAM)
    private void ExplainBlocked(RealtimeSignals s)
    {
        if ((s.DpcIsrPercent ?? 0) >= DpcBlockPercent)
        {
            string driver = s.TopDpcDriver is { Length: > 0 } d ? $" Meiste Interrupt-Zeit: {d} ({DriverHint(d)})." : "";
            NoteOnce("dpc", s.Time, $"Echtzeit: Ruckler fallen mit hoher Treiber-Interrupt-Last (DPC/ISR {F0(s.DpcIsrPercent ?? 0)} %) zusammen.{driver} " +
                                    "Sicher umkehrbar lässt sich das von außen nicht ändern (keine Treibereingriffe) – Abhilfe: Treiber aktualisieren. Kein Eingriff.");
            return;
        }
        if (_lastNote.TryGetValue("vram", out var last) && s.Time - last < NoteInterval) return;
        string consumers = "";
        if (_vramConsumers is not null)
        {
            var top = _vramConsumers(s.Game!.Pid);
            if (top.Count > 0) consumers = " Weitere Programme mit Grafikspeicher: " + string.Join(", ", top.Select(t => $"{t.Name} {F1(t.Mb / 1024)} GB")) + ".";
        }
        NoteOnce("vram", s.Time, $"Echtzeit: Ruckler bei fast vollem Grafikspeicher ({F0(s.VramPercent ?? 0)} %).{consumers} " +
                                 "Freigeben lässt sich fremder Grafikspeicher nur durch Schließen dieser Programme oder eine niedrigere Texturstufe im Spiel. Kein Eingriff.");
    }

    internal static string DriverHint(string module)
    {
        string m = module.ToLowerInvariant();
        if (m.Contains("ndis") || m.Contains("tcpip") || m.Contains("netwtw") || m.Contains("rt6") || m.StartsWith("e1")) return "Netzwerk";
        if (m.Contains("nvlddmkm") || m.Contains("amdkmdag") || m.Contains("atikmdag") || m.Contains("igdkmd") || m.Contains("dxgkrnl")) return "Grafiktreiber";
        if (m.Contains("stor") || m.Contains("nvme") || m.Contains("ahci") || m.Contains("iastor")) return "Datenträger";
        if (m.Contains("usb")) return "USB";
        if (m.Contains("hdaud") || m.Contains("portcls") || m.Contains("audio")) return "Audio";
        if (m.Contains("acpi")) return "ACPI/Energieverwaltung";
        return "Treiber";
    }

    // ==================================================================== helpers
    private double CpuJump(RealtimeSignals s)
    {
        if (s.BackgroundCpuPercent is not double now || _calmBg.Count < 3) return 0;
        return Math.Max(0, now - Median(_calmBg.ToList())) / 100.0 * _logicalCpus;
    }

    /// <summary>New load: the process is younger than a minute, or it now runs ≥ 3× its lifetime average.</summary>
    private static bool Sudden(ProcessCounters p, double cores, long nowFileTime)
    {
        double ageSec = (nowFileTime - p.Start) / 1e7;
        if (ageSec <= NewProcessAge.TotalSeconds) return true;
        double lifetimeCores = p.Cpu100ns / 1e7 / ageSec;
        return cores >= CpuSuddenFactor * lifetimeCores;
    }

    private static ContenderInfo? TopGpu(RealtimeSignals s)
    {
        if (s.GpuContenders is not { Count: > 0 } list) return null;
        var top = list.Where(c => (c.GpuPercent ?? 0) > 0).OrderByDescending(c => c.GpuPercent).Take(2).ToList();
        if (top.Count == 0 || top[0].GpuPercent < GpuCulpritPercent) return null;
        if (top.Count > 1 && top[0].GpuPercent < top[1].GpuPercent * CulpritLead) return null;
        return top[0];
    }

    /// <summary>The single process clearly ahead (≥ <paramref name="min"/> and ≥ 1.5× the next one), else null.</summary>
    internal static (ProcessCounters P, double Load)? Lead(IEnumerable<(ProcessCounters P, double Load)> values, double min)
    {
        var top = values.Where(v => double.IsFinite(v.Load)).OrderByDescending(v => v.Load).Take(2).ToList();
        if (top.Count == 0 || top[0].Load < min) return null;
        if (top.Count > 1 && top[1].Load > 0 && top[0].Load < top[1].Load * CulpritLead) return null;
        return top[0];
    }

    private void Skip(string? name, string why)
    {
        _skipped++;
        Log.Info(Src, "Kein Echtzeit-Eingriff" + (name is null ? "" : $" ({name})") + ": " + why + ".");
    }

    private void NoteOnce(string key, DateTime now, string text)
    {
        if (_lastNote.TryGetValue(key, out var last) && now - last < NoteInterval) return;
        _lastNote[key] = now;
        Note(text);
    }

    private void Note(string text)
    {
        Log.Info(Src, text);
        try { _report(text); } catch { /* UI callback must not break the loop */ }
    }

    private static Dictionary<(int, long), ProcessCounters> ToMap(IReadOnlyList<ProcessCounters> list)
    {
        var d = new Dictionary<(int, long), ProcessCounters>(list.Count);
        foreach (var p in list) d[(p.Pid, p.Start)] = p;
        return d;
    }

    private static double Median(IReadOnlyList<double> v)
    {
        var s = v.OrderBy(x => x).ToArray();
        return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2;
    }

    public static string Title(RealtimeCause c) => c switch
    {
        RealtimeCause.Cpu => "CPU-Last",
        RealtimeCause.Disk => "Datenträgerzugriffe",
        RealtimeCause.Gpu => "GPU-Konkurrenz",
        _ => "Speicherdruck"
    };

    private static string Measure(RealtimeCause c) => c switch
    {
        RealtimeCause.Cpu => "EcoQoS und niedrigere Priorität",
        RealtimeCause.Disk => "niedrigere CPU- und Speicherpriorität",
        RealtimeCause.Gpu => "niedrigere GPU-Scheduling-Priorität",
        _ => "niedrigere Speicherpriorität"
    };

    private static string Describe(RealtimeCause c, string name, double load) => c switch
    {
        RealtimeCause.Cpu => $"plötzliche CPU-Last von {name} ({F1(load)} Kerne)",
        RealtimeCause.Disk => $"Datenträgerzugriffe von {name} ({F1(load)} MB/s)",
        RealtimeCause.Gpu => $"GPU-Nutzung von {name} ({F0(load)} %) bei ausgelasteter Grafikkarte",
        _ => $"Speicherwachstum von {name} (+{F0(load)} MB) bei Auslagerung"
    };

    private static string Ms(double ms) => ms < 10000 ? $"{ms.ToString("F0", De)} ms" : $"{(ms / 1000).ToString("F1", De)} s";
    private static string F0(double v) => v.ToString("F0", De);
    private static string F1(double v) => v.ToString("F1", De);
}
