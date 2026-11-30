using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;
using ZenkaiBooster.Monitoring;
using ZenkaiBooster.Overlay;

namespace ZenkaiBooster.Tests;

public class SmartStabilizerStatisticsTests
{
    [Fact]
    public void Percentiles_use_nearest_rank_and_jitter_is_mean_abs_delta()
    {
        // 1000 frames: 990 × 10 ms, 9 × 20 ms, 1 × 40 ms
        var ft = Enumerable.Repeat(10.0, 990).Concat(Enumerable.Repeat(20.0, 9)).Append(40.0).ToArray();
        var s = FrameStatistics.Compute(ft)!;
        Assert.Equal(10.0, s.P95FrameTimeMs, 3);   // 50th largest
        Assert.Equal(20.0, s.P99FrameTimeMs, 3);   // 10th largest
        Assert.Equal(40.0, s.P999FrameTimeMs, 3);  // largest
        // deltas: 10→20 once (10 ms), 20→40 once (20 ms) → 30 / 999
        Assert.Equal(30.0 / 999, s.JitterMs, 3);
        Assert.False(s.TailReliable);
    }

    [Fact]
    public void Hitches_are_counted_and_tail_is_reliable_with_enough_frames()
    {
        var ft = Enumerable.Repeat(8.0, 2500).ToList();
        ft[100] = 300; ft[2000] = 400;
        var s = FrameStatistics.Compute(ft.ToArray())!;
        Assert.Equal(2, s.HitchCount);
        Assert.Equal(700, s.HitchTimeMs, 1);
        Assert.True(s.TailReliable);
        Assert.Equal(0.0, FrameStatistics.Compute(Enumerable.Repeat(8.0, 100).ToArray())!.JitterMs, 6);
    }

    [Fact]
    public void Lows_are_unchanged_by_the_larger_percentile_heap()
    {
        // 1 % low must still be the average of the slowest 1 % even though the heap now holds the slowest 5 %.
        var ft = Enumerable.Repeat(10.0, 950).Concat(Enumerable.Repeat(15.0, 40)).Concat(Enumerable.Repeat(30.0, 10)).ToArray();
        var s = FrameStatistics.Compute(ft)!;
        Assert.Equal(1000.0 / 30, s.OnePercentLowFps, 1);
    }
}

public class StutterAnalyzerTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0);

    private static StutterSample S(int i, int spikes, double? dpc = 2, double? faults = 10, double? bg = 3, double? read = 1) =>
        new(T0.AddSeconds(i), 60, spikes, dpc, faults, 50, 2, 10, read, bg, null);

    [Fact]
    public void Dpc_storms_coinciding_with_spikes_are_named_as_cause()
    {
        var a = new StutterAnalyzer();
        StutterReport r = StutterReport.Empty;
        for (int i = 0; i < 120; i++)
        {
            bool spike = i % 4 == 0;
            r = a.Update(S(i, spike ? 2 : 0, dpc: spike ? 25 : 2));
        }
        Assert.True(r.Active);
        Assert.Equal(StutterCause.Dpc, r.Cause);
        Assert.True(r.FixableBySystem);
        Assert.True(r.Confidence > 0.5);
    }

    [Fact]
    public void Spikes_without_any_coinciding_signal_are_unexplained()
    {
        var a = new StutterAnalyzer();
        StutterReport r = StutterReport.Empty;
        for (int i = 0; i < 120; i++) r = a.Update(S(i, i % 4 == 0 ? 2 : 0));
        Assert.True(r.Active);
        Assert.Equal(StutterCause.Unexplained, r.Cause);
        Assert.False(r.FixableBySystem);
    }

    [Fact]
    public void Smooth_frames_report_no_stutter()
    {
        var a = new StutterAnalyzer();
        StutterReport r = StutterReport.Empty;
        for (int i = 0; i < 90; i++) r = a.Update(S(i, 0, dpc: 30));
        Assert.False(r.Active);
        Assert.Equal(StutterCause.None, r.Cause);
    }

    [Fact]
    public void Unmeasured_signals_are_never_used()
    {
        var a = new StutterAnalyzer();
        StutterReport r = StutterReport.Empty;
        for (int i = 0; i < 120; i++) r = a.Update(new StutterSample(T0.AddSeconds(i), 60, i % 4 == 0 ? 2 : 0, null, null, null, null, null, null, null, null));
        Assert.Empty(r.Scores);
        Assert.Equal(StutterCause.Unexplained, r.Cause);
    }

    [Fact]
    public void Spike_triggered_kernel_windows_can_confirm_contention()
    {
        var a = new StutterAnalyzer();
        var contended = new SchedulerStats(DateTime.UtcNow, 3, true, null, 1000, 50, 100, 900, 1, 3,
            new[] { new ContentionSample("x", 1, 150, 15) }, Array.Empty<DriverLatency>());
        a.AddKernelWindow(T0.AddSeconds(10), contended, true);
        a.AddKernelWindow(T0.AddSeconds(40), contended, true);
        StutterReport r = StutterReport.Empty;
        for (int i = 0; i < 90; i++) r = a.Update(S(i, i % 4 == 0 ? 2 : 0));
        Assert.Equal(StutterCause.CpuContention, r.Cause);
        Assert.Contains("Kernel-Messung", r.Evidence);
    }
}

