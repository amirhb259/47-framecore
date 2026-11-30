using System.Globalization;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Adaptive;

/// <summary>
/// One measurement window of an experiment (baseline, trial or control).
/// Frame metrics come from the DXGI frame monitor, the scheduler metrics (fallback objective) from kernel ETW.
/// </summary>
/// <param name="Seconds">Nominal window length.</param>
/// <param name="GameInForeground">The game owned the foreground window during every sample of the window.</param>
/// <param name="FrameCount">Frames in the window (0 when no frame data).</param>
/// <param name="MeanFps">Mean FPS, null when no frame data is available.</param>
/// <param name="Low1Fps">1 % low FPS, null when no frame data is available.</param>
/// <param name="MaxFrameTimeMs">Longest frame of the window, null when no frame data is available.</param>
/// <param name="CoveredFraction">
/// Sum of frame times / window length. The frame monitor drops pauses > 1 s, so a loading hitch shows up as a gap
/// (fraction well below 1) instead of a long frame. Null when no frame data is available.
/// </param>
/// <param name="ReadyLatencyP99Us">Game threads ready → running p99 (kernel ETW), null when not measured.</param>
/// <param name="PreemptionsPerSec">Involuntary preemptions of game threads by other processes, null when not measured.</param>
/// <param name="FirstHalfFps">Mean FPS of the first half of the window (scene-change check), null when unknown.</param>
/// <param name="SecondHalfFps">Mean FPS of the second half of the window, null when unknown.</param>
/// <param name="FrameCapped">
/// Frames are paced uniformly (FPS limit, VSync, driver frame-rate target or a GPU-bound steady scene): mean FPS cannot rise
/// through a CPU-side change, so only the 1 % low may decide.
/// </param>
public sealed record MeasurementWindow(
    double Seconds,
    bool GameInForeground,
    int FrameCount,
    double? MeanFps,
    double? Low1Fps,
    double? MaxFrameTimeMs,
    double? CoveredFraction,
    double? ReadyLatencyP99Us,
    double? PreemptionsPerSec,
    double? FirstHalfFps = null,
    double? SecondHalfFps = null,
    bool FrameCapped = false)
{
    /// <summary>Stutter spikes in the window (SMART FPS STABILIZER), null when not measured.</summary>
    public int? SpikeCount { get; init; }
    /// <summary>Frame-time jitter (mean |Δ| of consecutive frame times, ms), null when not measured.</summary>
    public double? JitterMs { get; init; }
    /// <summary>P99 frame time (ms), null when not measured.</summary>
    public double? P99FrameMs { get; init; }
    /// <summary>
    /// Summed length of hitches (&gt; 250 ms frames) in ms. When set, a window is only invalid when hitches take more than
    /// <see cref="ExperimentDecision.MaxHitchShare"/> of it (loading) – a real stutter is measured, not discarded. Null =
    /// legacy rule (any frame &gt; 250 ms invalidates the window).
    /// </summary>
    public double? HitchTimeMs { get; init; }
}

/// <summary>What an experiment optimizes.</summary>
public enum ExperimentObjective
{
    /// <summary>Mean FPS / 1 % low (the original rules).</summary>
    Throughput,
    /// <summary>SMART FPS STABILIZER: spike rate and frame-time jitter first, throughput rules as fallback.</summary>
    Stability
}

