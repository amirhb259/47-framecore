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
    Memory
}

/// <summary>What the monitoring loop measured in one tick (every value may be null when the sensor is missing).</summary>
/// <param name="Tick">Frame statistics of this tick only.</param>
/// <param name="Short">Last <see cref="RealtimeStabilizer.ShortWindow"/> (recent pacing).</param>
/// <param name="Recent">Last <see cref="RealtimeStabilizer.ReferenceWindow"/> (reference before a disturbance).</param>
/// <param name="Window">Frame statistics for an arbitrary window ending now (verification).</param>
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
    double? VramPercent);

/// <summary>Cumulative counters of one process instance (pid + start time) at one moment.</summary>
public readonly record struct ProcessCounters(int Pid, long Start, string Name, long Cpu100ns, ulong IoBytes, double PrivateMb);

/// <summary>Cheap process snapshot (only taken while a disturbance is being confirmed or an action verified).</summary>
public interface IRealtimeProbe
{
    IReadOnlyList<ProcessCounters> Snapshot(int excludePid);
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
    string? Verifying);

/// <summary>
/// ELITE REALTIME STABILIZER – the fast layer of the SMART FPS STABILIZER inside the Adaptive Core Engine's session. It runs
/// on the monitoring loop (one call per tick, normally 1 s) and reacts within seconds to a <b>clearly attributable</b>
/// disturbance instead of waiting for a 50-s A/B/A experiment:
/// <list type="number">
/// <item><b>Detect</b> – a spike cluster (≥ <see cref="ClusterSpikes"/> spikes in <see cref="ClusterTicks"/> ticks) or an
/// early frame-pacing degradation (P99 of the last 3 s ≥ 1.3× the 20-s reference and ≥ 3 ms higher – before the spike
/// threshold is reached), together with exactly one fixable pressure signal: a background CPU jump of at least one logical
/// core, disk latency/busy, or hard page faults. DPC/ISR load or full VRAM at the same time make the cause ambiguous or
/// not fixable from outside – then nothing is done.</item>
/// <item><b>Confirm</b> – the condition must hold on two consecutive ticks; between them two process snapshots identify the
/// one process responsible (clearly ahead of the next one). No clear culprit → no action.</item>
/// <item><b>Act</b> – the journaled counter-measure for that process only (EcoQoS/priority, memory priority). A running A/B/A
/// experiment is discarded (different system state).</item>
/// <item><b>Verify</b> – after a short settle, the next <see cref="VerifyWindow"/> must show the stutter gone (spike rate
/// ≤ 50 % and P99 ≤ 90 % of the disturbance, or P99 ≤ 85 % for an early degradation) <b>while the culprit is still
/// active</b> and without an FPS loss. Culprit went quiet by itself, game in the background, loading hitch or no
/// improvement → the change is reverted at once. This replaces the full A/B/A cycle for these short-lived actions but
/// keeps a measurement-based decision.</item>
/// </list>
/// Anti-churn: one action at a time, ≥ <see cref="MinActionSpacing"/> between actions, a 10-min cooldown per process and
/// cause after a revert, at most <see cref="MaxApplicationsPerProcess"/> applications per process instance, a 5-min back-off
/// after <see cref="BackoffAfterReverts"/> reverts in a row, never a process that already carries a change of another
/// component. A kept action that later fails to prevent the same disturbance is reverted as ineffective.
/// Single-threaded (monitoring loop), never throws.
/// </summary>
public sealed class RealtimeStabilizer
{
    private const string Src = "Realtime";
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    public static readonly TimeSpan ShortWindow = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ReferenceWindow = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan VerifyWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MinActionSpacing = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ProcessCooldown = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Backoff = TimeSpan.FromMinutes(5);
    public const int BackoffAfterReverts = 3;
    public const int MaxApplicationsPerProcess = 2;
    public const int MaxKept = 12;

    public const int ClusterTicks = 5;
    public const int ClusterSpikes = 3;
    public const int MinFramesPerTick = 10;
    public const double EarlyP99Ratio = 1.3, EarlyP99MinDeltaMs = 3;
    public const double CpuJumpCores = 1.0, CpuCulpritCores = 0.5, CpuCulpritShareOfJump = 0.4;
    public const double MinTotalCpuPercent = 50;
    public const double DiskLatencyMs = 20, DiskBusyPercent = 85, DiskCulpritMbPerSec = 5;
    public const double HardFaultsPerSec = 300, MemoryCulpritGrowthMb = 32;
    public const double DpcBlockPercent = 10, VramBlockPercent = 92;
    public const double CulpritLead = 1.5;
    public const double HitchMs = 250;

