using System.IO;
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Optimization;

/// <summary>
/// Resource-friendly measurement of background processes that compete with the game during a boost session: CPU time
/// (GetProcessTimes), working-set size and growth (GetProcessMemoryInfo), I/O transfer (GetProcessIoCounters) and –
/// only once a caller asked for GPU contenders – per-process GPU engine utilization (PDH "GPU Engine").
/// <para>
/// Cost model: one EnumProcesses + one OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) and 1–3 cheap queries per process and
/// scan; the image name, session and never-touch verdict are resolved once per process instance (pid + creation time) and
/// cached, ineligible processes are skipped after one GetProcessTimes. The scan interval adapts: 5 s while the contender
/// picture changes (new programs, load jumps), doubling up to 30 s while it is stable. Nothing runs outside a session –
/// <see cref="Start"/> / <see cref="Stop"/> are driven by the boost session. Never throws to callers.
/// </para>
/// </summary>
internal sealed class ContenderMonitor : IDisposable
{
    private const string Src = "Background";
    internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(30);

    /// <summary>Minimum load for a process to count as a contender at all (snapshot filter).</summary>
    internal const double CpuThresholdPercent = 1.0;          // % of one logical processor
    internal const double ConfiguredCpuThresholdPercent = 0.2;
    internal const double DiskThresholdMbPerSec = 0.5;
    internal const double GrowthThresholdMbPerMin = 5.0;
    internal const double LargeWorkingSetMb = 500.0;
    internal const double GpuThresholdPercent = 2.0;

    private readonly BoosterConfig _cfg;
    private readonly object _scanLock = new();
    private readonly object _stateLock = new();
    private readonly Dictionary<(int Pid, long Start), Tracked> _tracked = new();
    private uint[] _pidBuffer = new uint[1024];
    private readonly char[] _pathBuffer = new char[1024];

    private Timer? _timer;
    private GameProcessInfo? _game;
    private long _startFileTime;
    private TimeSpan _interval = MinInterval;
    private bool _running;
    private bool _gpuRequested;
    private GpuProcessSampler? _gpu;
    private IReadOnlyList<ContenderInfo> _snapshot = Array.Empty<ContenderInfo>();
    private HashSet<int> _lastTop = new();