/// <summary>
/// Pure keep/revert decision of the A/B/A experiment protocol (no I/O, deterministic – unit-testable).
/// <para>Stage 1 (<c>control == null</c>): baseline vs. trial →
/// <see cref="ExperimentOutcome.Running"/> = trial is better, continue with the control window;
/// <see cref="ExperimentOutcome.Reverted"/> = not better; <see cref="ExperimentOutcome.Inconclusive"/> = invalid window.</para>
/// <para>Stage 2 (control given): <see cref="ExperimentOutcome.Kept"/> = trial better and the control window (change
/// reverted) fell back towards the baseline; otherwise <see cref="ExperimentOutcome.Inconclusive"/> (or the stage-1 result
/// when stage 1 already failed).</para>
/// Keep rules (frame data): mean FPS ≥ +2 % and 1 % low not worse than −1 %, OR 1 % low ≥ +4 % and mean FPS not worse
/// than −1 %. Windows with &lt; 200 frames, a stall (&gt; 250 ms frame or a measurement gap) or the game not in the
/// foreground are invalid. Fallback without frame data (scheduler metrics, lower is better): ready-latency p99 ≥ 10 %
/// lower and preemptions not more than 5 % higher, OR preemptions ≥ 10 % lower and p99 not more than 5 % higher.
/// "Falls back towards baseline": the control window keeps at most half of the trial's gain in the deciding metric.
/// </summary>
public static class ExperimentDecision
{
    public const int MinFrames = 200;
    public const double StallFrameTimeMs = 250;
    /// <summary>Below this share of the window covered by frames there was a pause/loading gap (= stall).</summary>
    public const double MinCoveredFraction = 0.85;

    public const double KeepFpsGainPercent = 2;
    public const double KeepLowGainPercent = 4;
    public const double MaxRegressionPercent = 1;
    public const double KeepSchedulerGainPercent = 10;
    public const double MaxSchedulerRegressionPercent = 5;
    /// <summary>The control window may retain at most this fraction of the trial's gain.</summary>
    public const double ControlFallbackFraction = 0.5;
    /// <summary>Max. difference (deciding metric and mean FPS) between baseline A and control A' – larger = scene changed.</summary>
    public const double MaxBaselineDriftPercent = 5;
    /// <summary>Same for the scheduler fallback (ETW metrics are noisier).</summary>
    public const double MaxSchedulerDriftPercent = 15;
    /// <summary>The confirmed effect must be at least this multiple of the A↔A' drift.</summary>
    public const double EffectToDriftRatio = 2;
    /// <summary>Max. difference between the halves of one window – larger = the scene changed during the window.</summary>
    public const double MaxIntraWindowDriftPercent = 10;
    /// <summary>Share of frames within ±<see cref="CapPacingTolerance"/> of the median that marks uniform (limited) pacing.</summary>
    public const double CapPacingShare = 0.9;
    public const double CapPacingTolerance = 0.04;
    /// <summary>Minimum frames for the pacing analysis.</summary>
    public const int CapMinFrames = 60;

    /// <summary>
    /// True when the frame times are paced uniformly – the typical signature of an FPS limit, VSync, a driver frame-rate
    /// target (FRTC / Chill / NVCP) or a steady GPU-bound scene. Pure; unit-tested.
    /// </summary>
    public static bool LooksFrameCapped(IReadOnlyList<double>? frameTimesMs)
    {
        if (frameTimesMs is null || frameTimesMs.Count < CapMinFrames) return false;
        var sorted = frameTimesMs.Where(v => v > 0 && double.IsFinite(v)).OrderBy(v => v).ToArray();
        if (sorted.Length < CapMinFrames) return false;
        double median = sorted[sorted.Length / 2];
        int near = sorted.Count(v => Math.Abs(v - median) <= median * CapPacingTolerance);
        return near >= sorted.Length * CapPacingShare;
    }

    /// <summary>Tolerance for the percentage thresholds (e.g. 62.4 vs 60 FPS is exactly +4 % but computes to 3.9999…).</summary>
    private const double Eps = 1e-9;

    private enum Metric { Fps, Low1, ReadyP99, Preemptions }

