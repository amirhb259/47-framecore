// =====================================================================================
//  Bottleneck model v3 – shared records for the evidence-based limit classification
//  (BottleneckClassifier), the system pressure sampler and the dashboard.
//  Namespace Core so the dashboard / MetricsSnapshot can use them like the other contracts.
//  All texts German. Values a sensor cannot deliver stay null – never guessed.
// =====================================================================================
namespace ZenkaiBooster.Core;

/// <summary>What currently limits the game (one primary, any number of secondary limits).</summary>
public enum LimitKind
{
    /// <summary>No frame data yet / classifier warming up.</summary>
    Unknown,
    /// <summary>Nothing stands out.</summary>
    Balanced,
    /// <summary>Game renders on the iGPU although a dedicated GPU exists.</summary>
    WrongGpu,
    /// <summary>Driver frame limiter (FRTC) or a stable frame cap (V-Sync / in-game limit).</summary>
    FrameCap,
    /// <summary>GPU fully utilized.</summary>
    Gpu,
    /// <summary>One game thread saturated while the GPU waits.</summary>
    CpuGameThread,
    /// <summary>Whole CPU saturated.</summary>
    Cpu,
    /// <summary>Other processes take CPU time from the game.</summary>
    BackgroundContention,
    /// <summary>Little free RAM / commit near the limit, with hard faults.</summary>
    RamPressure,
    /// <summary>Dedicated VRAM almost full.</summary>
    VramPressure,
    /// <summary>Disk saturated / slow while frame-time spikes occur.</summary>
    Storage,
    /// <summary>GPU reports thermal clock reduction (NVML).</summary>
    ThermalThrottling,
    /// <summary>GPU reports power-limit clock reduction (NVML).</summary>
    PowerLimit,
    /// <summary>
    /// CPU clock limited by firmware (\Processor Information\% Performance Limit). Windows does not say whether heat or a
    /// power limit is the cause, so this is a kind of its own.
    /// </summary>
    CpuClockLimit
}

/// <summary>
/// GPU clock reduction reasons: reported directly by the driver (NVML, Intel IGCL) or derived from sensor values (AMD ADLX
/// has no throttle-reason API – see <see cref="Derived"/>).
/// </summary>
/// <param name="Source">"NVML", "IGCL" or "ADLX".</param>
/// <param name="Thermal">SW/HW thermal slowdown.</param>
/// <param name="PowerCap">SW power cap or HW power-brake slowdown.</param>
/// <param name="HardwareSlowdown">HW slowdown (thermal or power brake – NVML does not distinguish this bit).</param>
/// <param name="Idle">GPU idle (clocks reduced because there is nothing to do).</param>
/// <param name="RawMask">nvmlClocksEventReasons bit mask.</param>
public sealed record GpuThrottleInfo(string Source, bool Thermal, bool PowerCap, bool HardwareSlowdown, bool Idle, ulong RawMask)
{
    /// <summary>
    /// True when the flags are inferred from sensor values (temperature / board power at the reported maximum), not
    /// reported by the driver as a throttle reason. Always true for ADLX.
    /// </summary>
    public bool Derived { get; init; }

    /// <summary>Current (power-delivery) limit reported by the driver (Intel IGCL).</summary>
    public bool CurrentLimit { get; init; }

    /// <summary>Voltage limit reached, reported by the driver (Intel IGCL).</summary>
    public bool VoltageLimit { get; init; }

    /// <summary>German explanation of how derived flags were obtained (null for driver-reported reasons).</summary>
    public string? Detail { get; init; }
}