    private readonly IRealtimeProbe _probe;
    private readonly IRealtimeActuator _act;
    private readonly Action<string> _report;
    private readonly int _logicalCpus;
    private readonly TimeSpan _tick;

    private readonly Queue<TickInfo> _history = new();
    private Armed? _armed;
    private Pending? _pending;
    private readonly List<KeptAction> _kept = new();
    private readonly Dictionary<(int Pid, long Start, RealtimeCause Cause), DateTime> _cooldown = new();
    private readonly Dictionary<(int Pid, long Start), int> _applications = new();
    private readonly List<double> _reactionsMs = new();
    private DateTime _lastAction = DateTime.MinValue;
    private DateTime _backoffUntil = DateTime.MinValue;
    private DateTime _lastBlockedNote = DateTime.MinValue;
    private int _revertsInRow;
    private int _applied, _keptCount, _reverted, _skipped;

    /// <param name="tick">Monitoring interval – a disturbance can start up to one interval before the tick that shows it,
    /// so the reported reaction time includes it (worst case, not best case).</param>
    public RealtimeStabilizer(IRealtimeProbe probe, IRealtimeActuator actuator, Action<string> report, int logicalCpus, TimeSpan tick)
    {
        _tick = tick;
        _probe = probe;
        _act = actuator;
        _report = report;
        _logicalCpus = Math.Max(1, logicalCpus);
    }

    private readonly record struct TickInfo(DateTime Time, int Spikes, double? Background);

    private sealed record Armed(DateTime Onset, DateTime SnapshotTime, Dictionary<(int, long), ProcessCounters> Snapshot,
        bool Cluster, double JumpCores);

    private sealed class Pending
    {
        public required RealtimeCause Cause;
        public required int Pid;
        public required long Start;
        public required string Name;
        public required string ActionId;
        public required DateTime AppliedAt;
        public required bool Cluster;
        public required double DisturbSpikesPerMin;
        public required double DisturbP99;
        public required double DisturbFps;
        public required double CulpritLoad;     // cores (CPU), MB/s (disk), MB growth (memory)
        public DateTime? VerifyStart;
        public ProcessCounters? VerifyCounters;
    }

    private sealed record KeptAction(int Pid, long Start, string Name, RealtimeCause Cause, string ActionId);

    public RealtimeStatus Status => new(_applied, _keptCount, _reverted, _skipped,
        _reactionsMs.Count > 0 ? _reactionsMs[^1] : null,
        _reactionsMs.Count > 0 ? Median(_reactionsMs) : null,
        _pending is { } p ? $"{p.Name} ({Title(p.Cause)})" : null);

    /// <summary>One monitoring tick. Never throws.</summary>
    public void Tick(RealtimeSignals s)
    {
        try { TickCore(s); }
        catch (Exception ex)
        {
            Log.Warn(Src, "Echtzeit-Stabilisierung: Fehler im Messtakt", ex);
            _armed = null;
        }
    }

