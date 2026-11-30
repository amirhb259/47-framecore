using ZenkaiBooster.Core;

namespace ZenkaiBooster.Adaptive;

/// <summary>The changes the Adaptive Core Engine can test (each one through an A/B/A experiment).</summary>
public enum AdaptiveAction
{
    /// <summary>High-performance plan / 100 % processor state (AC only).</summary>
    PowerPlan,
    /// <summary>Game process priority.</summary>
    GamePriority,
    /// <summary>High QoS (EcoQoS off) for the game process and its threads.</summary>
    GameQos,
    /// <summary>EcoQoS + lower priority for CPU contenders measured by the kernel scheduler / CPU sampling.</summary>
    ContenderEcoQos,
    /// <summary>CPU-set confinement for CPU contenders.</summary>
    ContenderCpuSets,
    /// <summary>Lower memory priority (MEMORY_PRIORITY_LOW) for memory-heavy background processes (RAM pressure).</summary>
    ContenderMemoryPriority,
    /// <summary>EcoQoS + lower priority (and memory priority when available) for the processes with the most disk I/O.</summary>
    DiskContenderThrottle,
    /// <summary>ELITE: GPU scheduling priority class "High" for the game (D3DKMT).</summary>
    EliteGpuPriority,
    /// <summary>ELITE: topology- and DPC-aware CPU partition between the game and active background processes.</summary>
    EliteCorePartition,
    /// <summary>ELITE: EPP 0, aggressive boost, no core parking in the active power scheme (AC only).</summary>
    EliteCpuPower,
    /// <summary>SMART FPS STABILIZER: EcoQoS + lower priority for the processes with measured GPU load.</summary>
    GpuContenderThrottle,
    /// <summary>SMART FPS STABILIZER (opt-in): driver frame-rate limiter just below the sustainable frame rate.</summary>
    SmartLimiter
}

/// <summary>Which actions the current bottleneck allows, plus German notes for the status/log.</summary>
/// <param name="Allowed">Actions worth testing now.</param>
/// <param name="Notes">German explanations (why something is skipped / what decides instead).</param>
/// <param name="Focus">The limit the plan is built for (the primary one, Unknown without a report).</param>
/// <param name="FromReport">False = no bottleneck report yet → the legacy candidate set (A/B/A decides alone).</param>
public sealed record ActionPlan(IReadOnlySet<AdaptiveAction> Allowed, IReadOnlyList<string> Notes, LimitKind Focus, bool FromReport)
{
    public bool AnyAllowed => Allowed.Count > 0;

    /// <summary>Stutter cause the plan was extended for (SMART FPS STABILIZER), None otherwise.</summary>
    public ZenkaiBooster.Monitoring.StutterCause StutterFocus { get; init; } = ZenkaiBooster.Monitoring.StutterCause.None;
}

/// <summary>
/// Pure mapping bottleneck → actions (no I/O, deterministic – unit-testable).
/// <list type="bullet">
/// <item>CPU / game thread / background contention → contender EcoQoS / CPU sets, game QoS / priority, power plan (AC).</item>
/// <item>GPU, frame cap, VRAM pressure → nothing CPU-side (settings / limit / upscaling decide).</item>
/// <item>RAM pressure → lower memory priority of memory-heavy background processes (RAM is never "cleaned").</item>
/// <item>Storage → throttle the processes with the most disk I/O.</item>
/// <item>Thermal / power / CPU clock limit → never the power plan (more heat, counterproductive); reported.</item>
/// <item>Wrong GPU → nothing at all until the GPU preference is fixed.</item>
/// <item>Balanced / Unknown / no report → the vendor-neutral CPU-side set; the A/B/A measurement decides.</item>
/// </list>
/// Secondary limits add their actions (e.g. GPU-bound with RAM pressure still gets the memory-priority experiment).
/// </summary>
public static class BottleneckActionPolicy
{
    private static readonly AdaptiveAction[] CpuSide =
    {
        AdaptiveAction.PowerPlan, AdaptiveAction.GamePriority, AdaptiveAction.GameQos,
        AdaptiveAction.ContenderEcoQos, AdaptiveAction.ContenderCpuSets
    };

