using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using FrameCore.Core;

namespace FrameCore.Adaptive;

/// <summary>Memory and disk I/O of one process over a short sampling interval.</summary>
public sealed record ProcessResourceUsage(int Pid, string Name, long StartTime, double PrivateMb, double WorkingSetMb, double DiskMbPerSec);

/// <summary>
/// Finds memory-heavy and disk-heavy processes for the RAM / storage experiments. Runs only when such a limit is active and
/// a candidate is being picked (at most every 30–60 s), never per monitor tick: two GetProcessIoCounters snapshots
/// <c>interval</c> apart plus GetProcessMemoryInfo, all with PROCESS_QUERY_LIMITED_INFORMATION. Never throws.
/// </summary>
public static class ProcessResourceSampler
{
    private const double MiB = 1024.0 * 1024.0;

    public static async Task<IReadOnlyList<ProcessResourceUsage>> SampleAsync(TimeSpan interval, int excludePid, CancellationToken token)
    {
        var first = Snapshot(excludePid);
        try
        {
            await Task.Delay(interval, token).ConfigureAwait(false);
            var second = Snapshot(excludePid);
            double seconds = Math.Max(0.1, interval.TotalSeconds);
            var result = new List<ProcessResourceUsage>(second.Count);
            foreach (var (key, b) in second)
            {
                double mbps = first.TryGetValue(key, out var a) && b.IoBytes >= a.IoBytes ? (b.IoBytes - a.IoBytes) / MiB / seconds : 0;
                result.Add(new ProcessResourceUsage(key.Pid, b.Name, key.Start, b.PrivateBytes / MiB, b.WorkingSet / MiB, Math.Round(mbps, 2)));
            }
            return result;
        }
        finally
        {
            first.Clear();
        }
    }

    /// <summary>Processes using at least <paramref name="minPrivateMb"/> private memory, largest first (pure).</summary>
    public static IReadOnlyList<ProcessResourceUsage> RankByMemory(IEnumerable<ProcessResourceUsage> all, double minPrivateMb, int max) =>
        all.Where(p => p.PrivateMb >= minPrivateMb).OrderByDescending(p => p.PrivateMb).Take(max).ToArray();

    /// <summary>Processes with at least <paramref name="minMbPerSec"/> disk I/O, busiest first (pure).</summary>
    public static IReadOnlyList<ProcessResourceUsage> RankByDiskIo(IEnumerable<ProcessResourceUsage> all, double minMbPerSec, int max) =>
        all.Where(p => p.DiskMbPerSec >= minMbPerSec).OrderByDescending(p => p.DiskMbPerSec).Take(max).ToArray();

    /// <summary>
    /// Cumulative CPU time, I/O bytes and private memory of every process this user can query (limited-information access),
    /// for the realtime stabilizer. Taken only while a disturbance is being confirmed or an action verified. Never throws.
    /// </summary>
    public static IReadOnlyList<ProcessCounters> SnapshotCounters(int excludePid)
    {
        var list = new List<ProcessCounters>(256);
        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch (Exception ex)
        {
            Log.Debug("Realtime", "Prozessliste nicht lesbar: " + ex.Message);
            return list;
        }
        foreach (var p in procs)
        {
            try
            {
                int pid = p.Id;
                if (pid <= 4 || pid == excludePid || pid == Environment.ProcessId) continue;
                using var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h.IsInvalid) continue;
                if (!Native.GetProcessTimes(h, out long start, out _, out long kernel, out long user) || start == 0) continue;
                ulong io = Native.GetProcessIoCounters(h, out var c) ? c.ReadTransferCount + c.WriteTransferCount : 0;
                var pmc = new Native.PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf<Native.PROCESS_MEMORY_COUNTERS>() };
                double priv = Native.K32GetProcessMemoryInfo(h, ref pmc, pmc.cb) ? pmc.PagefileUsage / MiB : 0;
                list.Add(new ProcessCounters(pid, start, p.ProcessName, kernel + user, io, priv));
            }
            catch
            {
                // exited / access denied – skip
            }
            finally
            {
                p.Dispose();
            }
        }
        return list;
    }

    private readonly record struct Key(int Pid, long Start);
    private readonly record struct Raw(string Name, ulong IoBytes, double PrivateBytes, double WorkingSet);

    private static Dictionary<Key, Raw> Snapshot(int excludePid)
    {
        var map = new Dictionary<Key, Raw>();
        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch (Exception ex)
        {
            Log.Debug("AdaptiveCore", "Prozessliste nicht lesbar: " + ex.Message);
            return map;
        }
        foreach (var p in procs)
        {
            try
            {
                int pid = p.Id;
                if (pid <= 4 || pid == excludePid || pid == Environment.ProcessId) continue;
                using var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h.IsInvalid) continue;
                if (!Native.GetProcessTimes(h, out long start, out _, out _, out _) || start == 0) continue;
                ulong io = 0;
                if (Native.GetProcessIoCounters(h, out var c)) io = c.ReadTransferCount + c.WriteTransferCount;
                var pmc = new Native.PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf<Native.PROCESS_MEMORY_COUNTERS>() };
                double priv = 0, ws = 0;
                if (Native.K32GetProcessMemoryInfo(h, ref pmc, pmc.cb))
                {
                    priv = pmc.PagefileUsage;
                    ws = pmc.WorkingSetSize;
                }
                map[new Key(pid, start)] = new Raw(p.ProcessName, io, priv, ws);
            }
            catch
            {
                // exited / access denied – skip
            }
            finally
            {
                p.Dispose();
            }
        }
        return map;
    }

    private static class Native
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_MEMORY_COUNTERS
        {
            public uint cb;
            public uint PageFaultCount;
            public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
            public nuint QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(SafeProcessHandle h, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessIoCounters(SafeProcessHandle h, out IO_COUNTERS counters);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool K32GetProcessMemoryInfo(SafeProcessHandle h, ref PROCESS_MEMORY_COUNTERS counters, uint cb);
    }
}
