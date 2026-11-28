using System.Globalization;
using ZenkaiBooster.Hardware;
using ZenkaiBooster.Optimization;

namespace ZenkaiBooster.Elite;

/// <summary>
/// Split of the logical processors between nanos world and everything else.
/// </summary>
/// <param name="GameCpuSetIds">Default CPU sets of the game process.</param>
/// <param name="ReserveCpuSetIds">CPU sets for active background processes; also where Windows keeps interrupt/DPC work.</param>
/// <param name="Strategy">German short name of the rule that produced the split.</param>
/// <param name="Description">German, for the confirmation dialog and the experiment record.</param>
public sealed record EliteCorePlan(IReadOnlyList<uint> GameCpuSetIds, IReadOnlyList<uint> ReserveCpuSetIds, string Strategy, string Description);

/// <summary>One processor power setting the Elite mode changes (AC value of the active scheme only).</summary>
public sealed record ElitePowerChange(Guid Setting, string Name, uint Target, string Why);

/// <summary>
/// Pure, hardware-adaptive planning of the ELITE SYSTEM MODE (no I/O – unit-tested). Nothing is hard-coded per CPU model;
/// every rule follows from the topology Windows reports (GetSystemCpuSetInformation, GetLogicalProcessorInformationEx) and
/// measured per-processor DPC/ISR time.
/// </summary>
public static class ElitePlanner
{
    /// <summary>Below this, a reserve would take a large share of the game's processors – the partition is skipped.</summary>
    public const int MinLogicalProcessors = 6;
    /// <summary>The game keeps at least this share of the logical processors on homogeneous CPUs.</summary>
    public const double MinGameShare = 0.65;

    // Processor power settings (GUID_PROCESSOR_SETTINGS_SUBGROUP members, documented in the Windows power settings reference).
    public static readonly Guid PerfEnergyPreference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");   // PERFEPP, 0..100
    public static readonly Guid PerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");          // PERFBOOSTMODE, 0..6
    public static readonly Guid CoreParkingMinCores = new("0cc5b647-c1df-4637-891a-dec35c318583");    // CPMINCORES, 0..100 %

    /// <summary>Upper bound per setting (restore guard).</summary>
    public static uint? MaxValue(Guid setting) =>
        setting == PerfEnergyPreference ? 100u : setting == PerfBoostMode ? 6u : setting == CoreParkingMinCores ? 100u : null;

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    /// <param name="dpcIsrPercent">Measured DPC + ISR time per CPU set id (% of that processor); null = not measured.</param>
    public static (EliteCorePlan? Plan, string? SkipReason) PlanCores(CpuTopologyInfo topology, IReadOnlyDictionary<uint, double>? dpcIsrPercent)
    {
        var sets = topology?.CpuSets ?? Array.Empty<CpuSetEntry>();
        if (sets.Count < MinLogicalProcessors)
            return (null, $"Nur {sets.Count} logische Prozessoren – eine eigene Reserve für Hintergrund und Interrupts würde dem Spiel zu viel Rechenzeit nehmen.");

        // 1) Hybrid CPU (P-/E-cores): the game on the performance class, background on the efficiency cores.
        var classes = sets.Select(s => s.EfficiencyClass).Distinct().OrderBy(c => c).ToList();
        if (classes.Count > 1)
        {
            byte top = classes[^1];
            var game = sets.Where(s => s.EfficiencyClass == top).Select(s => s.Id).ToList();
            var reserve = sets.Where(s => s.EfficiencyClass != top).Select(s => s.Id).ToList();
            return (new EliteCorePlan(game, reserve, "P-/E-Kerne",
                $"nanos world auf den {game.Count} logischen Prozessoren der Leistungskerne, aktive Hintergrundprozesse auf den " +
                $"{reserve.Count} Effizienzkernen"), null);
        }

        // 2) Several L3 domains of different size (dual-CCD X3D): the game on the large-cache CCD.
        var domains = MapL3(topology!, sets);
        if (domains.Count > 1)
        {
            var bySize = domains.OrderByDescending(d => d.Size).ToList();
            if (bySize[0].Size > 0 && bySize[0].Size > bySize[1].Size)
            {
                var game = bySize[0].Ids;
                var reserve = bySize.Skip(1).SelectMany(d => d.Ids).ToList();
                return (new EliteCorePlan(game, reserve, "3D-V-Cache-CCD",
                    $"nanos world auf dem CCD mit dem größeren L3-Cache ({game.Count} logische Prozessoren, " +
                    $"{(bySize[0].Size / (1024 * 1024)).ToString("0", De)} MB), Hintergrund auf dem anderen CCD"), null);
            }
        }

        // 3) Homogeneous CPU (also single-CCD X3D and equal multi-CCD): reserve the physical core(s) that already carry
        //    the most interrupt/DPC work, so the game's threads stop competing with driver work on those processors.
        var cores = sets.GroupBy(s => (s.Group, s.CoreIndex)).Select(g => g.ToList()).ToList();
        // Two physical cores at minimum: one reserve core shared by every active background process and the interrupt/DPC
        // load queues that work behind each other (audio, input, network stalls) – the reserve must absorb bursts.
        int reserveCores = cores.Count >= 12 ? 3 : 2;
        bool measured = dpcIsrPercent is { Count: > 0 };
        var ranked = cores
            .OrderByDescending(c => measured ? c.Sum(s => dpcIsrPercent!.TryGetValue(s.Id, out var v) ? v : 0) : 0)
            .ThenBy(c => c.Min(s => s.Group * 64 + s.LogicalProcessorIndex)) // unmeasured: core of processor 0 (default interrupt target)
            .ToList();
        var reserveSets = ranked.Take(reserveCores).SelectMany(c => c).Select(s => s.Id).ToList();
        var gameSets = sets.Select(s => s.Id).Except(reserveSets).ToList();
        if (cores.Count == sets.Count && cores.Count < 8)
            return (null, "Kein SMT und weniger als 8 Kerne – eine Reserve von 2 Kernen würde dem Spiel zu viel Rechenzeit nehmen.");
        if (gameSets.Count < sets.Count * MinGameShare)
            return (null, "Die Reserve (mind. 2 Kerne für Hintergrund und Interrupts) würde dem Spiel mehr als 35 % der logischen Prozessoren nehmen.");

        double reserveLoad = measured ? ranked.Take(reserveCores).Sum(c => c.Sum(s => dpcIsrPercent!.TryGetValue(s.Id, out var v) ? v : 0)) : 0;
        string why = measured
            ? $"dort liegt die meiste Interrupt-/DPC-Last ({reserveLoad.ToString("0.0", De)} %)"
            : "DPC/ISR-Last nicht messbar – Kern von Prozessor 0 (Standardziel vieler Interrupts)";
        return (new EliteCorePlan(gameSets, reserveSets, "Interrupt-Reserve",
            $"{reserveCores} physische(r) Kern(e) ({reserveSets.Count} logische Prozessoren) als Reserve für aktive Hintergrundprozesse – " +
            $"{why}; nanos world auf den übrigen {gameSets.Count} logischen Prozessoren"), null);
    }

