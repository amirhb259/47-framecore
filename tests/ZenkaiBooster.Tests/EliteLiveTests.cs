using System.Diagnostics;
using ZenkaiBooster.Core;
using ZenkaiBooster.Elite;
using ZenkaiBooster.Optimization;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Tests;

/// <summary>
/// Live checks of the ELITE SYSTEM MODE engine on a throw-away child process (never on real background programs):
/// apply → journal → restore through the same handlers the watchdog / recovery use.
/// </summary>
public class EliteLiveTests
{
    private static Process StartChild() =>
        // PowerShell loads user32/gdi32 → has a DXG context; pure console tools (ping) are refused by dxgkrnl (0xC000000D).
        Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep 60") { CreateNoWindow = true, UseShellExecute = false })!;

    private static GameProcessInfo AsGame(Process p) =>
        new(p.Id, "ping", null, ProcessIdentity.GetStartTime(p.Id));

    [SkippableFact]
    public void Gpu_priority_is_journaled_applied_and_restored()
    {
        Skip.IfNot(EliteNative.HasD3dkmtPriority(), "D3DKMT-Schnittstelle nicht vorhanden.");
        using var dir = new TempDir();
        var journal = new ChangeJournal(dir.File("journal.json"));
        var cfg = new BoosterConfig();
        var elite = new EliteSystemMode(cfg, new BackgroundManager(cfg, new CpuOptimizer(cfg)));
        using var child = StartChild();
        Thread.Sleep(1500); // graphics context of the child
        try
        {
            var game = AsGame(child);
            using (var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, child.Id))
                Skip.IfNot(EliteNative.TryGetGpuPriority(h, out int before) && before < EliteSystemMode.GpuPriorityHigh,
                    "GPU-Priorität des Testprozesses nicht lesbar.");

            Assert.False(elite.ApplyGpuPriority(game, journal, out _), "inactive mode must refuse");
            elite.Activate();
            Assert.True(elite.ApplyGpuPriority(game, journal, out var ids));
            Assert.Single(ids);
            using (var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, child.Id))
            {
                Assert.True(EliteNative.TryGetGpuPriority(h, out int now));
                Assert.Equal(EliteSystemMode.GpuPriorityHigh, now);
            }

            var report = RestoreCoordinator.RestoreEntries(journal, EliteSystemMode.CreateHandlers().ToList(), ids);
            Assert.Equal(0, report.Failed);
            Assert.False(journal.HasPendingEntries);
            using (var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, child.Id))
            {
                Assert.True(EliteNative.TryGetGpuPriority(h, out int after));
                Assert.True(after < EliteSystemMode.GpuPriorityHigh);
            }
        }
        finally { try { child.Kill(); } catch { } }
    }

    [Fact]
    public void Cpu_set_entry_restores_the_original_default_cpu_sets()
    {
        using var dir = new TempDir();
        var journal = new ChangeJournal(dir.File("journal.json"));
        using var child = StartChild();
        try
        {
            var sets = CpuOptimizer.QueryTopology().CpuSets.Select(s => s.Id).ToArray();
            Assert.True(sets.Length >= 2);
            long start = ProcessIdentity.GetStartTime(child.Id);
            using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION, false, child.Id);
            uint[]? original = EliteNative.ReadDefaultCpuSets(h);
            Assert.NotNull(original);

            // what ApplyCorePartition does for one process: journal first, then set
            var entry = journal.Record(ChangeKinds.EliteCpuSets, "test", new Dictionary<string, string>
            {
                ["pid"] = child.Id.ToString(), ["startTime"] = start.ToString(), ["role"] = "background",
                ["originalCpuSetIds"] = string.Join(",", original!)
            });
            Assert.True(SetProcessDefaultCpuSets(h, new[] { sets[^1] }, 1));
            Assert.Equal(new[] { sets[^1] }, EliteNative.ReadDefaultCpuSets(h));

            var report = RestoreCoordinator.RestoreEntries(journal, EliteSystemMode.CreateHandlers().ToList(), new[] { entry.Id });
            Assert.Equal(0, report.Failed);
            Assert.Equal(original, EliteNative.ReadDefaultCpuSets(h));
        }
        finally { try { child.Kill(); } catch { } }
    }
}

public class EliteGpuPriorityDetectionTests
{
    /// <summary>Regression: the candidate check used a query-only handle, dxgkrnl refused it, the measure was never offered.</summary>
    [SkippableFact]
    public void Needs_gpu_priority_reads_the_class_of_a_normal_process()
    {
        Skip.IfNot(EliteNative.HasD3dkmtPriority(), "D3DKMT-Schnittstelle nicht vorhanden.");
        var cfg = new BoosterConfig();
        var elite = new EliteSystemMode(cfg, new BackgroundManager(cfg, new CpuOptimizer(cfg)));
        using var child = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep 30") { CreateNoWindow = true, UseShellExecute = false })!;
        Thread.Sleep(1500); // let PowerShell initialize its window station / graphics context
        try
        {
            using (var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, child.Id))
                Skip.IfNot(EliteNative.TryGetGpuPriority(h, out _), "dxgkrnl liefert auf diesem System keine GPU-Priorität (z. B. CI ohne Grafikkarte).");
            Assert.True(elite.NeedsGpuPriority(new GameProcessInfo(child.Id, "ping", null, ProcessIdentity.GetStartTime(child.Id))));
        }
        finally { try { child.Kill(); } catch { } }
    }
}
