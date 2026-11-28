using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;
using ZenkaiBooster.Elite;
using ZenkaiBooster.Engine;
using ZenkaiBooster.Hardware;
using ZenkaiBooster.Optimization;

namespace ZenkaiBooster.Tests;

/// <summary>A/B/A hardening (scene drift, frame caps, scene change inside a window) and the pure Elite planning.</summary>
public class EliteAndAbaHardeningTests
{
    private static MeasurementWindow W(double fps, double low, bool capped = false, double? h1 = null, double? h2 = null) =>
        new(15, true, 1500, fps, low, 30, 1.0, null, null, h1, h2, capped);

    // ------------------------------------------------------------------ A/B/A

    [Fact]
    public void Scene_drift_between_baseline_and_control_is_inconclusive()
    {
        // trial +6 %, control fell back – but A' is 8 % below A: the scene changed, the "gain" is not attributable.
        var r = ExperimentDecision.Evaluate(W(100, 70), W(106, 71), W(92, 64));
        Assert.Equal(ExperimentOutcome.Inconclusive, r.Outcome);
        Assert.Contains("Szene", r.Verdict);
    }

    [Fact]
    public void Small_drift_with_clear_effect_is_kept()
    {
        var r = ExperimentDecision.Evaluate(W(100, 70), W(108, 71), W(99, 70));
        Assert.Equal(ExperimentOutcome.Kept, r.Outcome);
    }

    [Fact]
    public void Effect_not_clearly_above_drift_is_inconclusive()
    {
        // trial +4 % vs A; A' −4 % (within 5 % drift); effect vs mean(A, A') ≈ +6 %, drift 4 % → ratio < 2.
        var r = ExperimentDecision.Evaluate(W(100, 70), W(104, 70.5), W(96, 69));
        Assert.Equal(ExperimentOutcome.Inconclusive, r.Outcome);
    }

    [Fact]
    public void Cap_in_only_one_window_is_inconclusive()
    {
        var r = ExperimentDecision.Evaluate(W(140, 100, capped: true), W(150, 104));
        Assert.Equal(ExperimentOutcome.Inconclusive, r.Outcome);
        Assert.Contains("FPS-Limit", r.Verdict);
    }

    [Fact]
    public void With_cap_in_both_windows_only_the_one_percent_low_counts()
    {
        // mean +3 % would pass rule 1 – but at an FPS limit it is meaningless; 1 % low +1 % is not enough.
        Assert.Equal(ExperimentOutcome.Reverted, ExperimentDecision.Evaluate(W(141, 100, true), W(145, 101, true)).Outcome);
        Assert.Equal(ExperimentOutcome.Running, ExperimentDecision.Evaluate(W(141, 100, true), W(141, 106, true)).Outcome);
    }

    [Fact]
    public void Scene_change_inside_a_window_invalidates_it()
    {
        var r = ExperimentDecision.Evaluate(W(100, 70, h1: 120, h2: 80), W(110, 75));
        Assert.Equal(ExperimentOutcome.Inconclusive, r.Outcome);
        Assert.Contains("während der Messung", r.Verdict);
    }

    [Fact]
    public void Uniform_pacing_is_detected_as_frame_cap()
    {
        var rnd = new Random(1);
        var capped = Enumerable.Range(0, 240).Select(_ => 6.94 + (rnd.NextDouble() - 0.5) * 0.3).ToList();     // 144 FPS limit
        var free = Enumerable.Range(0, 240).Select(_ => 6 + rnd.NextDouble() * 5).ToList();                      // CPU-bound
        Assert.True(ExperimentDecision.LooksFrameCapped(capped));
        Assert.False(ExperimentDecision.LooksFrameCapped(free));
        Assert.False(ExperimentDecision.LooksFrameCapped(capped.Take(10).ToList()));
    }

    // ------------------------------------------------------------------ Elite: core partition