    private sealed record Domain(long Size, List<uint> Ids);

    private static List<Domain> MapL3(CpuTopologyInfo topology, IReadOnlyList<CpuSetEntry> sets)
    {
        var result = new List<Domain>();
        if (topology.L3Domains.Count > 1)
        {
            foreach (var d in topology.L3Domains)
            {
                var ids = sets.Where(s => d.Contains(s.Group, s.LogicalProcessorIndex)).Select(s => s.Id).ToList();
                if (ids.Count > 0) result.Add(new Domain(d.SizeBytes, ids));
            }
            if (result.Sum(d => d.Ids.Count) == sets.Count) return result;
            result.Clear();
        }
        // No sizes available: group by cache index (equal sizes → never treated as X3D).
        foreach (var g in sets.GroupBy(s => s.LastLevelCacheIndex))
            result.Add(new Domain(0, g.Select(s => s.Id).ToList()));
        return result;
    }

    /// <summary>
    /// Processor power changes for the active scheme (AC). <paramref name="current"/> holds the current AC values (missing =
    /// setting not readable → skipped). Core parking stays untouched on dual-CCD X3D CPUs (AMD's V-Cache driver parks the
    /// second CCD on purpose) and when the user disabled boost, that choice is kept.
    /// </summary>
    public static (IReadOnlyList<ElitePowerChange> Changes, IReadOnlyList<string> Skipped) PlanPower(
        IReadOnlyDictionary<Guid, uint> current, bool dualCcdX3d)
    {
        var changes = new List<ElitePowerChange>();
        var skipped = new List<string>();

        if (current.TryGetValue(PerfEnergyPreference, out uint epp))
        {
            if (epp > 0) changes.Add(new ElitePowerChange(PerfEnergyPreference, "Energieeffizienz-Präferenz (EPP)", 0,
                $"{epp} → 0: die CPU taktet bei Last sofort hoch statt Energie zu sparen"));
        }
        else skipped.Add("EPP: Einstellung auf diesem System nicht vorhanden/lesbar.");

        if (current.TryGetValue(PerfBoostMode, out uint boost))
        {
            if (boost == 0) skipped.Add("Turbo/Boost ist im Energieplan deaktiviert – diese bewusste Einstellung bleibt unverändert.");
            else if (boost is 1 or 3) changes.Add(new ElitePowerChange(PerfBoostMode, "Prozessor-Leistungssteigerungsmodus", 2,
                $"{BoostName(boost)} → Aggressiv"));
        }
        else skipped.Add("Boost-Modus: Einstellung nicht lesbar.");

        if (dualCcdX3d)
            skipped.Add("Kernparken bleibt unverändert: Bei Dual-CCD-X3D-Prozessoren parkt der AMD-Treiber den zweiten CCD absichtlich.");
        else if (current.TryGetValue(CoreParkingMinCores, out uint minCores))
        {
            if (minCores < 100) changes.Add(new ElitePowerChange(CoreParkingMinCores, "Kernparken (min. aktive Kerne)", 100,
                $"{minCores} % → 100 %: keine geparkten Kerne, kein Aufweck-Verzug"));
        }
        else skipped.Add("Kernparken: Einstellung nicht lesbar.");
        return (changes, skipped);
    }

    private static string BoostName(uint v) => v switch
    {
        1 => "Aktiviert",
        3 => "Effizient aktiviert",
        _ => v.ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>True for CPUs with several L3 domains of different size (dual-CCD X3D).</summary>
    public static bool IsDualCcdX3d(CpuTopologyInfo topology)
    {
        var sizes = topology.L3Domains.Select(d => d.SizeBytes).Where(s => s > 0).Distinct().ToList();
        return topology.L3Domains.Count > 1 && sizes.Count > 1;
    }
}