    /// <summary>
    /// The plan while the ELITE SYSTEM MODE is active: the regular plan plus the Elite actions that deepen an allowed regular
    /// action – power plan → processor power tuning (same thermal/power vetoes); CPU-side contention/QoS actions → core
    /// partition; GPU-bound or unknown/balanced/CPU-side → GPU scheduling priority (it only matters when other processes use
    /// the GPU too; never under an FPS limit, VRAM pressure or the wrong GPU – the A/B/A measurement decides the rest).
    /// </summary>
    public static ActionPlan PlanElite(BottleneckReport? report, bool ownCapActive = false)
    {
        var plan = Plan(report, ownCapActive);
        var allowed = new HashSet<AdaptiveAction>(plan.Allowed);
        if (allowed.Contains(AdaptiveAction.PowerPlan)) allowed.Add(AdaptiveAction.EliteCpuPower);
        if (allowed.Contains(AdaptiveAction.ContenderCpuSets) || allowed.Contains(AdaptiveAction.GameQos)) allowed.Add(AdaptiveAction.EliteCorePartition);
        if (plan.Focus is not (LimitKind.WrongGpu or LimitKind.FrameCap or LimitKind.VramPressure)) allowed.Add(AdaptiveAction.EliteGpuPriority);
        return plan with { Allowed = allowed };
    }

    /// <summary>
    /// The regular plan, built as if the own SMART limiter's frame cap did not exist (<paramref name="ownCapActive"/>): the
    /// classifier sees the cap as "FrameCap", which would otherwise block every other experiment.
    /// </summary>
    public static ActionPlan Plan(BottleneckReport? report, bool ownCapActive)
    {
        if (!ownCapActive || report is not { Primary: LimitKind.FrameCap }) return Plan(report);
        var next = report.Findings.FirstOrDefault(f => f.Kind != LimitKind.FrameCap)?.Kind ?? LimitKind.Balanced;
        return Plan(report with { Primary = next, Findings = report.Findings.Where(f => f.Kind != LimitKind.FrameCap).ToArray() });
    }

    /// <summary>
    /// SMART FPS STABILIZER: adds the actions that address the measured stutter cause (pure mapping, unit-tested). Causes inside
    /// the game (shader compilation/streaming) or the full VRAM get a note instead of an action – nothing that cannot help is
    /// tried. Vetoes of the regular plan stay (e.g. no power plan under a thermal limit). <paramref name="limiterAllowed"/>
    /// adds the opt-in frame limiter when stutter or a saturated GPU make even pacing worth testing.
    /// </summary>
    public static ActionPlan WithStutter(ActionPlan plan, ZenkaiBooster.Monitoring.StutterReport? stutter, bool elite,
        bool limiterAllowed, BottleneckReport? report)
    {
        var allowed = new HashSet<AdaptiveAction>(plan.Allowed);
        var notes = new List<string>(plan.Notes);
        var cause = ZenkaiBooster.Monitoring.StutterCause.None;
        if (plan.Focus != LimitKind.WrongGpu && stutter is { Active: true })
        {
            cause = stutter.Cause;
            switch (stutter.Cause)
            {
                case ZenkaiBooster.Monitoring.StutterCause.Dpc:
                    allowed.Add(AdaptiveAction.GameQos);
                    allowed.Add(AdaptiveAction.GamePriority);
                    if (elite) allowed.Add(AdaptiveAction.EliteCorePartition);
                    break;
                case ZenkaiBooster.Monitoring.StutterCause.Memory:
                    allowed.Add(AdaptiveAction.ContenderMemoryPriority);
                    break;
                case ZenkaiBooster.Monitoring.StutterCause.StorageContention:
                case ZenkaiBooster.Monitoring.StutterCause.GameStreaming:
                    allowed.Add(AdaptiveAction.DiskContenderThrottle);
                    break;
                case ZenkaiBooster.Monitoring.StutterCause.CpuContention:
                    allowed.Add(AdaptiveAction.ContenderEcoQos);
                    allowed.Add(AdaptiveAction.ContenderCpuSets);
                    if (elite) allowed.Add(AdaptiveAction.EliteCorePartition);
                    break;
                case ZenkaiBooster.Monitoring.StutterCause.GpuContention:
                    allowed.Add(AdaptiveAction.GpuContenderThrottle);
                    break;
                case ZenkaiBooster.Monitoring.StutterCause.Vram:
                case ZenkaiBooster.Monitoring.StutterCause.Unexplained:
                    notes.Add("Ruckler-Ursache „" + ZenkaiBooster.Monitoring.StutterAnalyzer.Title(stutter.Cause) +
                              "“ – systemseitig nicht behebbar, keine Änderung wird dafür getestet.");
                    break;
            }
        }
        // GPU-bound: other processes on the GPU compete directly (measured per process; the candidate needs real GPU load).
        if (plan.Focus == LimitKind.Gpu) allowed.Add(AdaptiveAction.GpuContenderThrottle);
        if (limiterAllowed && plan.Focus is not (LimitKind.WrongGpu or LimitKind.FrameCap)
            && (stutter is { Active: true } || plan.Focus == LimitKind.Gpu))
            allowed.Add(AdaptiveAction.SmartLimiter);
        if (CounterproductiveReason(AdaptiveAction.PowerPlan, report) != null) allowed.Remove(AdaptiveAction.PowerPlan);
        return plan with { Allowed = allowed, Notes = notes, StutterFocus = cause };
    }