    private static CpuTopologyInfo Homogeneous(int cores, bool smt)
    {
        var sets = new List<CpuSetEntry>();
        uint id = 256;
        for (int c = 0; c < cores; c++)
            for (int t = 0; t < (smt ? 2 : 1); t++)
            {
                byte lp = (byte)(c * (smt ? 2 : 1) + t);
                sets.Add(new CpuSetEntry(id++, 0, lp, (byte)(c * (smt ? 2 : 1)), 0, 0, false, false));
            }
        return new CpuTopologyInfo(sets.Count, cores, sets);
    }

    [Fact]
    public void Homogeneous_cpu_reserves_the_core_with_most_interrupt_load()
    {
        var topo = Homogeneous(8, smt: true); // e.g. 7800X3D: 8C/16T, one CCD
        var dpc = topo.CpuSets.ToDictionary(s => s.Id, s => s.LogicalProcessorIndex is 6 or 7 ? 9.0 : 0.3);
        var (plan, skip) = ElitePlanner.PlanCores(topo, dpc);
        Assert.Null(skip);
        // two reserve cores: the one with the interrupt load (LP 6/7) plus the next (tie → core of LP 0)
        Assert.Equal(new uint[] { 256, 257, 262, 263 }, plan!.ReserveCpuSetIds.OrderBy(x => x));
        Assert.Equal(12, plan.GameCpuSetIds.Count);
        Assert.DoesNotContain(262u, plan.GameCpuSetIds);
    }

    [Fact]
    public void Without_dpc_data_the_core_of_processor_zero_is_reserved()
    {
        var (plan, _) = ElitePlanner.PlanCores(Homogeneous(8, true), null);
        Assert.Equal(new uint[] { 256, 257, 258, 259 }, plan!.ReserveCpuSetIds.OrderBy(x => x));
        Assert.Contains("Prozessor 0", plan.Description);
    }

    [Fact]
    public void Small_cpus_are_skipped_with_reason()
    {
        var (plan, skip) = ElitePlanner.PlanCores(Homogeneous(4, false), null);
        Assert.Null(plan);
        Assert.NotNull(skip);
        var (plan2, skip2) = ElitePlanner.PlanCores(Homogeneous(6, false), null);
        Assert.Null(plan2);
        Assert.Contains("SMT", skip2);
    }

    [Fact]
    public void Hybrid_cpu_puts_game_on_performance_cores()
    {
        var sets = new List<CpuSetEntry>();
        uint id = 256;
        for (int i = 0; i < 8; i++) sets.Add(new CpuSetEntry(id++, 0, (byte)i, (byte)(i & ~1), 0, 1, false, false));   // P (HT)
        for (int i = 8; i < 16; i++) sets.Add(new CpuSetEntry(id++, 0, (byte)i, (byte)i, 0, 0, false, false));          // E
        var (plan, _) = ElitePlanner.PlanCores(new CpuTopologyInfo(16, 12, sets), null);
        Assert.Equal("P-/E-Kerne", plan!.Strategy);
        Assert.Equal(8, plan.GameCpuSetIds.Count);
        Assert.All(plan.GameCpuSetIds, id2 => Assert.True(id2 < 264));
    }

    [Fact]
    public void Dual_ccd_x3d_puts_game_on_large_cache_ccd()
    {
        var sets = new List<CpuSetEntry>();
        uint id = 256;
        for (int i = 0; i < 32; i++) sets.Add(new CpuSetEntry(id++, 0, (byte)i, (byte)(i & ~1), (byte)(i < 16 ? 0 : 1), 0, false, false));
        var l3 = new[]
        {
            new L3CacheDomain(0, 96L << 20, new[] { new ProcessorGroupMask(0, 0xFFFFUL) }),
            new L3CacheDomain(1, 32L << 20, new[] { new ProcessorGroupMask(0, 0xFFFF0000UL) }),
        };
        var topo = new CpuTopologyInfo(32, 16, sets) { L3Domains = l3 };
        var (plan, _) = ElitePlanner.PlanCores(topo, null);
        Assert.Equal("3D-V-Cache-CCD", plan!.Strategy);
        Assert.All(plan.GameCpuSetIds, i => Assert.True(i < 272));
        Assert.True(ElitePlanner.IsDualCcdX3d(topo));
    }

