using System.Diagnostics;
using FrameCore.Core;
using FrameCore.Optimization;

namespace FrameCore.Monitoring;

/// <summary>
/// Which other programs occupy dedicated video memory (PDH <c>\GPU Process Memory(*)\Dedicated Usage</c>, per process and
/// adapter). Diagnosis only: Windows offers no documented way to make another process give up video memory short of
/// closing it, so the realtime stabilizer only names the largest consumers. Read on demand (VRAM-pressure stutter, at most
/// every few minutes), never per tick. Never throws.
/// </summary>
public static class VramConsumers
{
    public sealed record Consumer(int Pid, string Name, double DedicatedMb);

    public static IReadOnlyList<Consumer> Top(int excludePid, int max = 3, double minMb = 200)
    {
        try
        {
            using var q = PdhQuery.TryOpen();
            if (q is null) return Array.Empty<Consumer>();
            IntPtr c = q.AddCounter(@"\GPU Process Memory(*)\Dedicated Usage");
            if (c == IntPtr.Zero || !q.Collect()) return Array.Empty<Consumer>();
            var perPid = new Dictionary<int, double>();
            foreach (var item in q.GetArray(c))
            {
                if (!item.IsValid || item.Value <= 0) continue;
                if (!ContenderMonitor.GpuProcessSampler.TryParsePid(item.Name, out int pid) || pid == excludePid || pid <= 4) continue;
                perPid[pid] = perPid.GetValueOrDefault(pid) + item.Value / 1048576.0;
            }
            var result = new List<Consumer>();
            foreach (var (pid, mb) in perPid.Where(p => p.Value >= minMb).OrderByDescending(p => p.Value).Take(max))
            {
                string name;
                try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
                catch { continue; }
                result.Add(new Consumer(pid, name, Math.Round(mb)));
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Debug("Realtime", "Grafikspeicher pro Prozess nicht lesbar: " + ex.Message);
            return Array.Empty<Consumer>();
        }
    }
}
