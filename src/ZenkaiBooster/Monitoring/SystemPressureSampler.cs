using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;
using ZenkaiBooster.Hardware;

namespace ZenkaiBooster.Monitoring;

/// <summary>
/// Cheap system pressure counters for the bottleneck classification, sampled at the monitor cadence (1 Hz by default):
/// <list type="bullet">
/// <item>RAM: GlobalMemoryStatusEx (available physical memory, commit charge and commit limit – one syscall, no PDH) and
/// <c>\Memory\Pages Input/sec</c> (hard faults that had to read from disk).</item>
/// <item>Storage: <c>\PhysicalDisk(*)\% Idle Time</c> and <c>\PhysicalDisk(*)\Avg. Disk sec/Transfer</c>; the worst disk
/// counts (with <c>_Total</c> a saturated game disk would be averaged away by idle disks).</item>
/// <item>CPU clock limit: <c>\Processor Information(_Total)\% Performance Limit</c> (despite its name the performance the CPU currently guarantees, % of nominal – 100 = unrestricted) and <c>% of Maximum Frequency</c>.</item>
/// <item>Game process: read/write bytes (GetProcessIoCounters) and page faults (GetProcessMemoryInfo) as deltas over a
/// handle that stays open while the game runs.</item>
/// </list>
/// All PDH counters are created once in ONE query (one PdhCollectQueryData per sample); wildcard arrays are read into the
/// query's reused buffer, so a steady-state sample allocates only the result record. The memory-compression store is not
/// sampled: finding the "Memory Compression" process needs a process enumeration per sample, which is not cheap.
/// Missing counters stay null (never guessed). Thread-safe (calls are serialized). Never throws.
/// </summary>
public sealed class SystemPressureSampler : IDisposable
{
    private const string Src = "Pressure";
    private const double MiB = 1024.0 * 1024.0;

    private readonly object _sync = new();
    private PdhQuery? _pdh;
    private bool _pdhInitTried;
    private IntPtr _pagesInput, _diskIdle, _diskSecPerTransfer, _perfLimit, _pctMaxFreq, _dpcTime, _isrTime;
    private bool _primed;
    private string? _busiestDiskName;

    // game process
    private int _gamePid;
    private SafeProcessHandle? _game;
    private bool _gameOpenFailed;
    private ulong _prevRead, _prevWrite;
    private uint _prevFaults;
    private bool _haveIoBaseline, _haveFaultBaseline;
    private long _prevGameStamp;

    private bool _disposed;

    /// <summary>Takes one sample. Rate counters (hard faults, disk, game I/O) are null on the very first call.</summary>
    public SystemPressure Sample(int? gamePid)
    {
        lock (_sync)
        {
            if (_disposed) return SystemPressure.Empty;
            try
            {
                return SampleCore(gamePid is > 0 ? gamePid.Value : 0);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Systemdruck-Messung fehlgeschlagen", ex);
                return SystemPressure.Empty;
            }
        }
    }

    private SystemPressure SampleCore(int gamePid)
    {
        // ---- RAM / commit (GlobalMemoryStatusEx)
        double? totalMb = null, availMb = null, commitMb = null, commitLimitMb = null;
        var ms = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        if (Native.GlobalMemoryStatusEx(ref ms) && ms.ullTotalPhys > 0)
        {
            totalMb = ms.ullTotalPhys / MiB;
            availMb = ms.ullAvailPhys / MiB;
            if (ms.ullTotalPageFile > 0 && ms.ullTotalPageFile >= ms.ullAvailPageFile)
            {
                commitLimitMb = ms.ullTotalPageFile / MiB;
                commitMb = (ms.ullTotalPageFile - ms.ullAvailPageFile) / MiB;
            }
        }

        // ---- PDH
        EnsurePdh();
        double? hardFaults = null, diskBusy = null, diskLatencyMs = null, perfLimit = null, pctMaxFreq = null, dpcIsrMax = null;
        string? busiest = null;
        if (_pdh != null && _pdh.Collect())
        {
            if (_primed)
            {
                dpcIsrMax = ReadWorstDpcIsr();
                hardFaults = NonNegative(_pdh.GetValue(_pagesInput));
                perfLimit = Percent(_pdh.GetValue(_perfLimit)); // guaranteed performance, 100 = unrestricted
                pctMaxFreq = NonNegative(_pdh.GetValue(_pctMaxFreq));
                ReadWorstDisk(out diskBusy, out diskLatencyMs, out busiest);
            }
            _primed = true;
        }

        // ---- game process I/O + page faults
        double? readMbps = null, writeMbps = null, faultsPerSec = null;
        SampleGame(gamePid, ref readMbps, ref writeMbps, ref faultsPerSec);

        bool? onBattery = null;
        try
        {
            var src = HardwareDetector.ReadPowerSource().Source;
            onBattery = src == PowerSource.Unknown ? null : src == PowerSource.Battery;
        }
        catch { /* unknown */ }

        return new SystemPressure(Round(totalMb), Round(availMb), Round(commitMb), Round(commitLimitMb), Round(hardFaults),
            Round(diskBusy), Round(diskLatencyMs), busiest, Round(readMbps), Round(writeMbps), Round(faultsPerSec),
            Round(perfLimit), Round(pctMaxFreq), onBattery) { DpcIsrPercentMaxCpu = Round(dpcIsrMax) };
    }

