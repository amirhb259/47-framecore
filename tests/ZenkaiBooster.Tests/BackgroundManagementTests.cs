using System.Diagnostics;
using ZenkaiBooster.Core;
using ZenkaiBooster.Optimization;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Tests;

/// <summary>Contender monitor, smart protection, memory priority and one-step priority rules.</summary>
public class BackgroundManagementTests
{
    // ------------------------------------------------------------------ never-touch patterns

    [Theory]
    [InlineData("Discord")]
    [InlineData("DiscordPTB")]
    [InlineData("DiscordCanary.exe")]
    [InlineData("lghub_agent")]
    [InlineData("lghub_system_tray")]
    [InlineData("Razer Synapse Service")]
    [InlineData("RazerCentralService")]
    [InlineData("iCUE")]
    [InlineData("CorsairDeviceControlService")]
    [InlineData("SteelSeriesGG")]
    [InlineData("SteelSeriesSonar")]
    [InlineData("voicemeeter8x64")]
    [InlineData("NahimicSvc64")]
    [InlineData("RtkAudUService64")]
    [InlineData("Wootility")]
    [InlineData("obs64")]
    [InlineData("obs-browser-page")]
    [InlineData("audiodg")]
    [InlineData("Narrator")]
    [InlineData("osk")]
    [InlineData("EasyAntiCheat_EOS")]
    public void Protected_software_is_on_the_compiled_never_touch_list(string name)
    {
        Assert.True(RestoreGuards.IsBuiltInNeverTouch(name));
        Assert.True(new BoosterConfig().IsNeverTouch(name));
    }

    [Theory]
    [InlineData("chrome")]
    [InlineData("msedge")]
    [InlineData("Spotify")]
    [InlineData("obsidian")]
    [InlineData("OneDrive")]
    [InlineData("steamwebhelper")]
    public void Ordinary_background_programs_are_not_protected(string name)
    {
        Assert.False(RestoreGuards.IsBuiltInNeverTouch(name));
    }

    [Theory]
    [InlineData("Discord*", "DiscordPTB", true)]
    [InlineData("discord*", "DISCORD", true)]
    [InlineData("Discord", "DiscordPTB", false)]
    [InlineData("*", "anything", false)]
    [InlineData("a*", "abc", false)]
    [InlineData("  obs64.exe ", "obs64", true)]
    [InlineData(null, "x", false)]
    public void Process_patterns_match_exact_names_and_prefixes(string? pattern, string name, bool expected)
    {
        Assert.Equal(expected, BoosterConfig.MatchesProcessPattern(pattern, name));
    }

    [Fact]
    public void User_never_touch_patterns_are_honoured_and_compiled_ones_cannot_be_removed()
    {
        var cfg = new BoosterConfig { NeverTouchProcesses = new() { "MyTool*" } };
        Assert.True(cfg.IsNeverTouch("MyToolHelper.exe"));
        Assert.False(cfg.IsNeverTouch("Discord")); // config list replaced …
        Assert.True(RestoreGuards.IsBuiltInNeverTouch("Discord")); // … but the compiled list still applies
    }

    [Fact]
    public void OneDrive_is_never_closed_by_default()
    {
        Assert.False(new BoosterConfig().CloseOneDriveDuringSession);
    }

    // ------------------------------------------------------------------ priority: exactly one step

    [Theory]
    [InlineData(ABOVE_NORMAL_PRIORITY_CLASS, NORMAL_PRIORITY_CLASS)]
    [InlineData(NORMAL_PRIORITY_CLASS, BELOW_NORMAL_PRIORITY_CLASS)]
    public void Contenders_are_lowered_by_exactly_one_step(uint original, uint expected)
    {
        Assert.Equal(expected, RestoreGuards.ContenderPriorityTarget(original));
        Assert.Equal(1, Rank(original) - Rank(expected));
        // … and the restore guard accepts raising it back
        Assert.Equal(RestoreGuards.PriorityAction.Set, RestoreGuards.DecidePriorityRestore(original, expected, out _));
    }

