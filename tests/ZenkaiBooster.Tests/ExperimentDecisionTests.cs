using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Tests;

public class ExperimentDecisionTests
{
    private static MeasurementWindow W(double fps, double low, int frames = 1500, bool fg = true, double maxMs = 30, double covered = 1.0) =>
        new(15, fg, frames, fps, low, maxMs, covered, null, null);

    private static MeasurementWindow Sched(double p99Us, double preemptions, bool fg = true) =>
        new(15, fg, 0, null, null, null, null, p99Us, preemptions);

    [Fact]
    public void Mean_fps_gain_with_stable_lows_continues_to_control_window()
    {
        var (o, delta, _) = ExperimentDecision.Evaluate(W(100, 70), W(103, 70));
        Assert.Equal(ExperimentOutcome.Running, o);
        Assert.Equal(3.0, delta, 1);
    }

    [Fact]
    public void One_percent_low_gain_with_stable_mean_continues()
    {
        var (o, delta, _) = ExperimentDecision.Evaluate(W(100, 70), W(100, 73));
        Assert.Equal(ExperimentOutcome.Running, o);
        Assert.True(delta >= 4);
    }

    [Theory]
    [InlineData(101.0, 70.0)]   // +1 % mean: below the +2 % threshold
    [InlineData(103.0, 69.0)]   // +3 % mean but 1 % low −1.4 %
    [InlineData(99.5, 72.5)]    // +3.6 % low: below the +4 % threshold
    [InlineData(95.0, 65.0)]    // worse
    public void No_measurable_benefit_is_reverted(double trialFps, double trialLow)
    {
        Assert.Equal(ExperimentOutcome.Reverted, ExperimentDecision.Evaluate(W(100, 70), W(trialFps, trialLow)).Outcome);
    }

    [Fact]
    public void Control_falling_back_to_baseline_confirms_the_change()
    {
        var (o, delta, verdict) = ExperimentDecision.Evaluate(W(100, 70), W(103, 70), W(100.5, 70));
        Assert.Equal(ExperimentOutcome.Kept, o);
        Assert.True(delta > 2 && delta < 3, $"delta {delta}");
        Assert.False(string.IsNullOrWhiteSpace(verdict));
    }

    [Fact]
    public void Control_staying_high_means_the_gain_was_drift()
    {
        Assert.Equal(ExperimentOutcome.Inconclusive, ExperimentDecision.Evaluate(W(100, 70), W(103, 70), W(102.5, 70)).Outcome);
    }

    [Fact]
    public void Invalid_windows_are_inconclusive()
    {
        Assert.Equal(ExperimentOutcome.Inconclusive, ExperimentDecision.Evaluate(W(100, 70, frames: 150), W(110, 80)).Outcome);
        Assert.Equal(ExperimentOutcome.Inconclusive, ExperimentDecision.Evaluate(W(100, 70), W(110, 80, maxMs: 300)).Outcome);
        Assert.Equal(ExperimentOutcome.Inconclusive, ExperimentDecision.Evaluate(W(100, 70), W(110, 80, fg: false)).Outcome);
        Assert.Equal(ExperimentOutcome.Inconclusive, ExperimentDecision.Evaluate(W(100, 70), W(110, 80, covered: 0.5)).Outcome);
        Assert.Equal(ExperimentOutcome.Inconclusive, ExperimentDecision.Evaluate(W(100, 70), W(103, 70), W(100, 70, fg: false)).Outcome);
    }

    [Fact]
    public void Scheduler_fallback_without_frame_data()
    {
        Assert.Equal(ExperimentOutcome.Running, ExperimentDecision.Evaluate(Sched(1000, 100), Sched(850, 100)).Outcome);
        Assert.Equal(ExperimentOutcome.Reverted, ExperimentDecision.Evaluate(Sched(1000, 100), Sched(950, 100)).Outcome);
        Assert.Equal(ExperimentOutcome.Kept, ExperimentDecision.Evaluate(Sched(1000, 100), Sched(850, 100), Sched(990, 100)).Outcome);
    }

    // Pins the scheduler fallback exactly as documented in README.md ("Ersatzregel ohne FPS-Daten").
    [Theory]
    [InlineData(900.0, 105.0, ExperimentOutcome.Running)]   // p99 −10 %, preemptions +5 % → rule 1 at the boundary
    [InlineData(900.0, 106.0, ExperimentOutcome.Reverted)]  // p99 −10 %, preemptions +6 % → too much regression
    [InlineData(910.0, 100.0, ExperimentOutcome.Reverted)]  // p99 −9 % → below the 10 % threshold
    [InlineData(1050.0, 90.0, ExperimentOutcome.Running)]   // preemptions −10 %, p99 +5 % → rule 2 at the boundary
    [InlineData(1060.0, 90.0, ExperimentOutcome.Reverted)]  // preemptions −10 %, p99 +6 % → too much regression
    [InlineData(1000.0, 91.0, ExperimentOutcome.Reverted)]  // preemptions −9 % → below the 10 % threshold
    public void Scheduler_fallback_thresholds_match_documentation(double trialP99, double trialPreemptions, ExperimentOutcome expected)
    {
        Assert.Equal(expected, ExperimentDecision.Evaluate(Sched(1000, 100), Sched(trialP99, trialPreemptions)).Outcome);
    }

    [Fact]
    public void Scheduler_fallback_requires_control_fallback_and_foreground()
    {
        // Control keeps more than half of the trial's gain → drift, not kept.
        Assert.Equal(ExperimentOutcome.Inconclusive,
            ExperimentDecision.Evaluate(Sched(1000, 100), Sched(850, 100), Sched(900, 100)).Outcome);
        // Game in the background → window does not count.
        Assert.Equal(ExperimentOutcome.Inconclusive,
            ExperimentDecision.Evaluate(Sched(1000, 100), Sched(850, 100, fg: false)).Outcome);
    }

    [Fact]
    public void Frame_data_takes_precedence_over_scheduler_metrics()
    {
        // Scheduler metrics improve by 20 %, but FPS/1 % low do not → frame rule decides → reverted.
        var baseline = new MeasurementWindow(15, true, 1500, 100, 70, 30, 1.0, 1000, 100);
        var trial = new MeasurementWindow(15, true, 1500, 100, 70, 30, 1.0, 800, 80);
        Assert.Equal(ExperimentOutcome.Reverted, ExperimentDecision.Evaluate(baseline, trial).Outcome);
    }

    [Fact]
    public void Documented_thresholds_match_constants()
    {
        // README.md, section "Adaptive Core Engine", quotes these numbers.
        Assert.Equal(2, ExperimentDecision.KeepFpsGainPercent);
        Assert.Equal(4, ExperimentDecision.KeepLowGainPercent);
        Assert.Equal(1, ExperimentDecision.MaxRegressionPercent);
        Assert.Equal(10, ExperimentDecision.KeepSchedulerGainPercent);
        Assert.Equal(5, ExperimentDecision.MaxSchedulerRegressionPercent);
        Assert.Equal(250, ExperimentDecision.StallFrameTimeMs);
    }

    [Fact]
    public void Validate_reports_only_invalid_windows()
    {
        Assert.Null(ExperimentDecision.Validate(W(100, 70)));
        Assert.NotNull(ExperimentDecision.Validate(W(100, 70, frames: 10)));
        Assert.NotNull(ExperimentDecision.Validate(new MeasurementWindow(15, true, 0, null, null, null, null, null, null)));
    }
}