    public ContenderMonitor(BoosterConfig cfg) => _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));

    /// <summary>True between <see cref="Start"/> and <see cref="Stop"/>.</summary>
    public bool IsRunning
    {
        get { lock (_stateLock) return _running; }
    }

    /// <summary>Current scan interval (adaptive, 5–30 s).</summary>
    public TimeSpan CurrentInterval
    {
        get { lock (_stateLock) return _interval; }
    }

    /// <summary>Starts (or retargets) monitoring for a game instance. The first scan only takes reference samples.</summary>
    public void Start(GameProcessInfo game)
    {
        try
        {
            lock (_stateLock)
            {
                _game = game;
                if (_running) return;
                _running = true;
                _interval = MinInterval;
                _startFileTime = DateTime.UtcNow.ToFileTimeUtc();
                _timer = new Timer(_ => OnTimer(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
            Log.Info(Src, "Hintergrund-Messung gestartet (CPU, Arbeitsspeicher, E/A; Intervall 5–30 s, adaptiv).");
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Hintergrund-Messung konnte nicht gestartet werden", ex);
        }
    }

    /// <summary>Stops monitoring and releases every query (PDH included). Idempotent.</summary>
    public void Stop()
    {
        Timer? timer;
        lock (_stateLock)
        {
            if (!_running) return;
            _running = false;
            timer = _timer;
            _timer = null;
            _snapshot = Array.Empty<ContenderInfo>();
        }
        try { timer?.Dispose(); } catch { /* already disposed */ }
        // A scan in flight finishes first (it checks _running before publishing).
        lock (_scanLock)
        {
            _tracked.Clear();
            _lastTop.Clear();
            _gpu?.Dispose();
            _gpu = null;
        }
        Log.Info(Src, "Hintergrund-Messung beendet.");
    }

    public void Dispose() => Stop();

    /// <summary>
    /// The measured contenders for one resource, strongest first (at most <paramref name="max"/>). Reads the last
    /// published snapshot only – no system calls. The first request for <see cref="ResourceKind.Gpu"/> switches GPU
    /// sampling on for the rest of the session (values appear after the next scan).
    /// </summary>
    public IReadOnlyList<ContenderInfo> GetContenders(ResourceKind kind, int max)
    {
        IReadOnlyList<ContenderInfo> snap;
        lock (_stateLock)
        {
            if (kind == ResourceKind.Gpu && !_gpuRequested && _running)
            {
                _gpuRequested = true;
                RescheduleLocked(MinInterval);
            }
            snap = _snapshot;
        }
        return Rank(snap, kind, max);
    }

    /// <summary>Pure ranking/filter of a snapshot for one resource (unit-tested).</summary>
    internal static IReadOnlyList<ContenderInfo> Rank(IEnumerable<ContenderInfo> snapshot, ResourceKind kind, int max)
    {
        if (snapshot is null || max <= 0) return Array.Empty<ContenderInfo>();
        IOrderedEnumerable<ContenderInfo> q = kind switch
        {
            ResourceKind.Cpu => snapshot
                .Where(c => c.CpuPercent >= (c.IsConfigured ? ConfiguredCpuThresholdPercent : CpuThresholdPercent))
                .OrderByDescending(c => c.CpuPercent),
            ResourceKind.Memory => snapshot
                .Where(c => c.WorkingSetGrowthMbPerMin >= GrowthThresholdMbPerMin || c.WorkingSetMb >= LargeWorkingSetMb)
                .OrderByDescending(c => Math.Max(0, c.WorkingSetGrowthMbPerMin))
                .ThenByDescending(c => c.WorkingSetMb),
            ResourceKind.DiskIo => snapshot
                .Where(c => c.DiskMbPerSec >= DiskThresholdMbPerSec)
                .OrderByDescending(c => c.DiskMbPerSec),
            ResourceKind.Gpu => snapshot
                .Where(c => c.GpuPercent is >= GpuThresholdPercent)
                .OrderByDescending(c => c.GpuPercent),
            _ => snapshot.Where(_ => false).OrderBy(c => c.Pid)
        };
        return q.ThenByDescending(c => c.IsConfigured).ThenBy(c => c.Pid).Take(max).ToList();
    }

    /// <summary>Adaptive scan interval: back to the minimum on change, otherwise doubled up to the maximum.</summary>
    internal static TimeSpan NextInterval(TimeSpan current, bool changed)
    {
        if (changed) return MinInterval;
        var next = TimeSpan.FromTicks(Math.Max(current.Ticks, MinInterval.Ticks) * 2);
        return next > MaxInterval ? MaxInterval : next;
    }

    /// <summary>
    /// Rates between two samples (pure, unit-tested): CPU in % of one logical processor, I/O in MB/s, working-set growth
    /// in MB/min. Null when the samples are not usable (no time passed, counters went backwards = different instance).
    /// </summary>
    internal static (double CpuPercent, double IoMbPerSec, double GrowthMbPerMin)? ComputeRates(
        long prevCpu100ns, ulong prevIoBytes, ulong prevWsBytes, long prevTickMs,
        long cpu100ns, ulong ioBytes, ulong wsBytes, long tickMs)
    {
        long dtMs = tickMs - prevTickMs;
        if (dtMs <= 0 || cpu100ns < prevCpu100ns || ioBytes < prevIoBytes) return null;
        double seconds = dtMs / 1000.0;
        double cpuPercent = (cpu100ns - prevCpu100ns) / 10_000.0 / dtMs * 100.0;
        double io = (ioBytes - prevIoBytes) / 1048576.0 / seconds;
        double growth = ((double)wsBytes - prevWsBytes) / 1048576.0 / (seconds / 60.0);
        return (Math.Round(cpuPercent, 2), Math.Round(io, 3), Math.Round(growth, 2));
    }

    // ------------------------------------------------------------------ scanning

    /// <summary>One synchronous scan outside the timer (tests, diagnostics). No-op while not running.</summary>
    internal void ScanNow()
    {
        lock (_scanLock)
        {
            if (IsRunning) Scan();
        }
    }

    private void OnTimer()
    {
        if (!Monitor.TryEnter(_scanLock)) return; // previous scan still running – skip, it reschedules
        try
        {
            if (!IsRunning) return;
            bool changed = Scan();
            lock (_stateLock)
            {
                if (!_running) return;
                _interval = NextInterval(_interval, changed);
                RescheduleLocked(_interval);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Hintergrund-Messung fehlgeschlagen", ex);
            lock (_stateLock)
            {
                if (_running) RescheduleLocked(MaxInterval);
            }
        }
        finally
        {
            Monitor.Exit(_scanLock);
        }
    }

    private void RescheduleLocked(TimeSpan due)
    {
        try { _timer?.Change(due, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { /* stopped concurrently */ }
    }

    /// <summary>One scan; caller holds _scanLock. Returns true when the contender picture changed.</summary>
    private bool Scan()
    {
        GameProcessInfo? game;
        bool gpuWanted;
        lock (_stateLock)
        {
            game = _game;
            gpuWanted = _gpuRequested;
        }

        uint count = EnumerateProcesses();
        long tick = Environment.TickCount64;
        int ownPid = Environment.ProcessId;
        uint? mySession = CurrentSessionId;
        var seen = new HashSet<(int, long)>();
        var result = new List<ContenderInfo>();
        bool newLoad = false;

        IReadOnlyDictionary<int, double>? gpu = null;
        if (gpuWanted)
        {
            _gpu ??= new GpuProcessSampler();
            gpu = _gpu.Sample();
        }

        for (int i = 0; i < count; i++)
        {
            int pid = unchecked((int)_pidBuffer[i]);
            if (pid <= 4 || pid == ownPid || (game is not null && pid == game.Pid)) continue;

            using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h.IsInvalid) continue; // protected or already gone → never a candidate
            if (!GetProcessTimes(h, out long creation, out _, out long kernel, out long user) || creation == 0) continue;

            var key = (pid, creation);
            seen.Add(key);
            if (!_tracked.TryGetValue(key, out Tracked? t))
            {
                t = Classify(h, pid, creation, mySession);
                _tracked[key] = t;
            }
            if (!t.Eligible) continue;

            ulong io = GetProcessIoCounters(h, out IO_COUNTERS c) ? c.ReadTransferCount + c.WriteTransferCount : t.IoBytes;
            ulong ws = GetProcessMemoryInfo(h, out PROCESS_MEMORY_COUNTERS m, (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS>())
                ? (ulong)m.WorkingSetSize
                : t.WsBytes;
            long cpu = kernel + user;

            if (t.TickMs != 0)
            {
                var rates = ComputeRates(t.Cpu100ns, t.IoBytes, t.WsBytes, t.TickMs, cpu, io, ws, tick);
                if (rates is { } r)
                {
                    double? g = null;
                    if (gpu is not null) g = gpu.TryGetValue(pid, out double gv) ? Math.Round(gv, 1) : 0;
                    var info = new ContenderInfo(pid, t.Name, creation, r.CpuPercent, Math.Round(ws / 1048576.0, 1),
                        r.GrowthMbPerMin, r.IoMbPerSec, g, t.IsNew, t.Configured, t.FirstSeenUtc);
                    if (IsLoaded(info))
                    {
                        result.Add(info);
                        if (t.IsNew && !t.Announced)
                        {
                            t.Announced = true;
                            newLoad = true;
                            Log.Info(Src, $"Neu gestartetes Hintergrundprogramm mit Last erkannt: {t.Name} ({pid}) – " +
                                          $"CPU {r.CpuPercent:0.#} %, E/A {r.IoMbPerSec:0.##} MB/s.");
                        }
                    }
                }
            }
            t.Cpu100ns = cpu;
            t.IoBytes = io;
            t.WsBytes = ws;
            t.TickMs = tick;
        }

        foreach (var stale in _tracked.Keys.Where(k => !seen.Contains(k)).ToList())
            _tracked.Remove(stale);

        var top = new HashSet<int>(Rank(result, ResourceKind.Cpu, 5).Concat(Rank(result, ResourceKind.DiskIo, 3))
            .Concat(Rank(result, ResourceKind.Memory, 3)).Select(x => x.Pid));
        bool changed = newLoad || !top.SetEquals(_lastTop);
        _lastTop = top;

        lock (_stateLock)
        {
            if (_running) _snapshot = result;
        }
        return changed;
    }

    private static bool IsLoaded(ContenderInfo c) =>
        c.CpuPercent >= ConfiguredCpuThresholdPercent || c.DiskMbPerSec >= DiskThresholdMbPerSec / 5 ||
        c.WorkingSetGrowthMbPerMin >= GrowthThresholdMbPerMin || c.WorkingSetMb >= LargeWorkingSetMb ||
        c.GpuPercent is >= GpuThresholdPercent;

    private uint EnumerateProcesses()
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint bytes = (uint)(_pidBuffer.Length * sizeof(uint));
            if (!EnumProcesses(_pidBuffer, bytes, out uint returned)) return 0;
            if (returned < bytes) return returned / sizeof(uint);
            _pidBuffer = new uint[_pidBuffer.Length * 2]; // buffer full → there may be more
        }
        return (uint)_pidBuffer.Length;
    }

    /// <summary>Resolves name, session and protection once per process instance.</summary>
    private Tracked Classify(SafeKernelHandle h, int pid, long creation, uint? mySession)
    {
        var t = new Tracked { FirstSeenUtc = DateTime.UtcNow, IsNew = creation > _startFileTime };
        string? path = QueryPath(h);
        if (string.IsNullOrEmpty(path)) return t;
        string name;
        try { name = BoosterConfig.StripExe(Path.GetFileName(path)); }
        catch (ArgumentException) { return t; }
        t.Name = name;
        if (name.Length == 0 || _cfg.IsNeverTouch(name) || RestoreGuards.IsBuiltInNeverTouch(name)) return t;
        if (mySession is null || GetSessionId(pid) != mySession) return t;
        t.Eligible = true;
        t.Configured = (_cfg.BackgroundProcessesToDeprioritize ?? new()).Any(n => BoosterConfig.MatchesProcessPattern(n, name));
        return t;
    }

    private string? QueryPath(SafeKernelHandle h)
    {
        uint len = (uint)_pathBuffer.Length;
        if (QueryFullProcessImageName(h, 0, _pathBuffer, ref len) && len > 0) return new string(_pathBuffer, 0, (int)len);
        if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER) return null;
        var big = new char[32768];
        len = (uint)big.Length;
        return QueryFullProcessImageName(h, 0, big, ref len) && len > 0 ? new string(big, 0, (int)len) : null;
    }

    private sealed class Tracked
    {
        public string Name = "";
        public bool Eligible;
        public bool Configured;
        public bool IsNew;
        public bool Announced;
        public DateTime FirstSeenUtc;
        public long Cpu100ns;
        public ulong IoBytes;
        public ulong WsBytes;
        public long TickMs;
    }

    /// <summary>
    /// Per-process GPU engine utilization via one persistent PDH query ("GPU Engine(*)\Utilization Percentage"), the
    /// busiest engine per process – like Task Manager. Created only after a caller asked for GPU contenders.
    /// </summary>
    internal sealed class GpuProcessSampler : IDisposable
    {
        private GpuPdh.PdhQueryHandle? _query;
        private IntPtr _counter;
        private GpuPdh.ItemBuffer _buffer;
        private bool _failed;
        private readonly Dictionary<int, double> _perPid = new();

        public IReadOnlyDictionary<int, double>? Sample()
        {
            try
            {
                if (_failed) return null;
                if (_query is null)
                {
                    uint st = GpuPdh.Native.PdhOpenQueryW(null, IntPtr.Zero, out var q);
                    if (st != GpuPdh.ERROR_SUCCESS) { q.Dispose(); _failed = true; return null; }
                    st = GpuPdh.Native.PdhAddEnglishCounterW(q, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counter);
                    if (st != GpuPdh.ERROR_SUCCESS)
                    {
                        q.Dispose();
                        _failed = true;
                        Log.Info(Src, $"GPU-Last pro Prozess nicht verfügbar (PDH 0x{st:X8}).");
                        return null;
                    }
                    _query = q;
                    GpuPdh.Native.PdhCollectQueryData(_query); // rate counter: first collection only primes
                    return null;
                }
                if (GpuPdh.Native.PdhCollectQueryData(_query) != GpuPdh.ERROR_SUCCESS) return null;
                _perPid.Clear();
                if (!GpuPdh.TryReadArray(_counter, ref _buffer, out var items)) return null;
                foreach (ref readonly var item in items)
                {
                    if (!item.IsValid) continue;
                    if (!TryParsePid(item.Name, out int pid)) continue;
                    if (!_perPid.TryGetValue(pid, out double max) || item.doubleValue > max) _perPid[pid] = item.doubleValue;
                }
                return _perPid;
            }
            catch (Exception ex)
            {
                Log.Debug(Src, "GPU-Last pro Prozess nicht lesbar: " + ex.Message);
                return null;
            }
        }

        /// <summary>"pid_1234_luid_…" → 1234.</summary>
        internal static bool TryParsePid(ReadOnlySpan<char> instance, out int pid)
        {
            pid = 0;
            if (!instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return false;
            var rest = instance[4..];
            int len = 0;
            while (len < rest.Length && len < 10 && char.IsAsciiDigit(rest[len])) len++;
            return len > 0 && int.TryParse(rest[..len], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out pid);
        }

        public void Dispose()
        {
            _query?.Dispose();
            _query = null;
            _counter = IntPtr.Zero;
            _buffer.Free();
        }
    }
}