    // ------------------------------------------------------------------ Elite: power

    [Fact]
    public void Power_plan_respects_disabled_boost_and_dual_ccd_parking()
    {
        var current = new Dictionary<Guid, uint>
        {
            [ElitePlanner.PerfEnergyPreference] = 33,
            [ElitePlanner.PerfBoostMode] = 0,
            [ElitePlanner.CoreParkingMinCores] = 10,
        };
        var (changes, skipped) = ElitePlanner.PlanPower(current, dualCcdX3d: true);
        Assert.Single(changes);
        Assert.Equal(ElitePlanner.PerfEnergyPreference, changes[0].Setting);
        Assert.Contains(skipped, s => s.Contains("Turbo"));
        Assert.Contains(skipped, s => s.Contains("Kernparken"));

        var (changes2, _) = ElitePlanner.PlanPower(new Dictionary<Guid, uint>
        {
            [ElitePlanner.PerfEnergyPreference] = 0, [ElitePlanner.PerfBoostMode] = 1, [ElitePlanner.CoreParkingMinCores] = 10,
        }, dualCcdX3d: false);
        Assert.Equal(2, changes2.Count);
        Assert.Contains(changes2, c => c.Setting == ElitePlanner.PerfBoostMode && c.Target == 2);
        Assert.Contains(changes2, c => c.Setting == ElitePlanner.CoreParkingMinCores && c.Target == 100);
    }

    // ------------------------------------------------------------------ Elite: journal / restore guards

    [Fact]
    public void Elite_kinds_have_restore_handlers_everywhere()
    {
        var kinds = RestoreHandlerRegistry.CreateAll(new BoosterConfig()).Select(h => h.Kind).ToHashSet();
        Assert.Contains(ChangeKinds.EliteGpuPriority, kinds);
        Assert.Contains(ChangeKinds.EliteCpuSets, kinds);
        Assert.Contains(ChangeKinds.ElitePowerSetting, kinds);
    }

    [Theory]
    [InlineData("36687f9e-e3a5-4dbf-b1dc-15eb381c6863", "101")]   // EPP > 100
    [InlineData("be337238-0d82-4146-a960-4f3749d470c7", "7")]     // boost mode > 6
    [InlineData("893dee8e-2bef-41e0-89c6-b55d0929964c", "50")]    // a setting Elite never changes
    public void Tampered_power_entries_are_discarded_without_change(string setting, string value)
    {
        var handler = EliteSystemMode.CreateHandlers().Single(h => h.Kind == ChangeKinds.ElitePowerSetting);
        var e = new JournalEntry
        {
            Kind = ChangeKinds.ElitePowerSetting,
            Data = new() { ["scheme"] = Guid.NewGuid().ToString("D"), ["setting"] = setting, ["acValue"] = value }
        };
        Assert.True(handler.Restore(e)); // "done" = entry dropped, nothing written
    }

    [Fact]
    public void Gpu_priority_entry_never_restores_realtime()
    {
        var handler = EliteSystemMode.CreateHandlers().Single(h => h.Kind == ChangeKinds.EliteGpuPriority);
        var e = new JournalEntry
        {
            Kind = ChangeKinds.EliteGpuPriority,
            Data = new() { ["pid"] = Environment.ProcessId.ToString(), ["startTime"] = ProcessIdentity.GetStartTime(Environment.ProcessId).ToString(), ["originalClass"] = "5" }
        };
        Assert.True(handler.Restore(e)); // rejected as invalid, own process untouched
    }