    private void TickCore(RealtimeSignals s)
    {
        if (!s.GameAlive || s.Game is null)
        {
            _armed = null;
            _history.Clear();
            return;
        }
        _history.Enqueue(new TickInfo(s.Time, s.Tick?.SpikeCount ?? 0, s.BackgroundCpuPercent));
        while (_history.Count > 12) _history.Dequeue();

        if (_pending is not null)
        {
            Verify(s, _pending);
            return;   // one thing at a time: no new detection while an action is being verified
        }

        bool usable = s.GameForeground && s.Tick is { SampleCount: >= MinFramesPerTick } && s.Short is { } sh &&
                      sh.MaxFrameTimeMs < HitchMs && s.Recent is not null;
        if (!usable) { _armed = null; return; }

        // ---------------------------------------------------------------- disturbance in the frame pacing
        int spikes = _history.Reverse().Take(ClusterTicks).Sum(t => t.Spikes);
        bool cluster = spikes >= ClusterSpikes;
        bool early = s.Short!.P99FrameTimeMs > 0 && s.Recent!.P99FrameTimeMs > 0 && s.Short.SampleCount >= 60 &&
                     s.Short.P99FrameTimeMs >= s.Recent.P99FrameTimeMs * EarlyP99Ratio &&
                     s.Short.P99FrameTimeMs - s.Recent.P99FrameTimeMs >= EarlyP99MinDeltaMs;
        if (!cluster && !early) { _armed = null; return; }

        // ---------------------------------------------------------------- pressure signals
        double jumpCores = CpuJump(s);
        bool cpu = jumpCores >= CpuJumpCores && (s.TotalCpuPercent ?? 0) >= MinTotalCpuPercent;
        bool disk = (s.DiskLatencyMs ?? 0) >= DiskLatencyMs || (s.DiskBusyPercent ?? 0) >= DiskBusyPercent;
        bool mem = (s.HardFaultsPerSec ?? 0) >= HardFaultsPerSec;
        bool blocked = (s.DpcIsrPercent ?? 0) >= DpcBlockPercent || (s.VramPercent ?? 0) >= VramBlockPercent;
        if (blocked)
        {
            _armed = null;
            if (s.Time - _lastBlockedNote > TimeSpan.FromMinutes(2) && (cpu || disk || mem))
            {
                _lastBlockedNote = s.Time;
                Note((s.DpcIsrPercent ?? 0) >= DpcBlockPercent
                    ? "Echtzeit: Ruckler fallen mit hoher Treiber-Interrupt-Last (DPC/ISR) zusammen – Ursache nicht eindeutig, kein Eingriff."
                    : "Echtzeit: Ruckler bei fast vollem Grafikspeicher – hilft nur eine niedrigere Texturstufe im Spiel, kein Eingriff.");
            }
            return;
        }
        if (!cpu && !disk && !mem) { _armed = null; return; }
        if (s.Time < _backoffUntil || s.Time - _lastAction < MinActionSpacing) { _armed = null; return; }

        var game = s.Game;
        if (_armed is null)
        {
            // first tick of the condition: reference snapshot – the culprit is identified on the next tick
            _armed = new Armed(s.Time, s.Time, ToMap(_probe.Snapshot(game.Pid)), cluster, jumpCores);
            return;
        }

        // ---------------------------------------------------------------- confirmed: find exactly one culprit
        var armed = _armed;
        _armed = null;
        var now = _probe.Snapshot(game.Pid);
        double dt = Math.Max(0.25, (s.Time - armed.SnapshotTime).TotalSeconds);
        var deltas = new List<(ProcessCounters P, double Cores, double MbPerSec, double GrowthMb)>();
        foreach (var p in now)
        {
            if (!armed.Snapshot.TryGetValue((p.Pid, p.Start), out var a)) continue;
            double cores = Math.Max(0, p.Cpu100ns - a.Cpu100ns) / 1e7 / dt;
            double mbps = p.IoBytes >= a.IoBytes ? (p.IoBytes - a.IoBytes) / 1048576.0 / dt : 0;
            deltas.Add((p, cores, mbps, p.PrivateMb - a.PrivateMb));
        }

        var found = new List<(RealtimeCause Cause, ProcessCounters P, double Load)>();
        if (cpu && Lead(deltas.Select(d => (d.P, d.Cores)), Math.Max(CpuCulpritCores, CpuCulpritShareOfJump * Math.Max(jumpCores, armed.JumpCores))) is { } c)
            found.Add((RealtimeCause.Cpu, c.P, c.Load));
        if (disk && Lead(deltas.Select(d => (d.P, d.MbPerSec)), DiskCulpritMbPerSec) is { } d1)
            found.Add((RealtimeCause.Disk, d1.P, d1.Load));
        if (mem && Lead(deltas.Select(d => (d.P, d.GrowthMb)), MemoryCulpritGrowthMb) is { } m)
            found.Add((RealtimeCause.Memory, m.P, m.Load));

        if (found.Count == 0) { Skip(null, "kein einzelner Prozess eindeutig verantwortlich"); return; }
        if (found.Select(f => f.P.Pid).Distinct().Count() > 1)
        {
            Skip(null, "mehrere mögliche Verursacher gleichzeitig – keine eindeutige Zuordnung");
            return;
        }
        // same process for several signals: disk action also lowers memory priority; CPU wins over memory
        var pick = found.FirstOrDefault(f => f.Cause == RealtimeCause.Disk) is { P.Pid: > 0 } fd ? fd
                 : found.FirstOrDefault(f => f.Cause == RealtimeCause.Cpu) is { P.Pid: > 0 } fc ? fc
                 : found[0];

        var proc = pick.P;
        var keptSame = _kept.FirstOrDefault(k => k.Pid == proc.Pid && k.Start == proc.Start);
        if (keptSame is not null)
        {
            // already throttled by us and still the culprit of the same kind of stutter → the measure does not help (anymore)
            _act.Revert(keptSame.ActionId);
            _act.OnSystemStateChanged();
            _kept.Remove(keptSame);
            _reverted++;
            _cooldown[(proc.Pid, proc.Start, keptSame.Cause)] = s.Time + ProcessCooldown;
            Note($"Echtzeit: {keptSame.Name} verursacht trotz Drosselung erneut Ruckler – Maßnahme unwirksam, zurückgenommen.");
            _lastAction = s.Time;
            return;
        }
        if (_kept.Count >= MaxKept) { Skip(proc.Name, "Höchstzahl gehaltener Echtzeit-Maßnahmen erreicht"); return; }
        if (_cooldown.TryGetValue((proc.Pid, proc.Start, pick.Cause), out var until) && s.Time < until)
        {
            Skip(proc.Name, "nach einer wirkungslosen Maßnahme noch in der Sperrzeit"); return;
        }
        if (_applications.GetValueOrDefault((proc.Pid, proc.Start)) >= MaxApplicationsPerProcess)
        {
            Skip(proc.Name, "schon zweimal versucht"); return;
        }
        if (!_act.IsEligible(proc.Pid, game, out string name)) { Skip(proc.Name, "geschützter oder ausgenommener Prozess"); return; }
        if (_act.HasPendingChanges(proc.Pid, proc.Start)) { Skip(name, "bereits von der Adaptive Core Engine angepasst"); return; }

        string? actionId = _act.Apply(pick.Cause, proc.Pid, game);
        _lastAction = s.Time;
        _applications[(proc.Pid, proc.Start)] = _applications.GetValueOrDefault((proc.Pid, proc.Start)) + 1;
        if (actionId is null)
        {
            _cooldown[(proc.Pid, proc.Start, pick.Cause)] = s.Time + ProcessCooldown;
            Skip(name, "Änderung nicht möglich");
            return;
        }
        _act.OnSystemStateChanged();
        _applied++;
        double reactionMs = (s.Time - armed.Onset + _tick).TotalMilliseconds;
        _reactionsMs.Add(Math.Round(reactionMs));
        if (_reactionsMs.Count > 50) _reactionsMs.RemoveAt(0);

        var shortStats = s.Short!;
        _pending = new Pending
        {
            Cause = pick.Cause, Pid = proc.Pid, Start = proc.Start, Name = name, ActionId = actionId, AppliedAt = s.Time,
            Cluster = armed.Cluster || cluster,
            DisturbSpikesPerMin = spikes * 60.0 / Math.Max(1, Math.Min(ClusterTicks, _history.Count)),
            DisturbP99 = shortStats.P99FrameTimeMs, DisturbFps = shortStats.Fps, CulpritLoad = pick.Load
        };
        Note($"Echtzeit: {(armed.Cluster || cluster ? "Ruckler" : "beginnende Frametime-Spitzen")} durch {Describe(pick.Cause, name, pick.Load)} – " +
             $"{Measure(pick.Cause)} nach {Ms(reactionMs)}. Wirkung wird {VerifyWindow.TotalSeconds:F0} s lang geprüft.");
    }