public class StabilityDecisionTests
{
    private static MeasurementWindow W(double fps, double low, int spikes, double jitter, double p99 = 20, double seconds = 30,
        double? hitch = 0, double maxMs = 30) =>
        new(seconds, true, (int)(fps * seconds), fps, low, maxMs, 1.0, null, null)
        { SpikeCount = spikes, JitterMs = jitter, P99FrameMs = p99, HitchTimeMs = hitch };

    [Fact]
    public void Significant_spike_reduction_is_kept_after_a_control_that_falls_back()
    {
        var b = W(100, 60, 30, 1.0);
        var t = W(100, 62, 8, 0.95);
        var s1 = ExperimentDecision.Evaluate(b, t, null, ExperimentObjective.Stability);
        Assert.Equal(ExperimentOutcome.Running, s1.Outcome);
        var c = W(100, 60, 24, 1.0, seconds: 20);
        var s2 = ExperimentDecision.Evaluate(b, t, c, ExperimentObjective.Stability);
        Assert.Equal(ExperimentOutcome.Kept, s2.Outcome);
        Assert.Contains("Ruckler", s2.Verdict);
    }

    [Fact]
    public void Too_few_spikes_fall_back_to_the_throughput_rules()
    {
        // 4 → 1 spikes is not significant; mean FPS unchanged → throughput rules reject it
        var r = ExperimentDecision.Evaluate(W(100, 60, 4, 1.0), W(100, 60, 1, 1.0), null, ExperimentObjective.Stability);
        Assert.Equal(ExperimentOutcome.Reverted, r.Outcome);
    }

    [Fact]
    public void Control_that_stays_smooth_makes_the_result_inconclusive()
    {
        var b = W(100, 60, 30, 1.0);
        var t = W(100, 62, 8, 1.0);
        var c = W(100, 60, 9, 1.0, seconds: 20);
        Assert.Equal(ExperimentOutcome.Inconclusive, ExperimentDecision.Evaluate(b, t, c, ExperimentObjective.Stability).Outcome);
    }

    [Fact]
    public void Jitter_reduction_is_kept_when_confirmed()
    {
        var b = W(100, 60, 3, 2.0);
        var t = W(100, 61, 3, 1.5);
        var c = W(100, 60, 3, 1.95, seconds: 20);
        Assert.Equal(ExperimentOutcome.Running, ExperimentDecision.Evaluate(b, t, null, ExperimentObjective.Stability).Outcome);
        Assert.Equal(ExperimentOutcome.Kept, ExperimentDecision.Evaluate(b, t, c, ExperimentObjective.Stability).Outcome);
    }

    [Fact]
    public void A_stability_gain_that_costs_fps_is_not_kept_without_the_limiter()
    {
        var r = ExperimentDecision.Evaluate(W(100, 60, 30, 2.0), W(95, 60, 5, 1.0), null, ExperimentObjective.Stability);
        Assert.Equal(ExperimentOutcome.Reverted, r.Outcome);
    }

    [Fact]
    public void Limiter_may_lower_fps_to_the_cap_and_is_judged_by_stability()
    {
        var b = W(120, 70, 20, 3.0);
        var t = W(110, 80, 4, 1.2) with { FrameCapped = true };
        var r = ExperimentDecision.Evaluate(b, t, null, ExperimentObjective.Stability, limiterCapFps: 110);
        Assert.Equal(ExperimentOutcome.Running, r.Outcome);
    }

    [Fact]
    public void Limiter_that_did_not_hold_fails()
    {
        var r = ExperimentDecision.Evaluate(W(120, 70, 20, 3.0), W(121, 70, 20, 3.0), null, ExperimentObjective.Stability, limiterCapFps: 110);
        Assert.Equal(ExperimentOutcome.Failed, r.Outcome);
    }

    [Fact]
    public void A_real_hitch_no_longer_invalidates_the_window()
    {
        var w = W(100, 60, 10, 1.0, hitch: 400, maxMs: 400);
        Assert.Null(ExperimentDecision.Validate(w));
        var loading = W(100, 60, 10, 1.0, hitch: 2500, maxMs: 900);
        Assert.NotNull(ExperimentDecision.Validate(loading));
        // legacy windows (no hitch data) keep the old 250 ms rule
        Assert.NotNull(ExperimentDecision.Validate(W(100, 60, 10, 1.0, hitch: null, maxMs: 400)));
    }
}