    // ------------------------------------------------------------------ stability objective (SMART FPS STABILIZER)
    /// <summary>A window may contain hitches (&gt; 250 ms frames) up to this share of its length; more = loading, invalid.</summary>
    public const double MaxHitchShare = 0.05;
    /// <summary>Spike rule: at least this many spikes in the baseline (fewer = too little evidence for a rate comparison).</summary>
    public const int MinBaselineSpikes = 8;
    /// <summary>Spike rule: the rate must drop by at least this much …</summary>
    public const double KeepSpikeReductionPercent = 25;
    /// <summary>… and the drop must be statistically significant (Poisson rate comparison, z ≥ this).</summary>
    public const double SpikeSignificanceZ = 2.0;
    /// <summary>Confirmed spike effect (trial vs. pooled A and A') must still reach this reduction.</summary>
    public const double ConfirmedSpikeReductionPercent = 20;
    public const double KeepJitterReductionPercent = 10;
    public const double MaxJitterRegressionPercent = 5;
    public const double MaxP99RegressionPercent = 3;
    public const double MaxJitterDriftPercent = 10;
    /// <summary>Stability changes may cost at most this much 1 % low (they must not trade smoothness for deeper dips).</summary>
    public const double MaxLowRegressionStabilityPercent = 2;
    /// <summary>Limiter: the trial must actually hold the cap (mean FPS ≤ cap × (1 + this)) – otherwise the driver did not apply it live.</summary>
    public const double LimiterHoldTolerance = 0.04;

    /// <summary>
    /// A/B/A decision. <paramref name="objective"/> = Stability tries the spike/jitter rules first and falls back to the
    /// throughput rules. <paramref name="limiterCapFps"/> marks a frame-limiter experiment: the mean FPS may drop to the cap,
    /// only the stability rules can keep it, and the cap is allowed to hold in the trial window only.
    /// </summary>
    public static (ExperimentOutcome Outcome, double DeltaPercent, string Verdict) Evaluate(
        MeasurementWindow baseline, MeasurementWindow trial, MeasurementWindow? control,
        ExperimentObjective objective, double? limiterCapFps = null)
    {
        if (baseline is null || trial is null)
            return (ExperimentOutcome.Inconclusive, 0, "Keine Messdaten.");
        bool frames = HasFrames(baseline) && HasFrames(trial) && (control is null || HasFrames(control));
        bool stability = frames && HasStability(baseline) && HasStability(trial) && (control is null || HasStability(control));
        if ((objective == ExperimentObjective.Stability || limiterCapFps is not null) && stability)
        {
            string? invalid = Invalid(baseline, true, "Basislinie") ?? Invalid(trial, true, "Testphase")
                              ?? (control is null ? null : Invalid(control, true, "Kontrollmessung"));
            if (invalid != null) return (ExperimentOutcome.Inconclusive, 0, invalid);
            var r = EvaluateStability(baseline, trial, control, limiterCapFps);
            if (r is not null) return r.Value;
        }
        if (limiterCapFps is not null)
            return (ExperimentOutcome.Inconclusive, 0, "Keine Stabilitätsdaten – der Limiter kann nur über die Frametime-Stabilität bewertet werden.");
        return Evaluate(baseline, trial, control);
    }

    private static bool HasStability(MeasurementWindow w) => w.SpikeCount.HasValue && w.JitterMs is > 0 && w.P99FrameMs is > 0;

    /// <summary>Spike rate per second (window length; the stall rule already rejected windows with large gaps).</summary>
    private static double Rate(MeasurementWindow w) => w.SpikeCount!.Value / Math.Max(1, w.Seconds);

    /// <summary>Poisson rate comparison: z of (rate a − rate b); 0 when both counts are zero.</summary>
    private static double PoissonZ(int countA, double secA, int countB, double secB)
    {
        double var = countA / (secA * secA) + countB / (secB * secB);
        if (!(var > 0)) return 0;
        return (countA / secA - countB / secB) / Math.Sqrt(var);
    }

