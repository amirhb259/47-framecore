using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using ZenkaiBooster.Optimization;

namespace ZenkaiBooster.Adaptive;

/// <summary>
/// Aggregates the kernel scheduler events of one capture window into <see cref="SchedulerStats"/>.
/// Inputs are primitives (fed by the ETW adapter in <see cref="KernelSchedulerMonitor"/>, or by tests with synthetic
/// sequences). Timestamps are milliseconds on any monotonic clock.
/// <para>Hot path: every handler does a few dictionary lookups on preallocated collections and allocates nothing once
/// the collections have grown (struct values are updated in place via <see cref="CollectionsMarshal"/>). Everything at
/// process level (thread → pid, names, hot threads) is resolved once in <see cref="BuildStats"/>, so out-of-order rundown
/// events do not matter. Not thread-safe: one producer thread, <see cref="BuildStats"/> after the producer finished.</para>
/// Definitions:
/// <list type="bullet">
/// <item>Involuntary preemption: a game thread is switched out while still runnable (Ready/Running/DeferredReady) and
/// the incoming thread belongs to another process.</item>
/// <item>Ready latency: ReadyThread of a game thread → its next switch-in.</item>
/// <item>Contender: time other processes' threads ran on a CPU from which a <i>hot</i> game thread (≥ 10 % of one core,
/// top 4) was preempted, until that game thread ran again or the CPU went idle.</item>
/// </list>
/// </summary>
public sealed class SchedulerWindowAggregator
{
    // KTHREAD_STATE values of the switched-out thread that mean "still runnable" (= preempted, not waiting).
    public const int StateReady = 1, StateRunning = 2, StateWaiting = 5, StateDeferredReady = 7;
    private const double MaxPlausibleIntervalMs = 10_000;
    private const double MaxPlausibleLatencyMs = 1_000;
    private const double HotThreadMinShare = 0.10;
    private const int MaxHotThreads = 4;
    private const int MaxContenders = 8;
    private const int MaxDrivers = 6;
    public const double MinWindowMs = 500;

    private struct GameThread
    {
        public double RunMs;
        public double ReadyTs;
        public bool HasReady;
        public double LastSwitchIn;
    }

    private struct RoutineAcc
    {
        public double DpcMs, IsrMs, MaxDpcMs, MaxIsrMs;
    }

    private readonly int _gamePid;
    private readonly bool _resolveFromSystem;
    private readonly Dictionary<int, GameThread> _game = new(256);
    private readonly Dictionary<int, int> _tidToPid = new(8192);
    private readonly Dictionary<int, string> _pidName = new(512);
    private readonly Dictionary<long, double> _stolen = new(256);      // (victim game tid << 32 | contender tid) → ms
    private readonly Dictionary<int, int> _preemptors = new(256);      // preempting tid → count
    private readonly Dictionary<ulong, RoutineAcc> _routines = new(512);
    private readonly List<(ulong Base, ulong Size, string Name)> _images = new();
    private readonly LatencyHistogram _ready = new();

    private int[] _cpuTid;
    private double[] _cpuSince;
    private int[] _cpuVictim;          // game thread preempted on this CPU and still waiting (0 = none)
    private double[] _cpuIntMs;

    private double _firstTs = double.NaN;
    private double _lastTs = double.NaN;
    private long _gameSwitchIns;

    /// <param name="gamePid">Process whose threads are analysed.</param>
    /// <param name="logicalProcessors">Initial CPU array size (grows on demand).</param>
    /// <param name="resolveUnknownFromSystem">
    /// Resolve thread owners / process names missing from the event stream via Toolhelp32 / QueryFullProcessImageName
    /// (false for synthetic tests).
    /// </param>
    public SchedulerWindowAggregator(int gamePid, int logicalProcessors, bool resolveUnknownFromSystem = true)
    {
        _gamePid = gamePid;
        _resolveFromSystem = resolveUnknownFromSystem;
        int n = Math.Max(1, logicalProcessors);
        _cpuTid = new int[n];
        _cpuSince = new double[n];
        _cpuVictim = new int[n];
        _cpuIntMs = new double[n];
        Array.Fill(_cpuTid, -1);
        Array.Fill(_cpuSince, double.NaN);
    }