    // ==================================================================== verification
    private void Verify(RealtimeSignals s, Pending p)
    {
        var elapsed = s.Time - p.AppliedAt;
        if (elapsed < Settle) return;
        if (p.VerifyStart is null)
        {
            p.VerifyStart = s.Time;
            p.VerifyCounters = _probe.Snapshot(s.Game!.Pid).FirstOrDefault(c => c.Pid == p.Pid && c.Start == p.Start) is { Pid: > 0 } c ? c : null;
            return;
        }
        if (s.Time - p.VerifyStart.Value < VerifyWindow) return;

        var window = s.Time - p.VerifyStart.Value;
        var post = s.Window(window);
        var end = _probe.Snapshot(s.Game!.Pid).FirstOrDefault(c => c.Pid == p.Pid && c.Start == p.Start);
        double dt = Math.Max(0.5, window.TotalSeconds);

        string? inconclusive = null;
        if (!s.GameForeground) inconclusive = "Spiel war im Hintergrund";
        else if (post is null || post.SampleCount < MinFramesPerTick * dt) inconclusive = "zu wenige Frames";
        else if (post.MaxFrameTimeMs >= HitchMs) inconclusive = "Ladepause während der Prüfung";
        else if (p.VerifyCounters is not { } a || end.Pid == 0) inconclusive = "Prozess wurde beendet";
        else
        {
            double load = p.Cause switch
            {
                RealtimeCause.Cpu => Math.Max(0, end.Cpu100ns - a.Cpu100ns) / 1e7 / dt,
                RealtimeCause.Disk => end.IoBytes >= a.IoBytes ? (end.IoBytes - a.IoBytes) / 1048576.0 / dt : 0,
                _ => end.PrivateMb
            };
            bool stillActive = p.Cause switch
            {
                RealtimeCause.Cpu => load >= Math.Min(0.25, 0.3 * p.CulpritLoad),
                RealtimeCause.Disk => load >= Math.Min(1.0, 0.3 * p.CulpritLoad),
                _ => true   // memory: the process still exists and keeps its memory
            };
            if (!stillActive) inconclusive = "Last des Prozesses endete von selbst – Wirkung nicht nachweisbar";
        }

        bool keep = false;
        string verdict;
        if (inconclusive is not null) verdict = inconclusive;
        else
        {
            bool better = p.Cluster
                ? post!.SpikesPerMinute <= 0.5 * p.DisturbSpikesPerMin && post.P99FrameTimeMs <= 0.9 * p.DisturbP99
                : post!.P99FrameTimeMs <= 0.85 * p.DisturbP99;
            bool fpsOk = p.DisturbFps <= 0 || post.Fps >= p.DisturbFps * 0.97;
            keep = better && fpsOk;
            verdict = $"P99 {F1(p.DisturbP99)} → {F1(post.P99FrameTimeMs)} ms, Ruckler {F0(p.DisturbSpikesPerMin)} → {F0(post.SpikesPerMinute)}/min, " +
                      $"FPS {F0(p.DisturbFps)} → {F0(post.Fps)}";
        }

        _pending = null;
        if (keep)
        {
            _kept.Add(new KeptAction(p.Pid, p.Start, p.Name, p.Cause, p.ActionId));
            _keptCount++;
            _revertsInRow = 0;
            Note($"Echtzeit: {Measure(p.Cause)} für {p.Name} wirkt ({verdict}) – bleibt bis zum Ende des Boosts.");
            return;
        }
        _act.Revert(p.ActionId);
        _act.OnSystemStateChanged();
        _reverted++;
        _cooldown[(p.Pid, p.Start, p.Cause)] = s.Time + ProcessCooldown;
        if (++_revertsInRow >= BackoffAfterReverts)
        {
            _backoffUntil = s.Time + Backoff;
            _revertsInRow = 0;
            Note($"Echtzeit: {BackoffAfterReverts} Maßnahmen in Folge ohne Wirkung – Echtzeit-Eingriffe pausieren {Backoff.TotalMinutes:F0} Minuten.");
        }
        Note($"Echtzeit: {Measure(p.Cause)} für {p.Name} zurückgenommen – {(inconclusive is null ? "keine messbare Verbesserung (" + verdict + ")" : verdict)}.");
    }

