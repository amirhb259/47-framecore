using ZenkaiBooster.Hardware;
using ZenkaiBooster.Optimization;

namespace ZenkaiBooster.Tests;

/// <summary>Topology-aware choice of background CPU sets with synthetic processor topologies (no real hardware involved).</summary>
public class CpuSetSelectionTests
{
    private const long MiB = 1024L * 1024;

    private static uint IdOf(int lp) => (uint)(0x100 + lp);

    private static CpuSetEntry Set(int lp, int core, int llc, byte eff = 0) =>
        new(IdOf(lp), 0, (byte)lp, (byte)core, (byte)llc, eff, Parked: false, Allocated: false);

    private static ulong Mask(int first, int count) => count >= 64 ? ulong.MaxValue : ((1UL << count) - 1) << first;

    private static L3CacheDomain Domain(int index, long mb, int firstLp, int count) =>
        new(index, mb * MiB, new[] { new ProcessorGroupMask(0, Mask(firstLp, count)) });

    private static CpuTopologyInfo Topo(IEnumerable<CpuSetEntry> sets, params L3CacheDomain[] l3)
    {
        var list = sets.ToList();
        return new CpuTopologyInfo(list.Count, list.Select(s => s.CoreIndex).Distinct().Count(), list) { L3Domains = l3 };
    }

    private static uint[] Ids(int first, int count) => Enumerable.Range(first, count).Select(IdOf).ToArray();

    /// <summary>16 cores / 32 threads, two CCDs; <paramref name="vcacheOnFirst"/> decides which CCD has the large L3.</summary>
    private static CpuTopologyInfo DualCcdX3D(bool vcacheOnFirst) =>
        Topo(Enumerable.Range(0, 32).Select(lp => Set(lp, lp / 2, lp < 16 ? 0 : 1)),
            Domain(0, vcacheOnFirst ? 96 : 32, 0, 16),
            Domain(1, vcacheOnFirst ? 32 : 96, 16, 16));

    [Fact]
    public void Dual_ccd_x3d_confines_background_to_the_ccd_with_the_smaller_l3()
    {
        var plan = CpuOptimizer.SelectBackgroundCpuSets(DualCcdX3D(vcacheOnFirst: true), 2, topologyAware: true);
        Assert.NotNull(plan);
        Assert.Equal(BackgroundCpuSetStrategy.SmallerL3Domain, plan!.Strategy);
        Assert.Equal(Ids(16, 16), plan.CpuSetIds);
        Assert.Contains("32 MB", plan.Description);
    }

    [Fact]
    public void Dual_ccd_x3d_with_vcache_on_the_second_ccd_keeps_that_ccd_for_the_game()
    {
        var plan = CpuOptimizer.SelectBackgroundCpuSets(DualCcdX3D(vcacheOnFirst: false), 2, topologyAware: true);
        Assert.Equal(BackgroundCpuSetStrategy.SmallerL3Domain, plan!.Strategy);
        Assert.Equal(Ids(0, 16), plan.CpuSetIds);
    }

    [Fact]
    public void Hybrid_8P_16E_confines_background_to_the_efficiency_cores()
    {
        // 8 P-cores with SMT (LP 0–15, class 1) + 16 E-cores without SMT (LP 16–31, class 0), one shared L3.
        var sets = Enumerable.Range(0, 16).Select(lp => Set(lp, lp / 2, 0, eff: 1))
            .Concat(Enumerable.Range(16, 16).Select(lp => Set(lp, lp - 8, 0, eff: 0)));
        var plan = CpuOptimizer.SelectBackgroundCpuSets(Topo(sets, Domain(0, 36, 0, 32)), 2, topologyAware: true);
        Assert.Equal(BackgroundCpuSetStrategy.EfficiencyCores, plan!.Strategy);
        Assert.Equal(Ids(16, 16), plan.CpuSetIds);
        Assert.Contains("E-Kerne", plan.Description);
    }

    [Fact]
    public void Single_ccd_8_core_smt_keeps_the_last_n_logical_processors()
    {
        var topo = Topo(Enumerable.Range(0, 16).Select(lp => Set(lp, lp / 2, 0)), Domain(0, 96, 0, 16));
        var plan = CpuOptimizer.SelectBackgroundCpuSets(topo, 2, topologyAware: true);
        Assert.Equal(BackgroundCpuSetStrategy.LastLogicalProcessors, plan!.Strategy);
        Assert.Equal(Ids(14, 2), plan.CpuSetIds);
    }