/// <summary>
/// One sample of the cheap system pressure counters (<see cref="ZenkaiBooster.Monitoring.SystemPressureSampler"/>).
/// Null = not available on this system / not yet primed (rate counters need two samples).
/// </summary>
public sealed record SystemPressure(
    double? TotalRamMb,
    double? AvailableRamMb,
    double? CommitMb,
    double? CommitLimitMb,
    double? HardFaultPagesPerSec,          // \Memory\Pages Input/sec
    double? DiskBusyPercent,               // worst physical disk, 100 − % Idle Time
    double? DiskSecPerTransferMs,          // worst physical disk, Avg. Disk sec/Transfer in ms
    string? BusiestDisk,                   // PDH instance name of the worst disk, e.g. "0 C:"
    double? GameReadMbPerSec,
    double? GameWriteMbPerSec,
    double? GamePageFaultsPerSec,          // soft + hard faults of the game process
    double? CpuGuaranteedPerformancePercent, // \Processor Information(_Total)\% Performance Limit: performance the CPU
                                             // guarantees, % of nominal – 100 = unrestricted, lower = limited by power
                                             // policy, power budget or heat (Microsoft counter description)
    double? CpuPercentOfMaxFrequency,      // \Processor Information(_Total)\% of Maximum Frequency
    bool? OnBattery)
{
    public static SystemPressure Empty { get; } = new(null, null, null, null, null, null, null, null, null, null, null, null, null, null);

    /// <summary>DPC + ISR time of the busiest logical processor in % (PDH \Processor Information(*)), null when unavailable.</summary>
    public double? DpcIsrPercentMaxCpu { get; init; }

    /// <summary>How much of the nominal CPU performance is currently withheld (100 − guaranteed), null when unknown.</summary>
    public double? CpuClockLimitPercent => CpuGuaranteedPerformancePercent is { } g ? Math.Max(0, 100 - g) : null;

    public double? AvailableRamPercent => TotalRamMb is > 0 && AvailableRamMb is { } a ? a / TotalRamMb.Value * 100 : null;
    public double? CommitPercent => CommitLimitMb is > 0 && CommitMb is { } c ? c / CommitLimitMb.Value * 100 : null;
}

/// <summary>Availability of one input signal of the classification (for the dashboard).</summary>
/// <param name="Name">German, e.g. "VRAM".</param>
/// <param name="Available">False = sensor/counter missing on this system → shown as „nicht verfügbar“.</param>
/// <param name="Value">German formatted current value, null when unavailable.</param>
/// <param name="Note">Why unavailable or where the value comes from (German), may be null.</param>
public sealed record SignalStatus(string Name, bool Available, string? Value, string? Note);

/// <summary>One active limit with its German evidence.</summary>
/// <param name="Kind">The limit.</param>
/// <param name="Title">German short title, e.g. "RAM-Druck".</param>
/// <param name="Evidence">German explanation with the measured values that triggered the verdict.</param>
/// <param name="ActiveSeconds">How long the limit has been active (after the enter dwell time).</param>
public sealed record LimitFinding(LimitKind Kind, string Title, string Evidence, double ActiveSeconds);

/// <summary>
/// Evidence-based bottleneck report (classifier with thresholds + hysteresis). <see cref="Findings"/> holds every active
/// limit, the primary one first.
/// </summary>
/// <param name="Time">Sample time.</param>
/// <param name="Primary">The limit that decides the FPS (or Balanced / Unknown).</param>
/// <param name="Title">German short title of the primary limit.</param>
/// <param name="Summary">German one-line explanation incl. evidence of the primary limit.</param>
/// <param name="Advice">German: what helps (or that nothing on the CPU side helps), may be empty.</param>
/// <param name="Findings">Every active limit, primary first.</param>
/// <param name="Signals">Per-signal availability and current value.</param>
/// <param name="StutterPerMinute">Frame-time spikes (&gt; 2× rolling median) per minute, null without frame data.</param>
public sealed record BottleneckReport(
    DateTime Time,
    LimitKind Primary,
    string Title,
    string Summary,
    string Advice,
    IReadOnlyList<LimitFinding> Findings,
    IReadOnlyList<SignalStatus> Signals,
    double? StutterPerMinute)
{
    /// <summary>Active limits besides the primary one.</summary>
    public IReadOnlyList<LimitKind> Secondary => Findings.Where(f => f.Kind != Primary).Select(f => f.Kind).ToArray();

    /// <summary>True when <paramref name="kind"/> is the primary or a secondary limit.</summary>
    public bool Has(LimitKind kind) => Primary == kind || Findings.Any(f => f.Kind == kind);
}