    [Fact]
    public void Policy_offers_elite_actions_only_alongside_their_base_actions()
    {
        var plan = BottleneckActionPolicy.PlanElite(null);
        Assert.Contains(AdaptiveAction.EliteCpuPower, plan.Allowed);
        Assert.Contains(AdaptiveAction.EliteCorePartition, plan.Allowed);
        Assert.Contains(AdaptiveAction.EliteGpuPriority, plan.Allowed);
        Assert.NotNull(BottleneckActionPolicy.CounterproductiveReason(AdaptiveAction.EliteCpuPower,
            new BottleneckReport(DateTime.UtcNow, LimitKind.ThermalThrottling, "", "", "",
                new[] { new LimitFinding(LimitKind.ThermalThrottling, "", "", 60) }, Array.Empty<SignalStatus>(), null)));
    }

    [Fact]
    public void Not_applied_measures_carry_a_reason()
    {
        Assert.All(EliteSystemMode.NotAppliedByDesign, m => Assert.False(string.IsNullOrWhiteSpace(m.Reason)));
        Assert.Contains(EliteSystemMode.NotAppliedByDesign, m => m.Id == "elite-kernel-driver");
    }
}

/// <summary>Safeguards added after the first live test (input-lag investigation).</summary>
public class LiveTestSafeguardTests
{
    [Theory]
    [InlineData("NanosWorldWebUIHelper")]
    [InlineData("NanosWorldServer")]
    [InlineData("NanosWorldCrashHelper")]
    [InlineData("steamservice")]
    [InlineData("GameOverlayUI")]
    [InlineData("audiodg")]
    public void Game_steam_and_audio_processes_are_never_contenders(string name)
    {
        Assert.True(RestoreGuards.IsBuiltInNeverTouch(name));
    }

    [Fact]
    public void Processes_from_the_game_install_are_never_contenders()
    {
        var game = new GameProcessInfo(1234, "NanosWorld-Win64-Shipping",
            @"C:\Games\nanos-world\NanosWorld\Binaries\Win64\NanosWorld-Win64-Shipping.exe", 1) { InstallRoot = @"C:\Games\nanos-world" };
        Assert.True(BackgroundManager.IsInsideGameInstall(@"C:\Games\nanos-world\Server\SomeFutureHelper.exe", game));
        Assert.True(BackgroundManager.IsInsideGameInstall(@"c:\games\NANOS-WORLD\x.exe", game));
        Assert.False(BackgroundManager.IsInsideGameInstall(@"C:\Games\nanos-world-other\x.exe", game));
        Assert.False(BackgroundManager.IsInsideGameInstall(@"C:\Program Files\Browser\browser.exe", game));
    }

    [Fact]
    public void Elite_reserve_is_never_a_single_core()
    {
        foreach (int cores in new[] { 6, 8, 12, 16 })
        {
            var sets = new List<CpuSetEntry>();
            uint id = 256;
            for (int c = 0; c < cores; c++)
                for (int t = 0; t < 2; t++) sets.Add(new CpuSetEntry(id++, 0, (byte)(c * 2 + t), (byte)(c * 2), 0, 0, false, false));
            var (plan, _) = ElitePlanner.PlanCores(new CpuTopologyInfo(sets.Count, cores, sets), null);
            Assert.NotNull(plan);
            Assert.True(plan!.ReserveCpuSetIds.Count >= 4, $"{cores} Kerne: Reserve {plan.ReserveCpuSetIds.Count} LP");
            Assert.True(plan.GameCpuSetIds.Count >= sets.Count * ElitePlanner.MinGameShare);
        }
    }

    [Fact]
    public void Boost_start_is_refused_when_the_journal_cannot_be_written()
    {
        using var dir = new TempDir();
        var journal = new ChangeJournal(dir.File("journal.json"));
        Assert.True(journal.ProbeWritable(out _));
        // Make the target unwritable: a directory with the journal's name blocks the atomic replace.
        string blocked = dir.File("blocked.json");
        Directory.CreateDirectory(blocked);
        var broken = new ChangeJournal(blocked);
        Assert.False(broken.ProbeWritable(out string? error));
        Assert.False(string.IsNullOrEmpty(error));
    }
}