    [Fact]
    public void Four_cores_without_smt_keep_the_last_n_and_never_all_processors()
    {
        var topo = Topo(Enumerable.Range(0, 4).Select(lp => Set(lp, lp, 0)), Domain(0, 8, 0, 4));
        Assert.Equal(Ids(2, 2), CpuOptimizer.SelectBackgroundCpuSets(topo, 2, true)!.CpuSetIds);
        // Count above the processor count is clamped to all but one.
        Assert.Equal(Ids(1, 3), CpuOptimizer.SelectBackgroundCpuSets(topo, 10, true)!.CpuSetIds);
        Assert.Equal(Ids(3, 1), CpuOptimizer.SelectBackgroundCpuSets(topo, 0, true)!.CpuSetIds);
    }

    [Fact]
    public void Two_symmetric_l3_domains_use_the_last_domain()
    {
        var topo = Topo(Enumerable.Range(0, 24).Select(lp => Set(lp, lp / 2, lp < 12 ? 0 : 1)),
            Domain(0, 32, 0, 12), Domain(1, 32, 12, 12));
        var plan = CpuOptimizer.SelectBackgroundCpuSets(topo, 2, true);
        Assert.Equal(BackgroundCpuSetStrategy.LastL3Domain, plan!.Strategy);
        Assert.Equal(Ids(12, 12), plan.CpuSetIds);
    }

    [Fact]
    public void Without_cache_sizes_the_cpu_set_llc_index_groups_the_domains()
    {
        // L3 sizes unknown (GetLogicalProcessorInformationEx failed): LastLevelCacheIndex still splits the CCDs.
        var topo = Topo(Enumerable.Range(0, 16).Select(lp => Set(lp, lp / 2, lp < 8 ? 0 : 1)));
        var plan = CpuOptimizer.SelectBackgroundCpuSets(topo, 2, true);
        Assert.Equal(BackgroundCpuSetStrategy.LastL3Domain, plan!.Strategy);
        Assert.Equal(Ids(8, 8), plan.CpuSetIds);
    }

    [Fact]
    public void Topology_awareness_off_restores_the_v2_behaviour()
    {
        var plan = CpuOptimizer.SelectBackgroundCpuSets(DualCcdX3D(vcacheOnFirst: true), 3, topologyAware: false);
        Assert.Equal(BackgroundCpuSetStrategy.LastLogicalProcessors, plan!.Strategy);
        Assert.Equal(Ids(29, 3), plan.CpuSetIds);
    }

    [Fact]
    public void Single_logical_processor_or_missing_topology_gives_no_plan()
    {
        Assert.Null(CpuOptimizer.SelectBackgroundCpuSets(Topo(new[] { Set(0, 0, 0) }), 2, true));
        Assert.Null(CpuOptimizer.SelectBackgroundCpuSets(new CpuTopologyInfo(8, 8, Array.Empty<CpuSetEntry>()), 2, true));
        Assert.Null(CpuOptimizer.SelectBackgroundCpuSets(null!, 2, true));
    }

    [Fact]
    public void Domains_of_single_processors_are_not_treated_as_ccds()
    {
        // e.g. a VM reporting a separate "LLC" per vCPU: no meaningful CCD split → last N logical processors.
        var topo = Topo(Enumerable.Range(0, 6).Select(lp => Set(lp, lp, lp)));
        var plan = CpuOptimizer.SelectBackgroundCpuSets(topo, 2, true);
        Assert.Equal(BackgroundCpuSetStrategy.LastLogicalProcessors, plan!.Strategy);
        Assert.Equal(Ids(4, 2), plan.CpuSetIds);
    }

    [Fact]
    public void Unmatched_l3_masks_fall_back_to_the_llc_index()
    {
        // L3 domain list does not cover the second CCD → measured sizes are not used, LLC index grouping instead.
        var topo = Topo(Enumerable.Range(0, 16).Select(lp => Set(lp, lp / 2, lp < 8 ? 0 : 1)), Domain(0, 96, 0, 8));
        var plan = CpuOptimizer.SelectBackgroundCpuSets(topo, 2, true);
        Assert.Equal(BackgroundCpuSetStrategy.LastL3Domain, plan!.Strategy);
        Assert.Equal(Ids(8, 8), plan.CpuSetIds);
    }
}