    /// <summary>Score bonus for the actions that address the stutter cause.</summary>
    public static double StutterBonus(AdaptiveAction action, ZenkaiBooster.Monitoring.StutterCause cause) => (cause, action) switch
    {
        (ZenkaiBooster.Monitoring.StutterCause.Dpc, AdaptiveAction.EliteCorePartition or AdaptiveAction.GameQos or AdaptiveAction.GamePriority) => 3,
        (ZenkaiBooster.Monitoring.StutterCause.Memory, AdaptiveAction.ContenderMemoryPriority) => 3,
        (ZenkaiBooster.Monitoring.StutterCause.StorageContention or ZenkaiBooster.Monitoring.StutterCause.GameStreaming, AdaptiveAction.DiskContenderThrottle) => 3,
        (ZenkaiBooster.Monitoring.StutterCause.CpuContention, AdaptiveAction.ContenderEcoQos or AdaptiveAction.ContenderCpuSets or AdaptiveAction.EliteCorePartition) => 3,
        (ZenkaiBooster.Monitoring.StutterCause.GpuContention, AdaptiveAction.GpuContenderThrottle) => 3,
        _ => 0
    };

    public static ActionPlan Plan(BottleneckReport? report)
    {
        var notes = new List<string>();
        if (report == null)
            return new ActionPlan(new HashSet<AdaptiveAction>(CpuSide), notes, LimitKind.Unknown, FromReport: false);

        var allowed = new HashSet<AdaptiveAction>();
        LimitKind primary = report.Primary;

        if (primary == LimitKind.WrongGpu)
        {
            notes.Add("Spiel läuft auf der falschen GPU – keine Experimente, bis die Grafikeinstellung korrigiert ist.");
            return new ActionPlan(allowed, notes, primary, true);
        }

        // primary
        switch (primary)
        {
            case LimitKind.Unknown:
            case LimitKind.Balanced:
                allowed.UnionWith(CpuSide);
                break;
            case LimitKind.CpuGameThread:
                allowed.UnionWith(new[] { AdaptiveAction.GameQos, AdaptiveAction.GamePriority, AdaptiveAction.PowerPlan,
                    AdaptiveAction.ContenderEcoQos, AdaptiveAction.ContenderCpuSets });
                break;
            case LimitKind.Cpu:
                allowed.UnionWith(new[] { AdaptiveAction.ContenderEcoQos, AdaptiveAction.ContenderCpuSets,
                    AdaptiveAction.GamePriority, AdaptiveAction.GameQos, AdaptiveAction.PowerPlan });
                break;
            case LimitKind.BackgroundContention:
                allowed.UnionWith(new[] { AdaptiveAction.ContenderEcoQos, AdaptiveAction.ContenderCpuSets,
                    AdaptiveAction.GamePriority, AdaptiveAction.GameQos });
                break;
            case LimitKind.Gpu:
                notes.Add("GPU-limitiert – CPU-seitige Änderungen bringen hier nichts; Grafikeinstellungen, Auflösung oder Upscaling entscheiden.");
                break;
            case LimitKind.FrameCap:
                notes.Add("FPS-Limit aktiv – solange das Limit greift, kann keine CPU-Änderung mehr FPS bringen.");
                break;
            case LimitKind.VramPressure:
                notes.Add("Grafikspeicher fast voll – CPU-seitig nicht lösbar (Texturen/Auflösung senken).");
                break;
            case LimitKind.ThermalThrottling:
            case LimitKind.PowerLimit:
            case LimitKind.CpuClockLimit:
                // Heat/power limited without a CPU/GPU saturation: contention can still matter, the power plan never.
                allowed.UnionWith(new[] { AdaptiveAction.GameQos, AdaptiveAction.GamePriority,
                    AdaptiveAction.ContenderEcoQos, AdaptiveAction.ContenderCpuSets });
                break;
        }

        // primary or secondary resource limits add their own actions (they help the 1 % lows even when GPU-bound)
        if (report.Has(LimitKind.RamPressure)) allowed.Add(AdaptiveAction.ContenderMemoryPriority);
        if (report.Has(LimitKind.Storage)) allowed.Add(AdaptiveAction.DiskContenderThrottle);
        if (report.Has(LimitKind.BackgroundContention) && primary is not (LimitKind.Gpu or LimitKind.FrameCap or LimitKind.VramPressure))
        {
            allowed.Add(AdaptiveAction.ContenderEcoQos);
            allowed.Add(AdaptiveAction.ContenderCpuSets);
        }

        // vetoes
        if (CounterproductiveReason(AdaptiveAction.PowerPlan, report) is { } veto)
        {
            allowed.Remove(AdaptiveAction.PowerPlan);
            notes.Add(veto);
        }

        if (report.Has(LimitKind.RamPressure))
            notes.Add("RAM-Druck: Hintergrundprogramme erhalten testweise eine niedrigere Speicherpriorität – RAM wird nie „bereinigt“.");
        return new ActionPlan(allowed, notes, primary, true);
    }