    /// <summary>
    /// Stability rules. Stage 1 (control null): S1 spike rate −25 % and significant (z ≥ 2, ≥ 8 baseline spikes), jitter not
    /// worse than +5 %; S2 jitter −10 %, P99 not worse than +3 % and the spike rate not significantly higher. Guards: mean FPS
    /// ≥ −1 % (limiter: the cap must hold instead), 1 % low ≥ −2 %. Stage 2: A and A' must agree (spikes: |z| &lt; 2, jitter:
    /// ±10 %), the control keeps at most half the gain, the effect vs. pooled A/A' must still be clear.
    /// Returns null when no stability rule applies and the throughput rules should decide (never for the limiter).
    /// </summary>
    private static (ExperimentOutcome, double, string)? EvaluateStability(MeasurementWindow b, MeasurementWindow t,
        MeasurementWindow? c, double? cap)
    {
        bool limiter = cap is not null;
        if (!limiter && b.FrameCapped != t.FrameCapped)
            return (ExperimentOutcome.Inconclusive, 0, "FPS-Limit/VSync griff nur in einer der Messungen – Messungen nicht vergleichbar.");

        double dFps = GainPercent(b.MeanFps!.Value, t.MeanFps!.Value, true);
        double dLow = GainPercent(b.Low1Fps!.Value, t.Low1Fps!.Value, true);
        double dJit = GainPercent(b.JitterMs!.Value, t.JitterMs!.Value, false);
        double dP99 = GainPercent(b.P99FrameMs!.Value, t.P99FrameMs!.Value, false);
        int cb = b.SpikeCount!.Value, ct = t.SpikeCount!.Value;
        double rb = Rate(b), rt = Rate(t);
        double dSpk = rb > 0 ? (rb - rt) / rb * 100 : 0;
        double z = PoissonZ(cb, b.Seconds, ct, t.Seconds);

        if (limiter)
        {
            if (t.MeanFps > cap!.Value * (1 + LimiterHoldTolerance))
                return (ExperimentOutcome.Failed, 0,
                    $"Limiter wirkte nicht: {Fmt(t.MeanFps.Value)} FPS trotz Grenze {Fmt(cap.Value)} – der Treiber übernimmt die Einstellung erst nach einem Spielneustart.");
        }
        else if (dFps < -MaxRegressionPercent - Eps)
        {
            return null; // costs FPS → only the throughput rules may decide (they will reject it)
        }
        if (dLow < -(limiter ? 3 : MaxLowRegressionStabilityPercent) - Eps)
            return limiter
                ? (ExperimentOutcome.Reverted, Round(dLow), $"Limiter verschlechterte die 1 % Lows ({Signed(dLow)} %) – zurückgenommen.")
                : null;

        bool s1 = cb >= MinBaselineSpikes && dSpk >= KeepSpikeReductionPercent - Eps && z >= SpikeSignificanceZ - Eps
                  && dJit >= -MaxJitterRegressionPercent - Eps;
        bool s2 = dJit >= KeepJitterReductionPercent - Eps && dP99 >= -MaxP99RegressionPercent - Eps && z > -SpikeSignificanceZ;
        string facts = $"Ruckler {Fmt(rb * 60)} → {Fmt(rt * 60)}/min, Jitter {Signed(-dJit)} %, P99 {Signed(-dP99)} %, Ø FPS {Signed(dFps)} %, 1 % Low {Signed(dLow)} %";
        if (!s1 && !s2)
        {
            if (!limiter) return null;
            return (ExperimentOutcome.Reverted, Round(dJit),
                $"Kein messbarer Stabilitätsgewinn: {facts} (nötig: Ruckler −{Fmt(KeepSpikeReductionPercent)} % signifikant oder Jitter −{Fmt(KeepJitterReductionPercent)} %).");
        }
        bool spikesDecide = s1 && (!s2 || dSpk / KeepSpikeReductionPercent >= dJit / KeepJitterReductionPercent);
        double delta = spikesDecide ? dSpk : dJit;
        if (c is null)
            return (ExperimentOutcome.Running, Round(delta), $"Testphase stabiler: {facts} – Kontrollmessung folgt.");

        if (!limiter && c.FrameCapped != b.FrameCapped)
            return (ExperimentOutcome.Inconclusive, Round(delta), "FPS-Limit/VSync griff in der Kontrollmessung anders als in der Basislinie – Änderung verworfen.");
        double fpsDrift = Math.Abs(GainPercent(b.MeanFps.Value, c.MeanFps!.Value, true));
        if (fpsDrift > MaxBaselineDriftPercent + Eps)
            return (ExperimentOutcome.Inconclusive, Round(delta),
                $"Szene veränderte sich zwischen den Messungen ohne Änderung (Ø FPS {Signed(GainPercent(b.MeanFps.Value, c.MeanFps.Value, true))} %) – Änderung verworfen.");

        if (spikesDecide)
        {
            int cc = c.SpikeCount!.Value;
            double rc = Rate(c);
            if (Math.Abs(PoissonZ(cb, b.Seconds, cc, c.Seconds)) >= SpikeSignificanceZ)
                return (ExperimentOutcome.Inconclusive, Round(delta),
                    $"Ruckler ohne Änderung schwankten zu stark ({Fmt(rb * 60)} → {Fmt(rc * 60)}/min) – Ergebnis nicht belastbar, Änderung verworfen.");
            if (rb - rc > ControlFallbackFraction * (rb - rt))
                return (ExperimentOutcome.Inconclusive, Round(delta),
                    $"Ohne Änderung blieben die Ruckler fast so selten wie mit ({Fmt(rc * 60)}/min) – wahrscheinlich Szenenwechsel, Änderung verworfen.");
            double pooled = (cb + cc) / (b.Seconds + c.Seconds);
            double effect = pooled > 0 ? (pooled - rt) / pooled * 100 : 0;
            if (effect < ConfirmedSpikeReductionPercent - Eps)
                return (ExperimentOutcome.Inconclusive, Round(effect),
                    $"Effekt auf die Ruckler ({Signed(-effect)} %) nach der Kontrollmessung zu klein – Änderung verworfen.");
            return (ExperimentOutcome.Kept, Round(effect),
                $"Bestätigt (A/B/A): Ruckler {Signed(-effect)} % ggü. den Messungen ohne Änderung ({Fmt(pooled * 60)} → {Fmt(rt * 60)}/min) – Änderung bleibt aktiv.");
        }
        else
        {
            double jb = b.JitterMs.Value, jt = t.JitterMs.Value, jc = c.JitterMs!.Value;
            double drift = Math.Abs(GainPercent(jb, jc, false));
            if (drift > MaxJitterDriftPercent + Eps)
                return (ExperimentOutcome.Inconclusive, Round(delta),
                    $"Jitter ohne Änderung schwankte um {Signed(-GainPercent(jb, jc, false))} % (erlaubt ±{Fmt(MaxJitterDriftPercent)} %) – Änderung verworfen.");
            if (jb - jc > ControlFallbackFraction * (jb - jt))
                return (ExperimentOutcome.Inconclusive, Round(delta),
                    "Ohne Änderung blieb der Jitter fast so niedrig wie mit – wahrscheinlich Szenenwechsel, Änderung verworfen.");
            double effect = GainPercent((jb + jc) / 2, jt, false);
            if (effect < EffectToDriftRatio * drift - Eps || effect < KeepJitterReductionPercent / 2 - Eps)
                return (ExperimentOutcome.Inconclusive, Round(effect),
                    $"Effekt auf den Jitter ({Signed(-effect)} %) nicht deutlich größer als die Schwankung ohne Änderung (±{drift.ToString("0.0", De)} %) – Änderung verworfen.");
            return (ExperimentOutcome.Kept, Round(effect),
                $"Bestätigt (A/B/A): Frametime-Jitter {Signed(-effect)} % ggü. den Messungen ohne Änderung – Änderung bleibt aktiv.");
        }
    }