    private void EnsurePdh()
    {
        if (_pdhInitTried) return;
        _pdhInitTried = true;
        _pdh = PdhQuery.TryOpen();
        if (_pdh == null) return;
        _pagesInput = _pdh.AddCounter(@"\Memory\Pages Input/sec");
        _diskIdle = _pdh.AddCounter(@"\PhysicalDisk(*)\% Idle Time");
        _diskSecPerTransfer = _pdh.AddCounter(@"\PhysicalDisk(*)\Avg. Disk sec/Transfer");
        _perfLimit = _pdh.AddCounter(@"\Processor Information(_Total)\% Performance Limit");
        _pctMaxFreq = _pdh.AddCounter(@"\Processor Information(_Total)\% of Maximum Frequency");
        // Per logical processor – stutter correlation needs the worst CPU (a DPC storm on one core stalls the thread there).
        _dpcTime = _pdh.AddCounter(@"\Processor Information(*)\% DPC Time");
        _isrTime = _pdh.AddCounter(@"\Processor Information(*)\% Interrupt Time");
        if (_pagesInput == IntPtr.Zero && _diskIdle == IntPtr.Zero && _perfLimit == IntPtr.Zero)
        {
            Log.Info(Src, "Keine PDH-Zähler für RAM/Datenträger/CPU-Limit verfügbar – diese Signale bleiben „nicht verfügbar“.");
            _pdh.Dispose();
            _pdh = null;
        }
    }