public class StabilizerPolicyTests
{
    private static BottleneckReport Report(LimitKind primary, params LimitKind[] more)
    {
        var f = new List<LimitFinding>();
        if (primary is not (LimitKind.Balanced or LimitKind.Unknown)) f.Add(new LimitFinding(primary, "", "", 60));
        f.AddRange(more.Select(k => new LimitFinding(k, "", "", 60)));
        return new BottleneckReport(DateTime.UtcNow, primary, "", "", "", f, Array.Empty<SignalStatus>(), null);
    }

    private static StutterReport Stutter(StutterCause c) =>
        StutterReport.Empty with { Active = true, Cause = c };

    [Theory]
    [InlineData(StutterCause.Memory, AdaptiveAction.ContenderMemoryPriority)]
    [InlineData(StutterCause.StorageContention, AdaptiveAction.DiskContenderThrottle)]
    [InlineData(StutterCause.GameStreaming, AdaptiveAction.DiskContenderThrottle)]
    [InlineData(StutterCause.GpuContention, AdaptiveAction.GpuContenderThrottle)]
    [InlineData(StutterCause.CpuContention, AdaptiveAction.ContenderEcoQos)]
    [InlineData(StutterCause.Dpc, AdaptiveAction.GameQos)]
    public void Stutter_causes_map_to_their_actions_even_when_gpu_bound(StutterCause cause, AdaptiveAction expected)
    {
        var report = Report(LimitKind.Gpu);
        var plan = BottleneckActionPolicy.WithStutter(BottleneckActionPolicy.Plan(report), Stutter(cause), false, false, report);
        Assert.Contains(expected, plan.Allowed);
        Assert.Equal(cause, plan.StutterFocus);
        Assert.True(BottleneckActionPolicy.StutterBonus(expected, cause) > 0);
    }

    [Fact]
    public void Unfixable_causes_add_a_note_but_no_action_and_vetoes_stay()
    {
        var report = Report(LimitKind.Cpu, LimitKind.ThermalThrottling);
        var basePlan = BottleneckActionPolicy.Plan(report);
        var plan = BottleneckActionPolicy.WithStutter(basePlan, Stutter(StutterCause.Unexplained), true, false, report);
        Assert.Equal(basePlan.Allowed.OrderBy(x => x), plan.Allowed.Where(a => a != AdaptiveAction.GpuContenderThrottle).OrderBy(x => x));
        Assert.DoesNotContain(AdaptiveAction.PowerPlan, plan.Allowed);
        Assert.Contains(plan.Notes, n => n.Contains("nicht behebbar"));
    }

    [Fact]
    public void Limiter_only_when_allowed_and_never_under_a_user_cap()
    {
        var gpu = Report(LimitKind.Gpu);
        Assert.Contains(AdaptiveAction.SmartLimiter, BottleneckActionPolicy.WithStutter(BottleneckActionPolicy.Plan(gpu), null, false, true, gpu).Allowed);
        Assert.DoesNotContain(AdaptiveAction.SmartLimiter, BottleneckActionPolicy.WithStutter(BottleneckActionPolicy.Plan(gpu), null, false, false, gpu).Allowed);
        var cap = Report(LimitKind.FrameCap);
        Assert.DoesNotContain(AdaptiveAction.SmartLimiter, BottleneckActionPolicy.WithStutter(BottleneckActionPolicy.Plan(cap), Stutter(StutterCause.Unexplained), false, true, cap).Allowed);
    }

    [Fact]
    public void Own_limiter_cap_does_not_block_the_other_experiments()
    {
        var report = Report(LimitKind.FrameCap, LimitKind.BackgroundContention);
        Assert.False(BottleneckActionPolicy.Plan(report).AnyAllowed);
        var plan = BottleneckActionPolicy.Plan(report, ownCapActive: true);
        Assert.Equal(LimitKind.BackgroundContention, plan.Focus);
        Assert.Contains(AdaptiveAction.ContenderEcoQos, plan.Allowed);
    }
}

public class FramePacingTests
{
    private static FrameStats Stats(double fps, double p95Ms, int n = 3000) =>
        new(fps, 1000 / fps, fps * 0.8, fps * 0.7, 30, n, Array.Empty<double>()) { P95FrameTimeMs = p95Ms };

    [Fact]
    public void Gpu_bound_caps_five_percent_below_the_mean()
    {
        var (fps, _) = SmartStabilizer.LimiterTarget(Stats(100, 11), 98, 240, true, 30, 300);
        Assert.Equal(95, fps);
    }

    [Fact]
    public void Vrr_keeps_the_cap_below_the_refresh_rate()
    {
        var (fps, _) = SmartStabilizer.LimiterTarget(Stats(180, 6.0), 99, 144, null, 30, 300);
        Assert.Equal(139, fps); // 144 − max(3, ceil(4.32)) = 139
    }