    public static (ExperimentOutcome Outcome, double DeltaPercent, string Verdict) Evaluate(
        MeasurementWindow baseline, MeasurementWindow trial, MeasurementWindow? control = null)
    {
        if (baseline is null || trial is null)
            return (ExperimentOutcome.Inconclusive, 0, "Keine Messdaten.");

        bool frameMode = HasFrames(baseline) && HasFrames(trial) && (control is null || HasFrames(control));
        bool schedMode = !frameMode && HasScheduler(baseline) && HasScheduler(trial) && (control is null || HasScheduler(control));
        if (!frameMode && !schedMode)
            return (ExperimentOutcome.Inconclusive, 0, "Keine vergleichbaren Messdaten (weder Frames noch Scheduler-Daten).");

        string? invalid = Invalid(baseline, frameMode, "Basislinie") ?? Invalid(trial, frameMode, "Testphase");
        if (invalid != null) return (ExperimentOutcome.Inconclusive, 0, invalid);

        // ---------------- stage 1: trial vs baseline
        Metric deciding;
        double delta;
        if (frameMode)
        {
            // FPS limit / VSync: a limit that holds in only one of the windows (scene got lighter/heavier, menu opened)
            // makes the windows incomparable; one that holds in both leaves only the 1 % low as a meaningful metric.
            if (baseline.FrameCapped != trial.FrameCapped)
                return (ExperimentOutcome.Inconclusive, 0,
                    "FPS-Limit/VSync griff nur in einer der Messungen – Messungen nicht vergleichbar.");
            bool capped = baseline.FrameCapped && trial.FrameCapped;

            double dFps = GainPercent(baseline.MeanFps!.Value, trial.MeanFps!.Value, higherIsBetter: true);
            double dLow = GainPercent(baseline.Low1Fps!.Value, trial.Low1Fps!.Value, higherIsBetter: true);
            bool rule1 = !capped && dFps >= KeepFpsGainPercent - Eps && dLow >= -MaxRegressionPercent - Eps;
            bool rule2 = dLow >= KeepLowGainPercent - Eps && dFps >= -MaxRegressionPercent - Eps;
            if (!rule1 && !rule2)
            {
                return (ExperimentOutcome.Reverted, Round(dFps), capped
                    ? $"Kein messbarer Vorteil bei aktivem FPS-Limit: 1 % Low {Signed(dLow)} % (nötig: ≥ +{Fmt(KeepLowGainPercent)} %; " +
                      "Ø FPS zählt nicht, solange das Limit greift)."
                    : $"Kein messbarer Vorteil: Ø FPS {Signed(dFps)} %, 1 % Low {Signed(dLow)} % " +
                      $"(nötig: Ø FPS ≥ +{Fmt(KeepFpsGainPercent)} % oder 1 % Low ≥ +{Fmt(KeepLowGainPercent)} %).");
            }
            // Both rules hold → the relatively stronger effect decides (and is checked in the control window).
            if (rule1 && (!rule2 || dFps / KeepFpsGainPercent >= dLow / KeepLowGainPercent)) { deciding = Metric.Fps; delta = dFps; }
            else { deciding = Metric.Low1; delta = dLow; }

            if (control is null)
                return (ExperimentOutcome.Running, Round(delta),
                    $"Testphase besser: Ø FPS {Signed(dFps)} %, 1 % Low {Signed(dLow)} % – Kontrollmessung folgt.");
        }
        else
        {
            double dP99 = GainPercent(baseline.ReadyLatencyP99Us!.Value, trial.ReadyLatencyP99Us!.Value, higherIsBetter: false);
            double dPre = GainPercent(baseline.PreemptionsPerSec!.Value, trial.PreemptionsPerSec!.Value, higherIsBetter: false);
            bool rule1 = dP99 >= KeepSchedulerGainPercent - Eps && dPre >= -MaxSchedulerRegressionPercent - Eps;
            bool rule2 = dPre >= KeepSchedulerGainPercent - Eps && dP99 >= -MaxSchedulerRegressionPercent - Eps;
            if (!rule1 && !rule2)
            {
                return (ExperimentOutcome.Reverted, Round(dP99),
                    $"Kein messbarer Vorteil (ohne Frame-Daten): Ready-Latenz p99 {Signed(-dP99)} %, " +
                    $"Verdrängungen {Signed(-dPre)} % (nötig: −{Fmt(KeepSchedulerGainPercent)} %).");
            }
            if (rule1 && (!rule2 || dP99 >= dPre)) { deciding = Metric.ReadyP99; delta = dP99; }
            else { deciding = Metric.Preemptions; delta = dPre; }

            if (control is null)
                return (ExperimentOutcome.Running, Round(delta),
                    $"Testphase besser: Ready-Latenz p99 {Signed(-dP99)} %, Verdrängungen {Signed(-dPre)} % – Kontrollmessung folgt.");
        }

        // ---------------- stage 2: control (change reverted) must fall back towards the baseline
        string? invalidControl = Invalid(control, frameMode, "Kontrollmessung");
        if (invalidControl != null) return (ExperimentOutcome.Inconclusive, Round(delta), invalidControl);

        if (frameMode && control!.FrameCapped != baseline.FrameCapped)
            return (ExperimentOutcome.Inconclusive, Round(delta),
                "FPS-Limit/VSync griff in der Kontrollmessung anders als in der Basislinie – Ergebnis nicht bestätigbar, Änderung verworfen.");

        double b = Value(baseline, deciding), t = Value(trial, deciding), c = Value(control!, deciding);
        bool higherBetter = deciding is Metric.Fps or Metric.Low1;
        double trialGain = higherBetter ? t - b : b - t;      // > 0 (stage 1 passed)
        double controlGain = higherBetter ? c - b : b - c;
        string name = MetricName(deciding);

        // Both windows without the change (A and A') must describe the same scene. If they drift apart (map change, loading,
        // other players, menu), the trial difference may be the scene, not the change.
        double drift = Math.Abs(GainPercent(b, c, higherBetter));
        double fpsDrift = frameMode ? Math.Abs(GainPercent(baseline.MeanFps!.Value, control!.MeanFps!.Value, true)) : 0;
        double maxDrift = frameMode ? MaxBaselineDriftPercent : MaxSchedulerDriftPercent;
        if (drift > maxDrift + Eps || fpsDrift > maxDrift + Eps)
        {
            return (ExperimentOutcome.Inconclusive, Round(delta),
                $"Szene veränderte sich zwischen den Messungen ohne Änderung ({name} {Signed(GainPercent(b, c, higherBetter))} %" +
                (frameMode ? $", Ø FPS {Signed(GainPercent(baseline.MeanFps!.Value, control!.MeanFps!.Value, true))} %" : "") +
                $"; erlaubt ±{Fmt(maxDrift)} %) – Ergebnis nicht belastbar, Änderung verworfen.");
        }

        if (controlGain > ControlFallbackFraction * trialGain)
        {
            return (ExperimentOutcome.Inconclusive, Round(delta),
                $"Ohne Änderung blieb {name} fast so gut wie mit ({Signed(GainPercent(b, c, higherBetter))} % ggü. Basislinie) – " +
                "Verbesserung wahrscheinlich Zufall/Szenenwechsel, Änderung verworfen.");
        }

        // A/B/A effect estimate: trial vs. the mean of the two windows without the change (cancels linear drift).
        double reference = (b + c) / 2;
        double effect = GainPercent(reference, t, higherBetter);
        // The confirmed effect must clearly exceed the scene noise seen between A and A'.
        if (effect < EffectToDriftRatio * drift - Eps)
        {
            return (ExperimentOutcome.Inconclusive, Round(effect),
                $"Effekt ({Signed(effect)} %) nicht deutlich größer als die Schwankung ohne Änderung (±{drift.ToString("0.0", De)} %) – Änderung verworfen.");
        }
        return (ExperimentOutcome.Kept, Round(effect),
            $"Bestätigt (A/B/A): {name} {Signed(effect)} % ggü. den Messungen ohne Änderung – Änderung bleibt aktiv.");
    }

