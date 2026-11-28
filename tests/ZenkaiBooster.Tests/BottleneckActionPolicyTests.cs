using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Tests;

/// <summary>Bottleneck → action selection and the rollback rule (pure, simulated reports).</summary>
public class BottleneckActionPolicyTests
{
    private static BottleneckReport Report(LimitKind primary, params (LimitKind Kind, double Seconds)[] secondary)
    {
        var findings = new List<LimitFinding>();
        if (primary is not (LimitKind.Balanced or LimitKind.Unknown)) findings.Add(new LimitFinding(primary, primary.ToString(), "", 60));
        findings.AddRange(secondary.Select(s => new LimitFinding(s.Kind, s.Kind.ToString(), "", s.Seconds)));
        return new BottleneckReport(DateTime.UtcNow, primary, primary.ToString(), "", "", findings, Array.Empty<SignalStatus>(), null);
    }

    private static readonly AdaptiveAction[] CpuSide =
    {
        AdaptiveAction.PowerPlan, AdaptiveAction.GamePriority, AdaptiveAction.GameQos,
        AdaptiveAction.ContenderEcoQos, AdaptiveAction.ContenderCpuSets
    };

    [Fact]
    public void No_report_keeps_the_vendor_neutral_cpu_side_set()
    {
        var plan = BottleneckActionPolicy.Plan(null);
        Assert.False(plan.FromReport);
        Assert.Equal(CpuSide.OrderBy(a => a), plan.Allowed.OrderBy(a => a));
    }

    [Theory]
    [InlineData(LimitKind.Gpu, "GPU-limitiert")]
    [InlineData(LimitKind.FrameCap, "FPS-Limit")]
    [InlineData(LimitKind.VramPressure, "Grafikspeicher")]
    [InlineData(LimitKind.WrongGpu, "falschen GPU")]
    public void Limits_that_no_cpu_change_can_lift_run_nothing_and_explain_why(LimitKind primary, string note)
    {
        var plan = BottleneckActionPolicy.Plan(Report(primary));
        Assert.False(plan.AnyAllowed);
        Assert.Contains(plan.Notes, n => n.Contains(note));
    }

    [Fact]
    public void Game_thread_limit_gets_game_qos_priority_power_plan_and_contenders()
    {
        var plan = BottleneckActionPolicy.Plan(Report(LimitKind.CpuGameThread));
        Assert.Contains(AdaptiveAction.GameQos, plan.Allowed);
        Assert.Contains(AdaptiveAction.GamePriority, plan.Allowed);
        Assert.Contains(AdaptiveAction.PowerPlan, plan.Allowed);
        Assert.Contains(AdaptiveAction.ContenderEcoQos, plan.Allowed);
        Assert.DoesNotContain(AdaptiveAction.ContenderMemoryPriority, plan.Allowed);
    }

    [Fact]
    public void Background_contention_gets_contender_actions_but_no_power_plan()
    {
        var plan = BottleneckActionPolicy.Plan(Report(LimitKind.BackgroundContention));
        Assert.Contains(AdaptiveAction.ContenderEcoQos, plan.Allowed);
        Assert.Contains(AdaptiveAction.ContenderCpuSets, plan.Allowed);
        Assert.DoesNotContain(AdaptiveAction.PowerPlan, plan.Allowed);
    }

    [Theory]
    [InlineData(LimitKind.CpuClockLimit)]
    [InlineData(LimitKind.ThermalThrottling)]
    [InlineData(LimitKind.PowerLimit)]
    public void Thermal_or_power_limits_veto_the_power_plan(LimitKind limit)
    {
        var plan = BottleneckActionPolicy.Plan(Report(LimitKind.CpuGameThread, (limit, 10)));
        Assert.DoesNotContain(AdaptiveAction.PowerPlan, plan.Allowed);
        Assert.Contains(AdaptiveAction.GameQos, plan.Allowed);
        Assert.Contains(plan.Notes, n => n.Contains("nicht verwendet"));
    }

    [Fact]
    public void Ram_pressure_maps_to_memory_priority_even_when_gpu_bound()
    {
        var plan = BottleneckActionPolicy.Plan(Report(LimitKind.Gpu, (LimitKind.RamPressure, 20)));
        Assert.Equal(new[] { AdaptiveAction.ContenderMemoryPriority }, plan.Allowed.ToArray());
        Assert.Contains(plan.Notes, n => n.Contains("bereinigt"));
    }

    [Fact]
    public void Storage_maps_to_disk_contender_throttle()
    {
        var plan = BottleneckActionPolicy.Plan(Report(LimitKind.Storage));
        Assert.Equal(new[] { AdaptiveAction.DiskContenderThrottle }, plan.Allowed.ToArray());
        Assert.Equal(4, BottleneckActionPolicy.FocusBonus(AdaptiveAction.DiskContenderThrottle, LimitKind.Storage));
    }

    [Fact]
    public void Balanced_allows_the_cpu_side_set()
    {
        var plan = BottleneckActionPolicy.Plan(Report(LimitKind.Balanced));
        Assert.True(plan.FromReport);
        Assert.Equal(CpuSide.OrderBy(a => a), plan.Allowed.OrderBy(a => a));
    }

    [Fact]
    public void Kept_power_plan_is_rolled_back_only_under_a_sustained_heat_or_power_limit()
    {
        Assert.False(BottleneckActionPolicy.ShouldRollBack(AdaptiveAction.PowerPlan, Report(LimitKind.CpuGameThread), out _));
        Assert.False(BottleneckActionPolicy.ShouldRollBack(AdaptiveAction.PowerPlan,
            Report(LimitKind.CpuGameThread, (LimitKind.CpuClockLimit, 10)), out _));      // short peak
        Assert.True(BottleneckActionPolicy.ShouldRollBack(AdaptiveAction.PowerPlan,
            Report(LimitKind.CpuGameThread, (LimitKind.CpuClockLimit, 45)), out string why));
        Assert.Contains("Wärme", why);
        Assert.True(BottleneckActionPolicy.ShouldRollBack(AdaptiveAction.PowerPlan,
            Report(LimitKind.Gpu, (LimitKind.ThermalThrottling, 31)), out _));
        // other kept changes are not affected by heat/power limits
        Assert.False(BottleneckActionPolicy.ShouldRollBack(AdaptiveAction.GameQos,
            Report(LimitKind.CpuGameThread, (LimitKind.ThermalThrottling, 120)), out _));
        Assert.False(BottleneckActionPolicy.ShouldRollBack(AdaptiveAction.PowerPlan, null, out _));
    }
}