    /// <summary>At least <see cref="MinWindowMs"/> between the first context switch and the last event.</summary>
    public bool HasUsableWindow => !double.IsNaN(_firstTs) && _lastTs - _firstTs >= MinWindowMs;

    /// <summary>Kernel images seen in the window (only when the producer forwards image events).</summary>
    public IReadOnlyList<(ulong Base, ulong Size, string Name)> KernelImages => _images;

    public void SeedGameThreads(IEnumerable<int>? tids)
    {
        if (tids == null) return;
        foreach (int tid in tids)
        {
            if (tid <= 0) continue;
            CollectionsMarshal.GetValueRefOrAddDefault(_game, tid, out _);
            _tidToPid[tid] = _gamePid;
        }
    }

    // ---------------------------------------------------------------- hot path
    public void OnContextSwitch(int cpu, double timeMs, int oldTid, int newTid, int oldThreadState)
    {
        if ((uint)cpu >= (uint)_cpuTid.Length && !GrowCpus(cpu)) return;
        if (double.IsNaN(_firstTs)) _firstTs = timeMs;
        if (!(timeMs <= _lastTs)) _lastTs = timeMs;

        // 1) Account the slice that just ended on this CPU (only if we saw its start).
        double since = _cpuSince[cpu];
        if (!double.IsNaN(since) && _cpuTid[cpu] == oldTid && oldTid != 0)
        {
            double dt = timeMs - since;
            if (dt > 0 && dt < MaxPlausibleIntervalMs)
            {
                ref GameThread og = ref CollectionsMarshal.GetValueRefOrNullRef(_game, oldTid);
                if (!Unsafe.IsNullRef(ref og)) og.RunMs += dt;
                else
                {
                    int victim = _cpuVictim[cpu];
                    if (victim != 0)
                    {
                        long key = ((long)victim << 32) | (uint)oldTid;
                        CollectionsMarshal.GetValueRefOrAddDefault(_stolen, key, out _) += dt;
                    }
                }
            }
        }
        _cpuTid[cpu] = newTid;
        _cpuSince[cpu] = timeMs;

        bool oldGame = oldTid != 0 && _game.ContainsKey(oldTid);
        ref GameThread ng = ref newTid != 0
            ? ref CollectionsMarshal.GetValueRefOrNullRef(_game, newTid)
            : ref Unsafe.NullRef<GameThread>();
        bool newGame = !Unsafe.IsNullRef(ref ng);

        // 2) Involuntary preemption by another process's thread.
        if (oldGame && !newGame && newTid != 0
            && oldThreadState is StateReady or StateRunning or StateDeferredReady)
        {
            CollectionsMarshal.GetValueRefOrAddDefault(_preemptors, newTid, out _)++;
            _cpuVictim[cpu] = oldTid;
        }
        if (newTid == 0) _cpuVictim[cpu] = 0; // CPU idles → it keeps nobody waiting

        // 3) Game thread gets a CPU: close steal windows waiting for it, measure ready latency.
        if (newGame)
        {
            _gameSwitchIns++;
            int[] victims = _cpuVictim;
            victims[cpu] = 0;
            for (int c = 0; c < victims.Length; c++)
                if (victims[c] == newTid) victims[c] = 0;

            if (ng.HasReady)
            {
                double lat = timeMs - ng.ReadyTs;
                if (lat >= 0 && lat < MaxPlausibleLatencyMs) _ready.AddMicroseconds(lat * 1000.0);
                ng.HasReady = false;
            }
            ng.LastSwitchIn = timeMs;
        }
    }

    public void OnReadyThread(double timeMs, int tid)
    {
        ref GameThread g = ref CollectionsMarshal.GetValueRefOrNullRef(_game, tid);
        if (Unsafe.IsNullRef(ref g)) return;
        if (!(timeMs <= _lastTs)) _lastTs = timeMs;
        // Real-time buffers of different CPUs can arrive out of order: a ready event older than the last switch-in
        // belongs to an already completed interval → ignore it instead of producing a bogus latency later.
        if (timeMs < g.LastSwitchIn) return;
        g.ReadyTs = timeMs;
        g.HasReady = true;
    }

