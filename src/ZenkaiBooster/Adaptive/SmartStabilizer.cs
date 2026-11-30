using System.Globalization;
using ZenkaiBooster.Core;
using ZenkaiBooster.Monitoring;

namespace ZenkaiBooster.Adaptive;

/// <summary>
/// Driver frame-rate limiter as seen by the Adaptive Core Engine (adapter over the vendor backends in
/// <c>ZenkaiBooster.Gpu.FrameLimiter</c>). Implementations never throw; every change is journaled write-ahead.
/// </summary>
public interface ILimiterControl
{
    /// <summary>German vendor/interface name, e.g. "AMD FRTC (ADLX)".</summary>
    string Name { get; }
    bool Supported { get; }
    /// <summary>German reason when not supported.</summary>
    string? UnsupportedReason { get; }
    int MinFps { get; }
    int MaxFps { get; }
    /// <summary>A cap the user configured in the driver already (then the SMART limiter stays off), null = none.</summary>
    int? ExistingCapFps { get; }
    /// <summary>Variable refresh rate as reported by the vendor API; null = unknown (never guessed).</summary>
    bool? VrrEnabled { get; }
    bool Apply(int fps, IChangeJournal journal, out IReadOnlyList<string> entryIds);
}

/// <summary>What the SMART FPS STABILIZER reads from the boost session's monitoring loop (thread-safe snapshots).</summary>
public interface IStabilizerContext
{
    StutterReport? Stutter { get; }
    /// <summary>Frame statistics over <see cref="SmartStabilizer.LongWindow"/> (enough frames for P99.9 / 0.1 % low).</summary>
    FrameStats? LongStats { get; }
    LatencyReport? Latency { get; }
    int? RefreshHz { get; }
    double? GpuUtilization { get; }
    /// <summary>Forwards a kernel window to the stutter correlation.</summary>
    void OnKernelWindow(SchedulerStats stats, bool spikeTriggered);
    /// <summary>Background processes with measured GPU load, strongest first (enables per-process GPU sampling on first use).</summary>
    IReadOnlyList<ContenderInfo> GpuContenders(int max);
    /// <summary>Limiter of the GPU that renders the game; null while the adapter is unknown.</summary>
    ILimiterControl? Limiter { get; }
}

/// <summary>Live state of the SMART FPS STABILIZER for the dashboard.</summary>
public sealed record StabilizerStatus(
    bool Enabled,
    bool LimiterEnabled,
    string State,
    StutterReport? Stutter,
    FrameStats? Long,
    LatencyReport? Latency,
    IReadOnlyList<string> Improvements,
    string LimiterText,
    int KernelCapturesRecent);

/// <summary>Pure helpers of the SMART FPS STABILIZER (unit-tested).</summary>
public static class SmartStabilizer
{
    public static readonly TimeSpan LongWindow = TimeSpan.FromSeconds(60);

    // A/B/A window lengths for the stability objective: spike counts need longer windows than mean FPS.
    public const int StabilityBaselineSeconds = 30;
    public const int StabilityTrialSeconds = 30;
    public const int StabilityControlSeconds = 20;

    // spike-triggered kernel captures (measurement budget)
    public static readonly TimeSpan SpikeCaptureMinSpacing = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan SpikeCaptureBudgetWindow = TimeSpan.FromMinutes(5);
    public const int SpikeCaptureBudget = 6;

    // guard (sentinel) for kept changes
    public static readonly TimeSpan GuardGrace = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan GuardSustain = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan GuardSevereSustain = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan GuardCooldown = TimeSpan.FromMinutes(5);

    // limiter target
    public const double GpuBoundUtilization = 94;
    public const double GpuBoundHeadroom = 0.95;
    public const double MaxLimiterFpsCost = 0.20;
    public const int MinLimiterFps = 30;
    public const int MinFramesForTarget = 1000;

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>Reference values of a kept change (its trial window) for the guard.</summary>
    public sealed record GuardReference(double Low1Fps, double SpikesPerMin, double JitterMs);

    public enum GuardVerdict { Ok, Degraded, Severe }