    // ==================================================================== helpers
    private double CpuJump(RealtimeSignals s)
    {
        if (s.BackgroundCpuPercent is not double now) return 0;
        // reference: median background load of the ticks before the last two (the jump itself is excluded)
        var before = _history.Take(Math.Max(0, _history.Count - 2)).Select(t => t.Background).OfType<double>().ToList();
        if (before.Count < 3) return 0;
        double baseline = Median(before);
        return Math.Max(0, now - baseline) / 100.0 * _logicalCpus;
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
        _ => "Speicherdruck"
    };

    private static string Measure(RealtimeCause c) => c switch
    {
        RealtimeCause.Cpu => "EcoQoS und niedrigere Priorität",
        RealtimeCause.Disk => "niedrigere CPU- und Speicherpriorität",
        _ => "niedrigere Speicherpriorität"
    };

    private static string Describe(RealtimeCause c, string name, double load) => c switch
    {
        RealtimeCause.Cpu => $"plötzliche CPU-Last von {name} ({F1(load)} Kerne)",
        RealtimeCause.Disk => $"Datenträgerzugriffe von {name} ({F1(load)} MB/s)",
        _ => $"Speicherwachstum von {name} (+{F0(load)} MB) bei Auslagerung"
    };

    private static string Ms(double ms) => ms < 10000 ? $"{ms.ToString("F0", De)} ms" : $"{(ms / 1000).ToString("F1", De)} s";
    private static string F0(double v) => v.ToString("F0", De);
    private static string F1(double v) => v.ToString("F1", De);
}