    public void OnInterrupt(int cpu, ulong routine, double durationMs, bool isr)
    {
        if (!(durationMs >= 0) || durationMs > MaxPlausibleLatencyMs) return;
        if ((uint)cpu >= (uint)_cpuTid.Length && !GrowCpus(cpu)) return;
        _cpuIntMs[cpu] += durationMs;
        ref RoutineAcc r = ref CollectionsMarshal.GetValueRefOrAddDefault(_routines, routine, out _);
        if (isr)
        {
            r.IsrMs += durationMs;
            if (durationMs > r.MaxIsrMs) r.MaxIsrMs = durationMs;
        }
        else
        {
            r.DpcMs += durationMs;
            if (durationMs > r.MaxDpcMs) r.MaxDpcMs = durationMs;
        }
    }

    // ---------------------------------------------------------------- rundown / lifetime
    public void OnThreadStart(int tid, int pid)
    {
        if (tid <= 0) return;
        _tidToPid[tid] = pid;
        if (pid == _gamePid) CollectionsMarshal.GetValueRefOrAddDefault(_game, tid, out _);
    }

    public void OnThreadEnd(int tid, int pid)
    {
        if (tid > 0) _tidToPid[tid] = pid;
    }

    public void OnProcess(int pid, string? imageFileName)
    {
        if (pid <= 0 || string.IsNullOrEmpty(imageFileName) || _pidName.ContainsKey(pid)) return;
        _pidName[pid] = BoosterConfig.StripExe(Path.GetFileName(imageFileName));
    }

    public void OnKernelImage(ulong imageBase, ulong size, string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return;
        _images.Add((imageBase, size, Path.GetFileName(fileName)));
    }

    private bool GrowCpus(int cpu)
    {
        if (cpu < 0 || cpu >= 2048) return false;
        int n = cpu + 1;
        int old = _cpuTid.Length;
        Array.Resize(ref _cpuTid, n);
        Array.Resize(ref _cpuSince, n);
        Array.Resize(ref _cpuVictim, n);
        Array.Resize(ref _cpuIntMs, n);
        for (int i = old; i < n; i++) { _cpuTid[i] = -1; _cpuSince[i] = double.NaN; }
        return true;
    }