    /// <summary>
    /// Compares the current long-window statistics with the reference of a kept change. Degraded: 1 % low ≥ 10 % lower AND
    /// (spike rate ≥ 2× and ≥ +4/min, or jitter ≥ +30 %). Severe: 1 % low ≥ 25 % lower AND spike rate ≥ 3× (and ≥ +6/min).
    /// Too few frames → Ok (no decision without data).
    /// </summary>
    public static GuardVerdict Guard(GuardReference r, FrameStats? now)
    {
        if (now is not { SampleCount: >= MinFramesForTarget, OnePercentLowFps: > 0 } || !(r.Low1Fps > 0)) return GuardVerdict.Ok;
        double low = now.OnePercentLowFps / r.Low1Fps;
        double spikes = now.SpikesPerMinute;
        bool spikesUp = spikes >= Math.Max(2 * r.SpikesPerMin, r.SpikesPerMin + 4);
        bool jitterUp = r.JitterMs > 0 && now.JitterMs >= r.JitterMs * 1.3;
        if (low <= 0.75 && spikes >= Math.Max(3 * r.SpikesPerMin, r.SpikesPerMin + 6)) return GuardVerdict.Severe;
        if (low <= 0.90 && (spikesUp || jitterUp)) return GuardVerdict.Degraded;
        return GuardVerdict.Ok;
    }

    /// <summary>
    /// Limiter target for even pacing, or null with a German reason. GPU-bound (≥ 94 %): 5 % below the mean frame rate so the
    /// render queue drains (lower latency). Otherwise the rate held 95 % of the time (1000 / P95). With VRR (or unknown) the
    /// cap stays a few FPS below the refresh rate (inside the VRR range, VSync never engages); without VRR it never exceeds
    /// the refresh rate. A cap that would cost more than 20 % FPS or would not engage is rejected.
    /// </summary>
    public static (int? Fps, string Why) LimiterTarget(FrameStats? s, double? gpuUtil, int? refreshHz, bool? vrr, int minFps, int maxFps)
    {
        if (s is not { SampleCount: >= MinFramesForTarget, Fps: > 0, P95FrameTimeMs: > 0 })
            return (null, "Zu wenige Frames für ein sicheres Limit.");
        double mean = s.Fps;
        double target = gpuUtil >= GpuBoundUtilization ? mean * GpuBoundHeadroom : Math.Min(1000.0 / s.P95FrameTimeMs, mean * 0.97);
        string basis = gpuUtil >= GpuBoundUtilization
            ? $"GPU ausgelastet – 5 % unter Ø {mean.ToString("0", De)} FPS"
            : $"stabil erreichbare Bildrate (95 % der Frames) {(1000.0 / s.P95FrameTimeMs).ToString("0", De)} FPS";
        if (refreshHz is int hz && hz > 1)
        {
            if (vrr != false)
            {
                int ceiling = hz - Math.Max(3, (int)Math.Ceiling(hz * 0.03));
                if (target > ceiling) { target = ceiling; basis += $", unter {hz} Hz (VRR-Bereich)"; }
            }
            else if (target > hz) { target = hz; basis += $", höchstens {hz} Hz"; }
        }
        int fps = (int)Math.Floor(target);
        fps = Math.Clamp(fps, Math.Max(MinLimiterFps, minFps), Math.Max(Math.Max(MinLimiterFps, minFps), maxFps));
        // Frames above the refresh rate are never shown – the cost is measured against what the display can show.
        double shown = refreshHz is int r && r > 1 ? Math.Min(mean, r) : mean;
        if (fps < shown * (1 - MaxLimiterFpsCost))
            return (null, $"Frametimes schwanken zu stark – ein Limit von {fps} FPS kostete mehr als {MaxLimiterFpsCost * 100:0} % Bildrate.");
        if (fps >= mean * 0.995)
            return (null, "Die Bildrate liegt bereits unter dem sinnvollen Limit – ein Limit würde nicht greifen.");
        return (fps, basis);
    }

    /// <summary>German one-liner of the measured effect of a kept change (baseline vs. trial window).</summary>
    public static string EffectText(MeasurementWindow b, MeasurementWindow t)
    {
        var parts = new List<string>(4);
        if (b.SpikeCount is { } sb && t.SpikeCount is { } st)
            parts.Add($"Ruckler {(sb * 60 / Math.Max(1, b.Seconds)).ToString("0.#", De)} → {(st * 60 / Math.Max(1, t.Seconds)).ToString("0.#", De)}/min");
        if (b.JitterMs is > 0 && t.JitterMs is > 0)
            parts.Add("Jitter " + Signed((t.JitterMs.Value - b.JitterMs.Value) / b.JitterMs.Value * 100) + " %");
        if (b.Low1Fps is > 0 && t.Low1Fps is > 0)
            parts.Add("1 % Low " + Signed((t.Low1Fps.Value - b.Low1Fps.Value) / b.Low1Fps.Value * 100) + " %");
        if (b.MeanFps is > 0 && t.MeanFps is > 0)
            parts.Add("Ø FPS " + Signed((t.MeanFps.Value - b.MeanFps.Value) / b.MeanFps.Value * 100) + " %");
        return string.Join(", ", parts);
    }

    private static string Signed(double v) => (v >= 0 ? "+" : "−") + Math.Abs(v).ToString("0.0", De);
}
