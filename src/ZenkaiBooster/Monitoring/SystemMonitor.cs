using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Monitoring;

/// <summary>
/// CPU telemetry from deltas between consecutive <see cref="Sample"/> calls:
/// machine total (GetSystemTimes), per logical processor and effective clock (one long-lived PDH query), game process
/// share (GetProcessTimes) and the busiest game thread (GetThreadTimes). The first call returns zeros.
/// Thread-safe (calls are serialized).
/// </summary>
/// <remarks>
/// Self-load matters here because this runs every second while the game is running. v1 took a system-wide Toolhelp32
/// thread snapshot plus OpenThread/CloseHandle for every game thread on each call – measured ~27 ms of CPU per call
/// for a 200-thread process (the snapshot alone ~31 ms on a 5 000-thread system). Now the process and thread handles are
/// kept open across samples, so a sample is one GetThreadTimes per thread (~0.2 µs each); the game's thread list is
/// re-read only every <see cref="ThreadRefreshSamples"/> samples through <see cref="Process.Threads"/> (~1 ms), which
/// also prunes exited threads. A thread that starts in between is picked up at the next refresh – the hottest thread
/// of a game is long-lived, so this does not change the result.
/// </remarks>
public sealed class SystemMonitor : IDisposable
{
    private const string Src = "SystemMonitor";
    private const int ThreadRefreshSamples = 5;
    private const int MaxTrackedThreads = 4096;   // bound on open handles (a game has a few hundred threads)

    private readonly object _sync = new();
    private readonly int _logicalProcessors = Math.Max(1, Environment.ProcessorCount);

    // machine totals (100 ns units, summed over all processors)
    private bool _haveSystemBaseline;
    private ulong _prevIdle, _prevKernel, _prevUser;

    // PDH
    private PdhQuery? _pdh;
    private bool _pdhInitTried;
    private IntPtr _perLpCounter;
    private bool _perLpIsUtility;
    private IntPtr _perfCounter;   // % Processor Performance (_Total)
    private IntPtr _freqCounter;   // Processor Frequency (_Total), nominal MHz
    private bool _pdhPrimed;
    private long[] _lpKeys = new long[64];      // (group << 32 | index) – reused sort keys
    private double[] _lpValues = new double[64];

    // game process
    private int _gamePid;                       // 0 = none
    private SafeKernelHandle? _gameProcess;     // PROCESS_QUERY_LIMITED_INFORMATION, kept open while the game runs
    private ulong _prevGameCpu;
    private bool _haveGameBaseline;
    private bool _gameOpenFailureLogged;
    private readonly Dictionary<int, TrackedThread> _threads = new();
    private readonly HashSet<int> _refreshSeen = new();
    private int _samplesSinceRefresh = int.MaxValue;
    private long _prevThreadStamp;   // Stopwatch ticks of the previous thread sample

    private bool _disposed;

    private sealed class TrackedThread
    {
        public required SafeKernelHandle Handle;
        public ulong PrevCpu;
        public bool HasPrev;
    }

    public SystemMonitor() { }