    [Fact]
    public void Without_vrr_the_cap_never_exceeds_the_refresh_rate()
    {
        var (fps, _) = SmartStabilizer.LimiterTarget(Stats(200, 5.5), 70, 144, false, 30, 300);
        Assert.Equal(144, fps);
    }

    [Fact]
    public void Too_costly_or_useless_caps_are_rejected()
    {
        Assert.Null(SmartStabilizer.LimiterTarget(Stats(100, 20), 70, null, null, 30, 300).Fps);   // 50 FPS would cost 50 %
        Assert.Null(SmartStabilizer.LimiterTarget(Stats(100, 10, n: 200), 98, null, null, 30, 300).Fps); // too few frames
    }

    [Fact]
    public void Guard_flags_sustained_degradation_and_severe_drops()
    {
        var r = new SmartStabilizer.GuardReference(60, 2, 1.0);
        FrameStats Now(double low, double spikes, double jit) =>
            new(100, 10, low, low * 0.8, 30, 3000, Array.Empty<double>()) { SpikesPerMinute = spikes, JitterMs = jit };
        Assert.Equal(SmartStabilizer.GuardVerdict.Ok, SmartStabilizer.Guard(r, Now(59, 3, 1.0)));
        Assert.Equal(SmartStabilizer.GuardVerdict.Degraded, SmartStabilizer.Guard(r, Now(52, 7, 1.0)));
        Assert.Equal(SmartStabilizer.GuardVerdict.Severe, SmartStabilizer.Guard(r, Now(40, 12, 2.0)));
    }
}

public class LatencyDiagnosticsTests
{
    [Fact]
    public void Windowed_vsync_without_vrr_and_full_gpu_are_reported()
    {
        var f = new FrameStats(60, 16.7, 50, 40, 30, 3000, Array.Empty<double>());
        var r = LatencyDiagnostics.Evaluate(new PresentParameters(600, 1, 0, 1), GameDisplayMode.Windowed, 60, false, 99, f, 3, 200, false);
        Assert.Contains("Fenstermodus", r.PresentMode);
        Assert.Contains("VSync an", r.PresentMode);
        Assert.Equal(3, r.Issues.Count);
    }

    [Fact]
    public void Clean_fullscreen_setup_reports_no_issue()
    {
        var f = new FrameStats(140, 7.1, 120, 100, 12, 3000, Array.Empty<double>());
        var r = LatencyDiagnostics.Evaluate(new PresentParameters(600, 0, 1, 0), GameDisplayMode.Borderless, 165, true, 80, f, 3, 200, false);
        Assert.Empty(r.Issues);
        Assert.Contains("Tearing erlaubt", r.PresentMode);
    }
}

public class EngineCoordinationTests
{
    [Theory]
    [InlineData(AdaptiveAction.EliteCpuPower, AdaptiveAction.PowerPlan, true)]
    [InlineData(AdaptiveAction.PowerPlan, AdaptiveAction.EliteCpuPower, true)]
    [InlineData(AdaptiveAction.ContenderCpuSets, AdaptiveAction.EliteCorePartition, true)]
    [InlineData(AdaptiveAction.EliteCorePartition, AdaptiveAction.ContenderCpuSets, true)]
    [InlineData(AdaptiveAction.ContenderEcoQos, AdaptiveAction.EliteCorePartition, false)]
    [InlineData(AdaptiveAction.PowerPlan, AdaptiveAction.PowerPlan, false)]
    [InlineData(AdaptiveAction.SmartLimiter, AdaptiveAction.EliteGpuPriority, false)]
    public void Actions_writing_the_same_setting_never_coexist(AdaptiveAction candidate, AdaptiveAction kept, bool conflict)
    {
        Assert.Equal(conflict, AdaptiveCoreEngine.Conflicts(candidate, new[] { kept }));
    }

    [Fact]
    public void Elevated_relaunch_carries_the_limiter_opt_in_only_when_given()
    {
        var game = new GameProcessInfo(4711, "NanosWorld-Win64-Shipping", @"C:\x\NanosWorld-Win64-Shipping.exe", 1234);
        Assert.DoesNotContain("--allow-limiter", ZenkaiBooster.ViewModels.MainViewModel.BuildElevatedStartArguments(game));
        Assert.EndsWith("--allow-limiter", ZenkaiBooster.ViewModels.MainViewModel.BuildElevatedStartArguments(game, true));
        Assert.True(ZenkaiBooster.ViewModels.MainViewModel.TryGetConsentedGame(
            ZenkaiBooster.ViewModels.MainViewModel.BuildElevatedStartArguments(game, true).Split(' '), out int pid, out long st));
        Assert.Equal(4711, pid);
        Assert.Equal(1234, st);
    }
}