    [Theory]
    [InlineData(HIGH_PRIORITY_CLASS)]
    [InlineData(REALTIME_PRIORITY_CLASS)]
    [InlineData(BELOW_NORMAL_PRIORITY_CLASS)]
    [InlineData(IDLE_PRIORITY_CLASS)]
    [InlineData(0u)]
    public void High_realtime_and_already_low_processes_are_never_lowered(uint original)
    {
        Assert.Null(RestoreGuards.ContenderPriorityTarget(original));
    }

    // ------------------------------------------------------------------ memory priority guard

    [Fact]
    public void Memory_priority_restore_puts_back_normal_only_while_our_value_is_in_place()
    {
        Assert.Equal(RestoreGuards.MemoryPriorityAction.Set,
            RestoreGuards.DecideMemoryPriorityRestore(MEMORY_PRIORITY_NORMAL, ContenderMemoryPriority, out _));
        Assert.Equal(RestoreGuards.MemoryPriorityAction.None,
            RestoreGuards.DecideMemoryPriorityRestore(MEMORY_PRIORITY_NORMAL, MEMORY_PRIORITY_NORMAL, out _));
        // the program changed it itself → left alone
        Assert.Equal(RestoreGuards.MemoryPriorityAction.None,
            RestoreGuards.DecideMemoryPriorityRestore(MEMORY_PRIORITY_NORMAL, MEMORY_PRIORITY_VERY_LOW, out string reason));
        Assert.NotEmpty(reason);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(MEMORY_PRIORITY_LOW)]
    [InlineData(MEMORY_PRIORITY_BELOW_NORMAL)]
    [InlineData(6u)]
    [InlineData(uint.MaxValue)]
    public void Memory_priority_entries_the_app_cannot_have_written_are_rejected(uint original)
    {
        Assert.Equal(RestoreGuards.MemoryPriorityAction.Reject,
            RestoreGuards.DecideMemoryPriorityRestore(original, ContenderMemoryPriority, out string reason));
        Assert.NotEmpty(reason);
    }

    [Fact]
    public void Memory_priority_kind_has_exactly_one_restore_handler()
    {
        var handlers = ZenkaiBooster.Engine.RestoreHandlerRegistry.CreateAll(new BoosterConfig());
        Assert.Single(handlers, h => h.Kind == ChangeKinds.ProcessMemoryPriority);
    }

    // ------------------------------------------------------------------ reboot detection

    [Fact]
    public void Changes_from_before_the_last_boot_are_recognised()
    {
        var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        long uptime = (long)TimeSpan.FromMinutes(10).TotalMilliseconds; // booted 11:50
        Assert.True(RestoreGuards.PredatesBoot(now.AddHours(-1), now, uptime));
        Assert.False(RestoreGuards.PredatesBoot(now.AddMinutes(-11), now, uptime)); // inside the safety margin
        Assert.False(RestoreGuards.PredatesBoot(now.AddMinutes(-5), now, uptime));
        Assert.False(RestoreGuards.PredatesBoot(now.AddHours(-1), now, 0));
    }

    // ------------------------------------------------------------------ monitor maths

    private static ContenderInfo C(int pid, double cpu = 0, double ws = 10, double growth = 0, double disk = 0, double? gpu = null,
        bool configured = false) =>
        new(pid, "p" + pid, 1, cpu, ws, growth, disk, gpu, false, configured, DateTime.UtcNow);

    [Fact]
    public void Ranking_filters_and_orders_per_resource()
    {
        var snap = new[]
        {
            C(1, cpu: 12), C(2, cpu: 0.5), C(3, cpu: 0.5, configured: true), C(4, cpu: 30),
            C(5, disk: 4), C(6, disk: 0.1), C(7, growth: 40), C(8, ws: 900), C(9, gpu: 15), C(10, gpu: 1)
        };
        Assert.Equal(new[] { 4, 1, 3 }, ContenderMonitor.Rank(snap, ResourceKind.Cpu, 8).Select(c => c.Pid));
        Assert.Equal(new[] { 5 }, ContenderMonitor.Rank(snap, ResourceKind.DiskIo, 8).Select(c => c.Pid));
        Assert.Equal(new[] { 7, 8 }, ContenderMonitor.Rank(snap, ResourceKind.Memory, 8).Select(c => c.Pid));
        Assert.Equal(new[] { 9 }, ContenderMonitor.Rank(snap, ResourceKind.Gpu, 8).Select(c => c.Pid));
        Assert.Equal(new[] { 4 }, ContenderMonitor.Rank(snap, ResourceKind.Cpu, 1).Select(c => c.Pid));
        Assert.Empty(ContenderMonitor.Rank(snap, ResourceKind.Cpu, 0));
    }