    public CpuTelemetry Sample(int? gamePid)
    {
        lock (_sync)
        {
            if (_disposed) return Zero(Array.Empty<double>());
            try
            {
                return SampleCore(gamePid);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "CPU-Messung fehlgeschlagen", ex);
                return Zero(Array.Empty<double>());
            }
        }
    }

    private CpuTelemetry SampleCore(int? gamePid)
    {
        // ---- machine total
        double totalPercent = 0;
        ulong systemDelta = 0;   // (kernel + user) delta incl. idle = wall time × processors
        bool systemValid = false;
        if (SysNative.GetSystemTimes(out long idleFt, out long kernelFt, out long userFt))
        {
            ulong idle = (ulong)idleFt, kernel = (ulong)kernelFt, user = (ulong)userFt;
            if (_haveSystemBaseline && kernel >= _prevKernel && user >= _prevUser && idle >= _prevIdle)
            {
                ulong dIdle = idle - _prevIdle;
                ulong dKernel = kernel - _prevKernel; // kernel time includes idle time
                ulong dUser = user - _prevUser;
                systemDelta = dKernel + dUser;
                if (systemDelta > 0)
                {
                    totalPercent = Clamp100((double)(systemDelta - Math.Min(dIdle, systemDelta)) / systemDelta * 100.0);
                    systemValid = true;
                }
            }
            _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
            _haveSystemBaseline = true;
        }
        else
        {
            Log.Debug(Src, $"GetSystemTimes fehlgeschlagen (Win32 {Marshal.GetLastWin32Error()})");
        }

        // ---- PDH: per logical processor + effective clock
        EnsurePdh();
        double[]? perLp = null;
        double? clockMhz = null;
        if (_pdh != null && _pdh.Collect())
        {
            if (_pdhPrimed)
            {
                perLp = ReadPerLogicalProcessor();
                clockMhz = ReadEffectiveClock();
            }
            _pdhPrimed = true;
        }

        // ---- game process + hottest thread
        double gamePercent = 0, hottestPercent = 0;
        int hottestTid = 0;
        SampleGame(gamePid is > 0 ? gamePid.Value : 0, systemValid ? systemDelta : 0, ref gamePercent, ref hottestPercent, ref hottestTid);

        if (!systemValid) return Zero(perLp);

        double background = Math.Max(0, totalPercent - gamePercent);
        return new CpuTelemetry(
            Round1(totalPercent),
            Round1(gamePercent),
            Round1(hottestPercent),
            hottestTid,
            Round1(background),
            perLp is { Length: > 0 } ? perLp : new double[_logicalProcessors],
            clockMhz);
    }

    // ------------------------------------------------------------------ PDH
    private void EnsurePdh()
    {
        if (_pdhInitTried) return;
        _pdhInitTried = true;
        _pdh = PdhQuery.TryOpen();
        if (_pdh == null) return;

        // "% Processor Utility" matches Task Manager (frequency-scaled); fall back to "% Processor Time".
        _perLpCounter = _pdh.AddCounter(@"\Processor Information(*)\% Processor Utility");
        _perLpIsUtility = _perLpCounter != IntPtr.Zero;
        if (!_perLpIsUtility)
            _perLpCounter = _pdh.AddCounter(@"\Processor Information(*)\% Processor Time");

        _perfCounter = _pdh.AddCounter(@"\Processor Information(_Total)\% Processor Performance");
        _freqCounter = _pdh.AddCounter(@"\Processor Information(_Total)\Processor Frequency");

        if (_perLpCounter == IntPtr.Zero && _perfCounter == IntPtr.Zero)
        {
            Log.Warn(Src, "Keine PDH-Prozessorzähler verfügbar – Kernlast/Takt werden nicht angezeigt");
            _pdh.Dispose();
            _pdh = null;
        }
    }

    /// <summary>Per-LP load ordered by (group, index). Parses the instance names "&lt;group&gt;,&lt;index&gt;" without allocating.</summary>
    private double[]? ReadPerLogicalProcessor()
    {
        if (_pdh == null || _perLpCounter == IntPtr.Zero) return null;
        var items = _pdh.GetArray(_perLpCounter);

        if (items.IsEmpty && _perLpIsUtility)
        {
            // Utility counter delivered nothing (e.g. broken perf-counter registration) → switch to % Processor Time.
            Log.Info(Src, "% Processor Utility liefert keine Daten – Fallback auf % Processor Time");
            _pdh.RemoveCounter(_perLpCounter);
            _perLpCounter = _pdh.AddCounter(@"\Processor Information(*)\% Processor Time");
            _perLpIsUtility = false;
            return null;
        }

        if (_lpKeys.Length < items.Length)
        {
            _lpKeys = new long[items.Length];
            _lpValues = new double[items.Length];
        }
        int count = 0;
        foreach (ref readonly var item in items)
        {
            if (!item.IsValid) continue;
            // Instances are "<group>,<index>"; "_Total" and "<group>,_Total" fail to parse and are skipped.
            var name = item.Name;
            int comma = name.IndexOf(',');
            if (comma <= 0) continue;
            if (!int.TryParse(name[..comma], NumberStyles.None, CultureInfo.InvariantCulture, out int g)) continue;
            if (!int.TryParse(name[(comma + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int i)) continue;
            _lpKeys[count] = ((long)g << 32) | (uint)i;
            _lpValues[count] = Round1(Clamp100(item.Value));
            count++;
        }
        if (count == 0) return null;
        _lpKeys.AsSpan(0, count).Sort(_lpValues.AsSpan(0, count));
        return _lpValues.AsSpan(0, count).ToArray();
    }

    private double? ReadEffectiveClock()
    {
        if (_pdh == null || _perfCounter == IntPtr.Zero || _freqCounter == IntPtr.Zero) return null;
        double? perf = _pdh.GetValue(_perfCounter);
        double? freq = _pdh.GetValue(_freqCounter);
        if (perf is not > 0 || freq is not > 0) return null;
        return Math.Round(perf.Value * freq.Value / 100.0);
    }

    // ------------------------------------------------------------------ game process
    private void SampleGame(int pid, ulong systemDelta, ref double gamePercent, ref double hottestPercent, ref int hottestTid)
    {
        if (pid <= 0)
        {
            ResetGame();
            return;
        }

        bool refreshDue = _samplesSinceRefresh >= ThreadRefreshSamples;
        if (pid != _gamePid || _gameProcess == null || (refreshDue && !IsRunning(_gameProcess)))
        {
            // New game, first sample, or the process behind the cached handle has exited (the pid may now belong to
            // another process) → (re)open by pid.
            if (pid != _gamePid) _gameOpenFailureLogged = false;
            ResetGame();
            if (!OpenGame(pid)) return;
            refreshDue = true;
        }

        // ---- process share of the whole machine (cached handle; pid reuse is impossible while it is open)
        if (SysNative.GetProcessTimes(_gameProcess!, out _, out _, out long k, out long u))
        {
            ulong cpu = (ulong)k + (ulong)u;
            if (_haveGameBaseline && cpu >= _prevGameCpu && systemDelta > 0)
                gamePercent = Clamp100((double)(cpu - _prevGameCpu) / systemDelta * 100.0);
            _prevGameCpu = cpu;
            _haveGameBaseline = true;
        }

        // ---- thread list maintenance
        if (refreshDue)
        {
            RefreshThreads(pid);
            _samplesSinceRefresh = 0;
        }
        _samplesSinceRefresh++;

        // ---- threads: % of ONE logical core based on the wall-clock delta
        long now = Stopwatch.GetTimestamp();
        double wall100ns = _prevThreadStamp == 0 ? 0 : (now - _prevThreadStamp) * 1e7 / Stopwatch.Frequency;
        foreach (var (tid, t) in _threads)
        {
            if (!SysNative.GetThreadTimes(t.Handle, out _, out _, out long tk, out long tu)) continue;
            ulong cpu = (ulong)tk + (ulong)tu;
            if (t.HasPrev && wall100ns > 0 && cpu >= t.PrevCpu)
            {
                double pct = Clamp100((cpu - t.PrevCpu) / wall100ns * 100.0);
                if (pct > hottestPercent) { hottestPercent = pct; hottestTid = tid; }
            }
            t.PrevCpu = cpu;
            t.HasPrev = true;
        }
        _prevThreadStamp = now;
    }

    private bool OpenGame(int pid)
    {
        var h = SysNative.OpenProcess(SysNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            // Logged once per game – this would otherwise repeat every second for a protected process.
            if (!_gameOpenFailureLogged)
            {
                _gameOpenFailureLogged = true;
                Log.Debug(Src, $"OpenProcess({pid}) fehlgeschlagen (Win32 {err}) – Spiel-CPU-Anteil nicht messbar");
            }
            _gamePid = pid;   // remember so the failure is not logged again for the same pid
            return false;
        }
        _gamePid = pid;
        _gameProcess = h;
        _gameOpenFailureLogged = false;
        return true;
    }

    /// <summary>
    /// Re-reads the game's thread ids (Process.Threads – one NtQuerySystemInformation call, ~1 ms), opens handles for new
    /// threads and closes those of threads that no longer exist.
    /// </summary>
    private void RefreshThreads(int pid)
    {
        _refreshSeen.Clear();
        try
        {
            using var process = Process.GetProcessById(pid);
            foreach (ProcessThread pt in process.Threads)
            {
                int tid;
                try { tid = pt.Id; }
                finally { pt.Dispose(); }
                _refreshSeen.Add(tid);
                if (_threads.ContainsKey(tid) || _threads.Count >= MaxTrackedThreads) continue;

                var th = SysNative.OpenThread(SysNative.THREAD_QUERY_LIMITED_INFORMATION, false, tid);
                if (th.IsInvalid) { th.Dispose(); continue; } // exited meanwhile or access denied
                // The tid may have been recycled between the enumeration and OpenThread – keep only threads of the game.
                if (SysNative.GetProcessIdOfThread(th) != (uint)pid) { th.Dispose(); continue; }
                _threads[tid] = new TrackedThread { Handle = th };
            }
        }
        catch (ArgumentException)
        {
            // process no longer exists – the cached process handle check resets on the next refresh
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Debug(Src, $"Threads von PID {pid} nicht lesbar: {ex.Message}");
            return; // keep the current set rather than dropping every handle on a transient failure
        }

        List<int>? gone = null;
        foreach (int tid in _threads.Keys)
            if (!_refreshSeen.Contains(tid)) (gone ??= new()).Add(tid);
        if (gone != null)
        {
            foreach (int tid in gone)
            {
                _threads[tid].Handle.Dispose();
                _threads.Remove(tid);
            }
        }
    }

    private static bool IsRunning(SafeKernelHandle process) =>
        !SysNative.GetExitCodeProcess(process, out uint code) || code == SysNative.STILL_ACTIVE;

    private void ResetGame()
    {
        _gamePid = 0;
        _gameProcess?.Dispose();
        _gameProcess = null;
        _haveGameBaseline = false;
        _prevGameCpu = 0;
        foreach (var t in _threads.Values) t.Handle.Dispose();
        _threads.Clear();
        _samplesSinceRefresh = int.MaxValue;
        _prevThreadStamp = 0;
    }

    // ------------------------------------------------------------------ helpers
    private CpuTelemetry Zero(double[]? perLp) =>
        new(0, 0, 0, 0, 0, perLp is { Length: > 0 } ? perLp : new double[_logicalProcessors], null);

    private static double Clamp100(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 100) : 0;
    private static double Round1(double v) => Math.Round(v, 1);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ResetGame();
            _pdh?.Dispose();
            _pdh = null;
        }
    }

    /// <summary>Process/thread handle closed with CloseHandle (also by the finalizer if Dispose is missed).</summary>
    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeKernelHandle() : base(true) { }
        protected override bool ReleaseHandle() => SysNative.CloseHandle(handle);
    }

    private static class SysNative
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;
        public const uint STILL_ACTIVE = 259;

        // FILETIME out-parameters are marshalled as 64-bit integers (identical 8-byte layout, 100 ns units).
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeKernelHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(SafeKernelHandle hProcess, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(SafeKernelHandle hProcess, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeKernelHandle OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int threadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetProcessIdOfThread(SafeKernelHandle hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetThreadTimes(SafeKernelHandle hThread, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);
    }
}