    /// <summary>
    /// DPC + ISR time of the busiest logical processor (%). Both arrays come from the same instance enumeration; entries are
    /// paired by index only when the instance names match, "_Total" rows are skipped. Null when unavailable.
    /// </summary>
    private double? ReadWorstDpcIsr()
    {
        if (_pdh == null || _dpcTime == IntPtr.Zero) return null;
        try
        {
            var dpc = _pdh.GetArray(_dpcTime);
            if (dpc.IsEmpty) return null;
            // GetArray spans are only valid until the next call – copy the DPC values first (small: one per logical CPU).
            int n = dpc.Length;
            double[] dpcVal = new double[n];
            string[] names = new string[n];
            bool[] ok = new bool[n];
            for (int i = 0; i < n; i++)
            {
                ok[i] = dpc[i].IsValid && !dpc[i].Name.Contains("_Total".AsSpan(), StringComparison.Ordinal);
                dpcVal[i] = Math.Clamp(dpc[i].Value, 0, 100);
                names[i] = ok[i] ? dpc[i].Name.ToString() : "";
            }
            double worst = -1;
            var isr = _isrTime != IntPtr.Zero ? _pdh.GetArray(_isrTime) : default;
            for (int i = 0; i < n; i++)
            {
                if (!ok[i]) continue;
                double v = dpcVal[i];
                if (i < isr.Length && isr[i].IsValid && isr[i].Name.SequenceEqual(names[i]))
                    v += Math.Clamp(isr[i].Value, 0, 100);
                if (v > worst) worst = v;
            }
            return worst >= 0 ? Math.Min(100, worst) : null;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "DPC/ISR-Zähler nicht lesbar: " + ex.Message);
            return null;
        }
    }

    /// <summary>Worst physical disk: highest busy % (100 − % Idle Time) and highest latency, "_Total" skipped.</summary>
    private void ReadWorstDisk(out double? busy, out double? latencyMs, out string? busiestName)
    {
        busy = null; latencyMs = null; busiestName = null;
        if (_pdh == null) return;

        if (_diskIdle != IntPtr.Zero)
        {
            var items = _pdh.GetArray(_diskIdle);
            double worst = -1;
            int worstIndex = -1;
            for (int i = 0; i < items.Length; i++)
            {
                ref readonly var it = ref items[i];
                if (!it.IsValid || it.Name.SequenceEqual("_Total")) continue;
                double b = 100 - Math.Clamp(it.Value, 0, 100);
                if (b > worst) { worst = b; worstIndex = i; }
            }
            if (worstIndex >= 0)
            {
                busy = worst;
                var name = items[worstIndex].Name;
                // Reuse the cached string while the busiest disk stays the same (no allocation per sample).
                if (_busiestDiskName == null || !name.SequenceEqual(_busiestDiskName)) _busiestDiskName = name.ToString();
                busiestName = _busiestDiskName;
            }
        }
        if (_diskSecPerTransfer != IntPtr.Zero)
        {
            var items = _pdh.GetArray(_diskSecPerTransfer);
            double worst = -1;
            foreach (ref readonly var it in items)
            {
                if (!it.IsValid || it.Name.SequenceEqual("_Total")) continue;
                if (it.Value > worst) worst = it.Value;
            }
            if (worst >= 0) latencyMs = worst * 1000.0;
        }
    }

    private void SampleGame(int pid, ref double? readMbps, ref double? writeMbps, ref double? faultsPerSec)
    {
        if (pid <= 0)
        {
            ResetGame();
            return;
        }
        if (pid != _gamePid || _game == null)
        {
            if (pid == _gamePid && _gameOpenFailed) return; // logged once, do not retry every second
            ResetGame();
            _gamePid = pid;
            // VM_READ is needed for GetProcessMemoryInfo on some Windows builds; fall back to query-only (I/O still works).
            var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION | Native.PROCESS_VM_READ, false, pid);
            if (h.IsInvalid)
            {
                h.Dispose();
                h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            }
            if (h.IsInvalid)
            {
                h.Dispose();
                _gameOpenFailed = true;
                Log.Debug(Src, $"OpenProcess({pid}) fehlgeschlagen (Win32 {Marshal.GetLastWin32Error()}) – Spiel-I/O nicht messbar");
                return;
            }
            _game = h;
        }

        long now = Stopwatch.GetTimestamp();
        double seconds = _prevGameStamp == 0 ? 0 : (now - _prevGameStamp) / (double)Stopwatch.Frequency;
        _prevGameStamp = now;

        if (Native.GetProcessIoCounters(_game, out var io))
        {
            if (_haveIoBaseline && seconds > 0 && io.ReadTransferCount >= _prevRead && io.WriteTransferCount >= _prevWrite)
            {
                readMbps = (io.ReadTransferCount - _prevRead) / MiB / seconds;
                writeMbps = (io.WriteTransferCount - _prevWrite) / MiB / seconds;
            }
            _prevRead = io.ReadTransferCount;
            _prevWrite = io.WriteTransferCount;
            _haveIoBaseline = true;
        }

        var pmc = new Native.PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf<Native.PROCESS_MEMORY_COUNTERS>() };
        if (Native.K32GetProcessMemoryInfo(_game, ref pmc, pmc.cb))
        {
            if (_haveFaultBaseline && seconds > 0 && pmc.PageFaultCount >= _prevFaults)
                faultsPerSec = (pmc.PageFaultCount - _prevFaults) / seconds;
            _prevFaults = pmc.PageFaultCount;
            _haveFaultBaseline = true;
        }
    }

    private void ResetGame()
    {
        _game?.Dispose();
        _game = null;
        _gamePid = 0;
        _gameOpenFailed = false;
        _haveIoBaseline = _haveFaultBaseline = false;
        _prevGameStamp = 0;
    }

    private static double? NonNegative(double? v) => v is { } d && double.IsFinite(d) ? Math.Max(0, d) : null;
    private static double? Percent(double? v) => v is { } d && double.IsFinite(d) ? Math.Clamp(d, 0, 100) : null;
    private static double? Round(double? v) => v is { } d ? Math.Round(d, 1) : null;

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

    private static class Native
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint PROCESS_VM_READ = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_MEMORY_COUNTERS
        {
            public uint cb;
            public uint PageFaultCount;
            public nuint PeakWorkingSetSize;
            public nuint WorkingSetSize;
            public nuint QuotaPeakPagedPoolUsage;
            public nuint QuotaPagedPoolUsage;
            public nuint QuotaPeakNonPagedPoolUsage;
            public nuint QuotaNonPagedPoolUsage;
            public nuint PagefileUsage;
            public nuint PeakPagefileUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessIoCounters(SafeProcessHandle process, out IO_COUNTERS counters);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref PROCESS_MEMORY_COUNTERS counters, uint cb);
    }
}