    /// <summary>
    /// German reason why <paramref name="action"/> is counterproductive under <paramref name="report"/> (a kept change is then
    /// rolled back at once), null when it is not.
    /// </summary>
    public static string? CounterproductiveReason(AdaptiveAction action, BottleneckReport? report)
    {
        if (report == null) return null;
        if (action is AdaptiveAction.PowerPlan or AdaptiveAction.EliteCpuPower)
        {
            if (report.Has(LimitKind.CpuClockLimit))
                return "CPU-Taktbegrenzung durch Temperatur/Power-Limit – ein Höchstleistungsplan bzw. 100 % Prozessorzustand erzeugt nur mehr Wärme und wird nicht verwendet.";
            if (report.Has(LimitKind.ThermalThrottling))
                return "Thermische Drosselung – ein Höchstleistungsplan erhöht Wärme und Verbrauch und wird nicht verwendet.";
            if (report.Has(LimitKind.PowerLimit))
                return "Power-Limit erreicht – ein Höchstleistungsplan verschiebt nur Leistungsbudget (bei Notebooks teilen sich CPU und GPU das Budget) und wird nicht verwendet.";
        }
        return null;
    }

    /// <summary>A kept change is rolled back only when the counterproductive limit lasted at least this long (no reaction to a short peak).</summary>
    public const double RollbackMinLimitSeconds = 30;

    /// <summary>
    /// Rollback rule for a kept change: true (with a German reason) when it has become counterproductive and the limit that
    /// makes it so has been active for at least <see cref="RollbackMinLimitSeconds"/>.
    /// </summary>
    public static bool ShouldRollBack(AdaptiveAction kept, BottleneckReport? report, out string reason)
    {
        reason = "";
        if (report == null || CounterproductiveReason(kept, report) is not { } why) return false;
        bool sustained = report.Findings.Any(f =>
            f.Kind is LimitKind.ThermalThrottling or LimitKind.PowerLimit or LimitKind.CpuClockLimit &&
            f.ActiveSeconds >= RollbackMinLimitSeconds);
        if (!sustained) return false;
        reason = why;
        return true;
    }

    /// <summary>Score bonus for an action that directly targets the primary limit (ties → the targeted action first).</summary>
    public static double FocusBonus(AdaptiveAction action, LimitKind focus) => (focus, action) switch
    {
        (LimitKind.CpuGameThread, AdaptiveAction.GameQos or AdaptiveAction.GamePriority) => 2,
        (LimitKind.Cpu or LimitKind.BackgroundContention, AdaptiveAction.ContenderEcoQos or AdaptiveAction.ContenderCpuSets) => 2,
        (LimitKind.RamPressure, AdaptiveAction.ContenderMemoryPriority) => 4,
        (LimitKind.Storage, AdaptiveAction.DiskContenderThrottle) => 4,
        _ => 0
    };
}