    /// <summary>Validity check of a single window (null = valid). Exposed for the engine's pre-checks and for tests.</summary>
    public static string? Validate(MeasurementWindow window)
    {
        if (window is null) return "Keine Messdaten.";
        if (HasFrames(window)) return Invalid(window, frameMode: true, "Messung");
        if (HasScheduler(window)) return Invalid(window, frameMode: false, "Messung");
        return "Messung: keine Frame- oder Scheduler-Daten.";
    }

    private static bool HasFrames(MeasurementWindow w) => w.MeanFps.HasValue && w.Low1Fps.HasValue;

    private static bool HasScheduler(MeasurementWindow w) =>
        w.ReadyLatencyP99Us is > 0 && w.PreemptionsPerSec.HasValue && double.IsFinite(w.PreemptionsPerSec.Value);

    private static string? Invalid(MeasurementWindow w, bool frameMode, string label)
    {
        if (!w.GameInForeground) return $"{label} ungültig: nanos world war nicht durchgehend im Vordergrund.";
        if (!frameMode)
            return HasScheduler(w) ? null : $"{label} ungültig: keine Scheduler-Daten.";

        if (w.FrameCount < MinFrames) return $"{label} ungültig: zu wenige Frames ({w.FrameCount} < {MinFrames}).";
        if (!(w.MeanFps > 0) || !(w.Low1Fps > 0)) return $"{label} ungültig: keine gültigen FPS-Werte.";
        if (w.HitchTimeMs is { } hitch)
        {
            // Real stutter is part of what is measured; only a window dominated by hitches (loading, streaming stall) is invalid.
            if (hitch > MaxHitchShare * w.Seconds * 1000)
                return $"{label} ungültig: Hänger über 250 ms machten {(hitch / (w.Seconds * 10)).ToString("0", De)} % der Messung aus (Ladevorgang).";
        }
        else if (w.MaxFrameTimeMs is > StallFrameTimeMs)
            return $"{label} ungültig: Ruckler von {w.MaxFrameTimeMs.Value.ToString("0", CultureInfo.GetCultureInfo("de-DE"))} ms (> {StallFrameTimeMs:0} ms).";
        if (w.CoveredFraction is { } cov && cov < MinCoveredFraction)
            return $"{label} ungültig: Bildausgabe pausierte (Ladebildschirm/Hänger).";
        if (w.FirstHalfFps is > 0 && w.SecondHalfFps is > 0)
        {
            double h1 = w.FirstHalfFps.Value, h2 = w.SecondHalfFps.Value;
            double diff = Math.Abs(h2 - h1) / ((h1 + h2) / 2) * 100;
            if (diff > MaxIntraWindowDriftPercent + Eps)
                return $"{label} ungültig: Szene wechselte während der Messung (Ø FPS {h1.ToString("0", De)} → {h2.ToString("0", De)}).";
        }
        return null;
    }

    private static double Value(MeasurementWindow w, Metric m) => m switch
    {
        Metric.Fps => w.MeanFps!.Value,
        Metric.Low1 => w.Low1Fps!.Value,
        Metric.ReadyP99 => w.ReadyLatencyP99Us!.Value,
        _ => w.PreemptionsPerSec!.Value
    };

    private static string MetricName(Metric m) => m switch
    {
        Metric.Fps => "Ø FPS",
        Metric.Low1 => "1 % Low",
        Metric.ReadyP99 => "Ready-Latenz p99 (Verbesserung)",
        _ => "Verdrängungen (Verbesserung)"
    };

    /// <summary>Relative improvement in percent (positive = better). 0 when the reference is not positive.</summary>
    private static double GainPercent(double reference, double value, bool higherIsBetter)
    {
        if (!(reference > 0) || !double.IsFinite(value)) return 0;
        double d = (value - reference) / reference * 100.0;
        return higherIsBetter ? d : -d;
    }

    private static double Round(double v) => Math.Round(v, 2);

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private static string Signed(double v) => (v >= 0 ? "+" : "−") + Math.Abs(v).ToString("0.0", De);
    private static string Fmt(double v) => v.ToString("0.#", De);
}