    [Fact]
    public void Scan_interval_adapts_between_5_and_30_seconds()
    {
        var t = ContenderMonitor.MinInterval;
        t = ContenderMonitor.NextInterval(t, changed: false);
        Assert.Equal(TimeSpan.FromSeconds(10), t);
        t = ContenderMonitor.NextInterval(t, false);
        t = ContenderMonitor.NextInterval(t, false);
        t = ContenderMonitor.NextInterval(t, false);
        Assert.Equal(ContenderMonitor.MaxInterval, t);
        Assert.Equal(ContenderMonitor.MinInterval, ContenderMonitor.NextInterval(t, changed: true));
    }

    [Fact]
    public void Rates_are_computed_from_two_samples()
    {
        // 2 s apart: 0.5 s CPU → 25 % of one logical processor; 4 MiB I/O → 2 MB/s; +10 MiB working set → 300 MB/min
        var r = ContenderMonitor.ComputeRates(0, 0, 100UL << 20, 1000, 5_000_000, 4UL << 20, 110UL << 20, 3000);
        Assert.NotNull(r);
        Assert.Equal(25, r!.Value.CpuPercent, 2);
        Assert.Equal(2, r.Value.IoMbPerSec, 3);
        Assert.Equal(300, r.Value.GrowthMbPerMin, 2);

        Assert.Null(ContenderMonitor.ComputeRates(0, 0, 0, 1000, 10, 10, 0, 1000));   // no time passed
        Assert.Null(ContenderMonitor.ComputeRates(100, 0, 0, 1000, 50, 10, 0, 2000));  // counters went backwards
    }

    [Theory]
    [InlineData("pid_1234_luid_0x00000000_0x0000D1A2_phys_0_eng_0_engtype_3D", 1234)]
    [InlineData("pid_7_luid", 7)]
    public void Gpu_instance_names_yield_the_pid(string instance, int pid)
    {
        Assert.True(ContenderMonitor.GpuProcessSampler.TryParsePid(instance, out int parsed));
        Assert.Equal(pid, parsed);
    }

    [Theory]
    [InlineData("luid_0x00000000_0x0000D1A2_phys_0")]
    [InlineData("pid_x")]
    [InlineData("")]
    public void Gpu_instance_names_without_pid_are_ignored(string instance)
    {
        Assert.False(ContenderMonitor.GpuProcessSampler.TryParsePid(instance, out _));
    }

    // ------------------------------------------------------------------ live (real process, documented APIs)

    [SkippableFact]
    public void Live_contender_actions_are_journaled_applied_and_reverted_exactly()
    {
        using var dir = new TempDir();
        var cfg = new BoosterConfig();
        var bg = new BackgroundManager(cfg, new CpuOptimizer(cfg));
        var journal = new ChangeJournal(dir.File("journal.json"));
        var game = new GameProcessInfo(Environment.ProcessId, "test", null, 0);

        using var child = StartIdleChild();
        try
        {
            int pid = child.Id;
            uint prioBefore, memBefore;
            using (var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid))
            {
                prioBefore = GetPriorityClass(h);
                Assert.True(TryGetMemoryPriority(h, out memBefore, out _));
            }
            Assert.Equal(NORMAL_PRIORITY_CLASS, prioBefore);
            // Some environments (e.g. GitHub runners started as a service) launch children with reduced memory priority;
            // the restore guard then correctly refuses to act, so the live part cannot run there.
            Skip.If(memBefore != MEMORY_PRIORITY_NORMAL, $"Testprozess startet mit Speicherpriorität {memBefore} statt NORMAL (z. B. CI-Runner als Dienst) – Live-Teil hier nicht prüfbar.");
            Assert.Equal(MEMORY_PRIORITY_NORMAL, memBefore);

            Assert.Equal(1, bg.DeprioritizeDiskHeavy(new[] { pid }, game, journal, "test-disk"));
            // A second action on the same process must not stack a second priority step (memory is already Low).
            Assert.Equal(0, bg.DeprioritizeDiskHeavy(new[] { pid }, game, journal, "test-disk-2"));
            Assert.Equal(2, journal.Entries.Count);
            using (var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid))
            {
                Assert.Equal(BELOW_NORMAL_PRIORITY_CLASS, GetPriorityClass(h));
                Assert.True(TryGetMemoryPriority(h, out uint mem, out _));
                Assert.Equal(ContenderMemoryPriority, mem);
            }