    // ---------------------------------------------------------------- result
    /// <param name="resolveDriver">Kernel routine address → module name (null = unknown).</param>
    /// <param name="eventsLost">Lost ETW events (reported in <see cref="SchedulerStats.Error"/> as a note).</param>
    /// <param name="logicalProcessors">Denominator for the machine-wide DPC/ISR share.</param>
    public SchedulerStats BuildStats(Func<ulong, string?>? resolveDriver, int eventsLost, int logicalProcessors)
    {
        if (!HasUsableWindow)
            return KernelSchedulerMonitor.Unavailable("Zu wenige Kernel-Ereignisse empfangen – Fenster verworfen.");

        double windowMs = _lastTs - _firstTs;
        double sec = windowMs / 1000.0;

        // thread → process for every thread we need (rundown map first, then one Toolhelp snapshot for the rest)
        if (_resolveFromSystem)
        {
            var needed = new HashSet<int>();
            foreach (int tid in _preemptors.Keys) needed.Add(tid);
            foreach (long key in _stolen.Keys) needed.Add(unchecked((int)(key & 0xFFFFFFFF)));
            needed.RemoveWhere(t => _tidToPid.ContainsKey(t));
            if (needed.Count > 0)
            {
                var owners = OptimizationNative.GetThreadOwners(needed, out _);
                if (owners != null)
                    foreach (var (tid, pid) in owners) _tidToPid[tid] = pid;
            }
        }
        int PidOf(int tid) => _tidToPid.TryGetValue(tid, out int p) ? p : -1;

        // preemptions by threads of OTHER processes (unknown owner counts as foreign; idle/pid 0 never preempts)
        long preemptions = 0;
        foreach (var (tid, count) in _preemptors)
        {
            int pid = PidOf(tid);
            if (pid != _gamePid && pid != 0) preemptions += count;
        }

        // hot game threads: ≥ 10 % of one core, top 4 (fallback: the busiest one)
        var byRun = _game.Where(kv => kv.Value.RunMs > 0).OrderByDescending(kv => kv.Value.RunMs).ToList();
        var hot = byRun.Where(kv => kv.Value.RunMs >= HotThreadMinShare * windowMs).Take(MaxHotThreads).Select(kv => kv.Key).ToHashSet();
        if (hot.Count == 0 && byRun.Count > 0) hot.Add(byRun[0].Key);

        var stolenByPid = new Dictionary<int, double>();
        foreach (var (key, ms) in _stolen)
        {
            int victim = unchecked((int)(key >> 32));
            if (!hot.Contains(victim)) continue;
            int pid = PidOf(unchecked((int)(key & 0xFFFFFFFF)));
            if (pid <= 0 || pid == _gamePid) continue;
            CollectionsMarshal.GetValueRefOrAddDefault(stolenByPid, pid, out _) += ms;
        }
        var contenders = stolenByPid
            .Select(kv => (Pid: kv.Key, MsPerSec: kv.Value / sec))
            .Where(x => x.MsPerSec >= 0.05)
            .OrderByDescending(x => x.MsPerSec)
            .Take(MaxContenders)
            .Select(x => new ContentionSample(NameOf(x.Pid), x.Pid, Math.Round(x.MsPerSec, 2),
                Math.Round(Math.Min(100, x.MsPerSec / 10.0), 2)))   // ms/s of one core → % of that core
            .ToList();

        // DPC/ISR share
        int cpuCount = Math.Max(1, logicalProcessors);
        double totalIntMs = 0, maxCpuMs = 0;
        foreach (double ms in _cpuIntMs)
        {
            totalIntMs += ms;
            if (ms > maxCpuMs) maxCpuMs = ms;
        }

        // drivers
        var perModule = new Dictionary<string, RoutineAcc>(StringComparer.OrdinalIgnoreCase);
        foreach (var (routine, acc) in _routines)
        {
            string module = resolveDriver?.Invoke(routine) ?? "Unbekanntes Kernelmodul";
            ref RoutineAcc m = ref CollectionsMarshal.GetValueRefOrAddDefault(perModule, module, out _);
            m.DpcMs += acc.DpcMs;
            m.IsrMs += acc.IsrMs;
            m.MaxDpcMs = Math.Max(m.MaxDpcMs, acc.MaxDpcMs);
            m.MaxIsrMs = Math.Max(m.MaxIsrMs, acc.MaxIsrMs);
        }
        var drivers = perModule
            .Where(kv => kv.Value.DpcMs + kv.Value.IsrMs > 0)
            .OrderByDescending(kv => kv.Value.DpcMs + kv.Value.IsrMs)
            .Take(MaxDrivers)
            .Select(kv => new DriverLatency(kv.Key,
                Math.Round(kv.Value.DpcMs / sec, 3), Math.Round(kv.Value.IsrMs / sec, 3),
                Math.Round(kv.Value.MaxDpcMs * 1000.0, 1), Math.Round(kv.Value.MaxIsrMs * 1000.0, 1)))
            .ToList();

        string? note = null;
        if (_game.Count == 0) note = "Keine Threads des Spiels gefunden.";
        else if (_gameSwitchIns == 0) note = "Das Spiel war im Messfenster nicht aktiv.";
        if (eventsLost > 0) note = (note == null ? "" : note + " ") + $"{eventsLost} Ereignisse verloren.";

        return new SchedulerStats(
            DateTime.UtcNow,
            Math.Round(sec, 3),
            true,
            note,
            Math.Round(_gameSwitchIns / sec, 1),
            Math.Round(preemptions / sec, 1),
            Math.Round(_ready.QuantileMicroseconds(0.50), 1),
            Math.Round(_ready.QuantileMicroseconds(0.99), 1),
            Math.Round(totalIntMs / (windowMs * cpuCount) * 100.0, 3),
            Math.Round(maxCpuMs / windowMs * 100.0, 3),
            contenders,
            drivers);
    }

    private string NameOf(int pid)
    {
        if (_pidName.TryGetValue(pid, out string? n) && n.Length > 0) return n;
        if (pid == 4) return "System";
        if (_resolveFromSystem)
        {
            string? path = OptimizationNative.GetImagePath(pid);
            if (path != null) return BoosterConfig.StripExe(Path.GetFileName(path));
        }
        return $"PID {pid}";
    }
}