            Assert.Equal(2, bg.RevertContenderActions("test-disk"));
            Assert.False(journal.HasPendingEntries);
            Assert.Equal(0, bg.RevertContenderActions("test-disk"));
            using (var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid))
            {
                Assert.Equal(NORMAL_PRIORITY_CLASS, GetPriorityClass(h));
                Assert.True(TryGetMemoryPriority(h, out uint mem, out _));
                Assert.Equal(MEMORY_PRIORITY_NORMAL, mem);
            }
        }
        finally
        {
            StopChild(child);
        }
    }

    [Fact]
    public void Live_actions_respect_the_config_switches_and_never_throw()
    {
        using var dir = new TempDir();
        var cfg = new BoosterConfig { DeprioritizeBackgroundProcesses = false };
        var bg = new BackgroundManager(cfg, new CpuOptimizer(cfg));
        var journal = new ChangeJournal(dir.File("journal.json"));
        var game = new GameProcessInfo(Environment.ProcessId, "test", null, 0);
        Assert.Equal(0, bg.ApplyEfficiency(new[] { 4, -1, int.MaxValue }, game, journal, "a"));
        Assert.Equal(0, bg.LowerMemoryPriority(null!, game, journal, "a"));
        Assert.Equal(0, bg.DeprioritizeDiskHeavy(new[] { 1 }, game, null!, "a"));
        Assert.Equal(0, bg.RevertContenderActions("unknown"));
        Assert.Empty(bg.GetContenders(ResourceKind.Cpu));
        Assert.False(journal.HasPendingEntries);
    }

    [Fact]
    public void Live_monitor_measures_a_busy_background_process()
    {
        var cfg = new BoosterConfig();
        var bg = new BackgroundManager(cfg, new CpuOptimizer(cfg));
        var game = new GameProcessInfo(Environment.ProcessId, "test", null, 0);
        bg.StartContenderMonitoring(game);
        Thread.Sleep(50); // creation time strictly after the monitoring start → reported as newly started
        using var busy = StartBusyChild();
        try
        {
            bg.ScanContendersNow();
            // Shared CI runners start PowerShell slowly – sample in 1.5 s windows until the busy loop shows (max ~12 s).
            ContenderInfo? mine = null;
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(1500);
                bg.ScanContendersNow();
                mine = bg.GetContenders(ResourceKind.Cpu, 50).FirstOrDefault(c => c.Pid == busy.Id);
                if (mine is { CpuPercent: > 20 }) break;
            }
            Assert.NotNull(mine);
            Assert.True(mine!.CpuPercent > 20, $"CPU {mine.CpuPercent} %");
            Assert.True(mine.IsNew);
        }
        finally
        {
            bg.BeginStop();
            StopChild(busy);
        }
        Assert.Empty(bg.GetContenders(ResourceKind.Cpu)); // stopped → nothing published
    }

    private static Process StartIdleChild() =>
        Process.Start(new ProcessStartInfo("ping.exe", "-n 120 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;

    /// <summary>A PowerShell busy loop (own session, not on any protection list).</summary>
    private static Process StartBusyChild() =>
        Process.Start(new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -Command \"$e=(Get-Date).AddSeconds(20); while((Get-Date) -lt $e){}\"")
        { CreateNoWindow = true, UseShellExecute = false })!;

    private static void StopChild(Process p)
    {
        try { if (!p.HasExited) p.Kill(); } catch { /* already gone */ }
        p.Dispose();
    }
}
