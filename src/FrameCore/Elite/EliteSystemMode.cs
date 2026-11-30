// =====================================================================================
//  ELITE SYSTEM MODE – deeper, hardware-adaptive system changes for nanos world.
//
//  Every lever here is a documented Windows interface reachable from an elevated user-mode process:
//    * D3DKMTSet/GetProcessSchedulingPriorityClass (d3dkmthk.h, gdi32) – GPU scheduling priority of the game process
//    * Get/SetProcessDefaultCpuSets (processthreadsapi.h) – CPU partition game ↔ background, DPC/ISR-aware
//    * PowerRead/WriteACValueIndex + PowerSetActiveScheme (powrprof.h) – EPP, boost mode, core parking (AC only)
//    * PDH \Processor Information(*)\% DPC Time / % Interrupt Time – where interrupt work lands (read only)
//  No kernel driver is used or needed (see docs/ELITE.md: everything a signed driver could add is either reachable
//  through these APIs or – like moving interrupt affinity – requires a device restart during the game).
//  Every change is journaled write-ahead with its original value, restored by the handlers below (session end, game
//  exit/crash, watchdog, reboot recovery, --restore-all) and – like every other change – only kept when the A/B/A
//  measurement of the Adaptive Core Engine proves a benefit.
// =====================================================================================
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using FrameCore.Adaptive;
using FrameCore.Core;
using FrameCore.Hardware;
using FrameCore.Monitoring;
using FrameCore.Optimization;
using static FrameCore.Optimization.OptimizationNative;

namespace FrameCore.Elite;

/// <summary>One measure of the Elite mode as shown in the confirmation dialog.</summary>
/// <param name="Available">True = will be tested (A/B/A); false = skipped on this system, see <paramref name="Reason"/>.</param>
public sealed record EliteMeasure(string Id, string Name, string Description, bool Available, string? Reason)
{
    /// <summary>One short line for the compact confirmation dialog (null = first sentence of the description).</summary>
    public string? Summary { get; init; }
}

/// <param name="BlockReason">Why the mode cannot be activated right now (null = can be activated).</param>
public sealed record EliteReadiness(string? BlockReason, IReadOnlyList<EliteMeasure> Measures)
{
    public bool CanActivate => BlockReason is null && Measures.Any(m => m.Available);
}

/// <summary>Actions the Adaptive Core Engine calls for the Elite candidates. Implementations never throw.</summary>
public interface IEliteActions
{
    bool Active { get; }
    EliteCorePlan? CorePlan { get; }
    bool NeedsGpuPriority(GameProcessInfo game);
    bool ApplyGpuPriority(GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds);
    bool ApplyCorePartition(GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds);
    IReadOnlyList<ElitePowerChange> PlannedPowerChanges();
    bool ApplyCpuPower(IChangeJournal journal, out IReadOnlyList<string> entryIds);
    IEnumerable<IRestoreHandler> CreateRestoreHandlers();
}

public sealed class EliteSystemMode : IEliteActions
{
    private const string Src = "Elite";

    public const string GpuPriorityId = "elite-gpu-priority";
    public const string CorePartitionId = "elite-core-partition";
    public const string CpuPowerId = "elite-cpu-power";

    /// <summary>D3DKMT_SCHEDULINGPRIORITYCLASS (d3dkmthk.h).</summary>
    public const int GpuPriorityNormal = 2, GpuPriorityHigh = 4, GpuPriorityRealtime = 5;

    /// <summary>Background processes using less CPU than this (ms per second) are left alone by the partition.</summary>
    public const double ActiveProcessMinMsPerSec = 20;
    private const int MaxPartitionedProcesses = 24;

    private readonly BoosterConfig _cfg;
    private readonly BackgroundManager _bg;
    private readonly object _sync = new();
    private volatile bool _active;
    private EliteCorePlan? _corePlan;

    public EliteSystemMode(BoosterConfig cfg, BackgroundManager bg)
    {
        _cfg = cfg ?? new BoosterConfig();
        _bg = bg ?? throw new ArgumentNullException(nameof(bg));
    }

    public bool Active => _active;
    public EliteCorePlan? CorePlan { get { lock (_sync) return _corePlan; } }

    /// <summary>Raised (thread pool) when the mode is switched on or off.</summary>
    public event Action<bool>? ActiveChanged;

    // =====================================================================================================
    // readiness / activation
    // =====================================================================================================

    /// <summary>
    /// What the Elite mode would do on this PC right now (dialog content). Measures the DPC/ISR distribution for ~1 s.
    /// Never throws.
    /// </summary>
    public EliteReadiness Probe(GameProcessInfo? game, bool gameValidated)
    {
        string? block = null;
        if (!Elevation.IsElevated) block = "Administratorrechte fehlen – der Boost muss mit Administratorfreigabe laufen.";
        else if (game is null || !gameValidated) block = "nanos world wurde nicht eindeutig als laufendes Spiel erkannt.";
        else if (!ProcessIdentity.IsSameProcess(game.Pid, ProcessIdentity.GetStartTime(game.Pid))) block = "Der Spielprozess läuft nicht mehr.";

        var list = new List<EliteMeasure>();
        try
        {
            // GPU scheduling priority
            bool d3dkmt = EliteNative.HasD3dkmtPriority();
            list.Add(new EliteMeasure(GpuPriorityId, "GPU-Scheduling-Priorität „Hoch“",
                "Der Grafikkern-Scheduler (dxgkrnl) bevorzugt die GPU-Befehle von nanos world gegenüber anderen Programmen, die " +
                "gleichzeitig die GPU nutzen (Browser-Video, Discord, Aufnahme). Nie „Echtzeit“ – die Desktopausgabe bleibt bedient.",
                d3dkmt, d3dkmt ? null : "D3DKMT-Schnittstelle in gdi32.dll nicht vorhanden.")
            { Summary = "Grafikbefehle von nanos world haben Vorrang vor anderen Programmen." });

            // core partition
            var topology = CpuOptimizer.QueryTopology();
            var dpc = SampleDpcIsr(topology, TimeSpan.FromSeconds(1));
            var (plan, skip) = ElitePlanner.PlanCores(topology, dpc);
            lock (_sync) _corePlan = plan;
            list.Add(new EliteMeasure(CorePartitionId, "Kern-Aufteilung Spiel ↔ System",
                plan is null ? "Teilt die Prozessoren zwischen Spiel und aktiven Hintergrundprozessen auf."
                    : $"{plan.Strategy}: {plan.Description}. Audio-, Eingabe-, Netzwerk- und Systemprozesse sind ausgenommen und laufen weiter auf allen Kernen.",
                plan is not null, skip)
            {
                Summary = plan is null ? null
                    : $"{plan.Strategy}: Spiel auf {plan.GameCpuSetIds.Count}, Hintergrund auf {plan.ReserveCpuSetIds.Count} logischen Prozessoren."
            });

            // processor power
            bool onBattery = HardwareDetector.ReadPowerSource().Source == PowerSource.Battery;
            var powerPlan = PlanPowerNow(topology);
            string? powerSkip = onBattery ? "Akkubetrieb – Energieeinstellungen bleiben unverändert."
                : powerPlan.Changes.Count == 0 ? "Bereits optimal eingestellt" + (powerPlan.Skipped.Count > 0 ? " (" + string.Join(" ", powerPlan.Skipped) + ")" : ".")
                : null;
            list.Add(new EliteMeasure(CpuPowerId, "Prozessor-Energieverwaltung (Netzbetrieb)",
                powerPlan.Changes.Count > 0
                    ? string.Join("; ", powerPlan.Changes.Select(c => $"{c.Name}: {c.Why}")) +
                      (powerPlan.Skipped.Count > 0 ? ". " + string.Join(" ", powerPlan.Skipped) : "") +
                      " Nur der aktive Energieplan, nur Netzbetrieb; wird bei Temperatur-/Power-Limit nicht verwendet."
                    : "EPP, Boost-Modus und Kernparken des aktiven Energieplans.",
                powerSkip is null, powerSkip)
            { Summary = "Sofortiges Hochtakten: EPP, Boost-Modus und Kernparken (nur Netzbetrieb)." });
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Elite-Bereitschaftsprüfung fehlgeschlagen", ex);
            block ??= "Systemprüfung fehlgeschlagen: " + ex.Message;
        }

        // Examined and deliberately not done – shown so nothing is silently claimed.
        foreach (var (id, name, reason) in NotAppliedByDesign) list.Add(new EliteMeasure(id, name, "", false, reason));
        return new EliteReadiness(block, list);
    }

    /// <summary>Measures examined for the Elite mode that are not applied, with the reason (dialog + docs).</summary>
    public static readonly IReadOnlyList<(string Id, string Name, string Reason)> NotAppliedByDesign = new[]
    {
        ("elite-interrupt-affinity", "Interrupt-Affinität (MSI/Affinity Policy)",
            "Wird nur beim Neustart des Geräts wirksam – GPU, Netzwerk oder USB während des Spiels neu zu starten ist nicht vertretbar. " +
            "Stattdessen weicht das Spiel den Kernen mit der meisten Interrupt-Last aus (Kern-Aufteilung)."),
        ("elite-hags", "Hardwarebeschleunigte GPU-Planung (HAGS)",
            "Umschalten erfordert einen Neustart; der aktuelle Zustand wird nur angezeigt."),
        ("elite-timer", "Globale Timer-Auflösung",
            "Seit Windows 10 2004 pro Prozess – ein fremder Prozess kann die Timer-Auflösung des Spiels nicht verbessern (Placebo)."),
        ("elite-standby", "Standby-Liste leeren / „RAM bereinigen“",
            "Verwirft zwischengespeicherte Daten, die das Spiel danach erneut von der SSD lesen müsste – kein messbarer Vorteil."),
        ("elite-kernel-driver", "Eigener Kernel-Treiber",
            "Nicht erforderlich: Alle sinnvollen Hebel (CPU-Sets, GPU-Priorität, Energieverwaltung, DPC-Messung) sind über " +
            "dokumentierte Schnittstellen erreichbar. Ein Treiber würde nur Angriffsfläche hinzufügen."),
        ("elite-game-memory", "Eingriffe in den Spielprozess (Speicher, Threads, Code)",
            "Ausgeschlossen – kein Zugriff auf Spielspeicher, keine Thread-Manipulation, kein Eingriff in Anti-Cheat."),
    };

    public void Activate()
    {
        _active = true;
        Log.Info(Src, "ELITE SYSTEM MODE aktiviert – Elite-Maßnahmen werden einzeln per A/B/A geprüft.");
        try { ActiveChanged?.Invoke(true); } catch (Exception ex) { Log.Warn(Src, "ActiveChanged-Handler", ex); }
    }

    /// <summary>Stops offering Elite measures (session end). Kept Elite changes are reverted with the rest of the session.</summary>
    public void Deactivate()
    {
        if (!_active) return;
        _active = false;
        Log.Info(Src, "ELITE SYSTEM MODE deaktiviert.");
        try { ActiveChanged?.Invoke(false); } catch (Exception ex) { Log.Warn(Src, "ActiveChanged-Handler", ex); }
    }

    // =====================================================================================================
    // DPC / ISR distribution (PDH, read only)
    // =====================================================================================================

    /// <summary>% DPC + % interrupt time per CPU set id over <paramref name="window"/>; null when PDH is unavailable.</summary>
    internal static IReadOnlyDictionary<uint, double>? SampleDpcIsr(CpuTopologyInfo topology, TimeSpan window)
    {
        try
        {
            using var q = PdhQuery.TryOpen();
            if (q == null) return null;
            IntPtr dpc = q.AddCounter(@"\Processor Information(*)\% DPC Time");
            IntPtr isr = q.AddCounter(@"\Processor Information(*)\% Interrupt Time");
            if (dpc == IntPtr.Zero || isr == IntPtr.Zero) return null;
            q.Collect();
            Thread.Sleep(window);
            if (!q.Collect()) return null;
            var sum = new Dictionary<(int, int), double>();
            foreach (IntPtr c in new[] { dpc, isr })
            {
                foreach (var item in q.GetArray(c))
                {
                    if (!item.IsValid) continue;
                    // instance "group,index" ("_Total" and "0,_Total" are skipped)
                    string name = item.Name.ToString();
                    int comma = name.IndexOf(',');
                    if (comma < 0 || !int.TryParse(name.AsSpan(0, comma), NumberStyles.None, CultureInfo.InvariantCulture, out int g) ||
                        !int.TryParse(name.AsSpan(comma + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int lp)) continue;
                    sum[(g, lp)] = (sum.TryGetValue((g, lp), out double v) ? v : 0) + Math.Max(0, item.Value);
                }
            }
            var result = new Dictionary<uint, double>();
            foreach (var s in topology.CpuSets)
                if (sum.TryGetValue((s.Group, s.LogicalProcessorIndex), out double v)) result[s.Id] = v;
            return result.Count > 0 ? result : null;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "DPC/ISR-Verteilung nicht messbar: " + ex.Message);
            return null;
        }
    }

    // =====================================================================================================
    // GPU scheduling priority
    // =====================================================================================================

    /// <summary>D3DKMT_SCHEDULINGPRIORITYCLASS_BELOW_NORMAL.</summary>
    public const int GpuPriorityBelowNormal = 1;

    /// <summary>
    /// Realtime stabilizer: GPU scheduling priority class of one measured GPU contender Normal → Below normal (D3DKMT, same
    /// journal kind and restore handler as the game's priority, so session end / crash recovery restore it). Only from
    /// exactly Normal – a program that chose its own class is left alone. The caller checks eligibility. Independent of
    /// <see cref="Active"/> (part of the stabilizer, which runs in every boost). Never throws.
    /// </summary>
    public static string? LowerContenderGpuPriority(int pid, string name, IChangeJournal journal)
    {
        if (journal is null || !EliteNative.HasD3dkmtPriority()) return null;
        try
        {
            long start = ProcessIdentity.GetStartTime(pid);
            if (start == 0) return null;
            using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
            if (h.IsInvalid) return null;
            if (!EliteNative.TryGetGpuPriority(h, out int original) || original != GpuPriorityNormal) return null;
            JournalEntry entry = journal.Record(ChangeKinds.EliteGpuPriority, $"GPU-Scheduling-Priorität von {name} ({pid}) → Niedriger als normal",
                new Dictionary<string, string> { ["pid"] = Inv(pid), ["startTime"] = Inv(start), ["originalClass"] = Inv(original) });
            int status = EliteNative.SetGpuPriority(h, GpuPriorityBelowNormal);
            if (status != 0 || !EliteNative.TryGetGpuPriority(h, out int now) || now != GpuPriorityBelowNormal)
            {
                journal.Remove(entry.Id);
                Log.Info(Src, $"GPU-Priorität von {name} nicht setzbar (NTSTATUS 0x{status:X8}).");
                return null;
            }
            Log.Info(Src, $"GPU-Scheduling-Priorität von {name} ({pid}): Normal → Niedriger als normal.");
            return entry.Id;
        }
        catch (JournalWriteException ex) { Log.Error(Src, "Journal nicht schreibbar – keine Änderung", ex); return null; }
        catch (Exception ex) { Log.Warn(Src, "GPU-Priorität eines Hintergrundprozesses fehlgeschlagen", ex); return null; }
    }

    /// <summary>Restores exactly these GPU-priority entries (realtime revert).</summary>
    public static RestoreReport RevertGpuPriorityEntries(IChangeJournal journal, IReadOnlyCollection<string> entryIds) =>
        RestoreCoordinator.RestoreEntries(journal, new IRestoreHandler[] { new GpuPriorityRestoreHandler() }, entryIds);

    public bool NeedsGpuPriority(GameProcessInfo game)
    {
        if (!EliteNative.HasD3dkmtPriority()) return false;
        // dxgkrnl answers the priority query only on a handle that also carries PROCESS_SET_INFORMATION (else 0xC0000022).
        using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, game.Pid);
        return !h.IsInvalid && EliteNative.TryGetGpuPriority(h, out int cls) && cls < GpuPriorityHigh;
    }

    public bool ApplyGpuPriority(GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        entryIds = Array.Empty<string>();
        if (!_active || journal is null || game is null) return false;
        try
        {
            long start = ProcessIdentity.GetStartTime(game.Pid);
            if (start == 0) return false;
            using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, game.Pid);
            if (h.IsInvalid) { Log.Warn(Src, $"Spielprozess nicht öffnbar: {ErrorText(Marshal.GetLastWin32Error())}"); return false; }
            if (!EliteNative.TryGetGpuPriority(h, out int original)) { Log.Warn(Src, "GPU-Priorität des Spiels nicht lesbar."); return false; }
            if (original >= GpuPriorityHigh) return true; // already high – nothing to do

            JournalEntry entry = journal.Record(ChangeKinds.EliteGpuPriority, $"GPU-Scheduling-Priorität von {game.Name} ({game.Pid}) → Hoch",
                new Dictionary<string, string> { ["pid"] = Inv(game.Pid), ["startTime"] = Inv(start), ["originalClass"] = Inv(original) });
            int status = EliteNative.SetGpuPriority(h, GpuPriorityHigh);
            if (status != 0 || !EliteNative.TryGetGpuPriority(h, out int now) || now != GpuPriorityHigh)
            {
                journal.Remove(entry.Id);
                Log.Warn(Src, $"GPU-Scheduling-Priorität nicht setzbar (NTSTATUS 0x{status:X8}).");
                return false;
            }
            Log.Info(Src, $"GPU-Scheduling-Priorität von {game.Name}: {original} → {GpuPriorityHigh} (Hoch).");
            entryIds = new[] { entry.Id };
            return true;
        }
        catch (JournalWriteException ex) { Log.Error(Src, "Journal nicht schreibbar – keine Änderung", ex); return false; }
        catch (Exception ex) { Log.Error(Src, "GPU-Scheduling-Priorität fehlgeschlagen", ex); return false; }
    }

    // =====================================================================================================
    // core partition (game ↔ active background), DPC-aware
    // =====================================================================================================

    public bool ApplyCorePartition(GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        var ids = new List<string>();
        entryIds = ids;
        EliteCorePlan? plan = CorePlan;
        if (!_active || journal is null || game is null || plan is null) return false;
        try
        {
            // 1) the game
            long start = ProcessIdentity.GetStartTime(game.Pid);
            if (start == 0) return false;
            string? gameEntry = SetCpuSets(game.Pid, start, game.Name, plan.GameCpuSetIds.ToArray(), "game", journal);
            if (gameEntry != null) ids.Add(gameEntry);

            // 2) background processes that are actually active (CPU time in the last second); idle ones do not compete.
            foreach (var (pid, pstart, name) in ActiveBackgroundProcesses(game, TimeSpan.FromSeconds(1)))
            {
                if (!_active) break;
                string? e = SetCpuSets(pid, pstart, name, plan.ReserveCpuSetIds.ToArray(), "background", journal);
                if (e != null) ids.Add(e);
            }
            Log.Info(Src, $"Kern-Aufteilung angewendet ({ids.Count} Prozess(e)): {plan.Description}.");
            return ids.Count > 0 || gameEntry is null; // game already partitioned and nothing else active = fine
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Kern-Aufteilung fehlgeschlagen", ex);
            return ids.Count > 0;
        }
    }

    /// <summary>Eligible background processes with ≥ <see cref="ActiveProcessMinMsPerSec"/> CPU ms/s (BackgroundManager rules).</summary>
    private List<(int Pid, long Start, string Name)> ActiveBackgroundProcesses(GameProcessInfo game, TimeSpan window)
    {
        var first = new Dictionary<int, TimeSpan>();
        foreach (var p in Process.GetProcesses())
        {
            try { first[p.Id] = p.TotalProcessorTime; } catch { /* protected / exited */ }
            finally { p.Dispose(); }
        }
        Thread.Sleep(window);
        var result = new List<(int, long, string, double)>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!first.TryGetValue(p.Id, out var t0)) continue;
                double ms = (p.TotalProcessorTime - t0).TotalMilliseconds / window.TotalSeconds;
                if (ms < ActiveProcessMinMsPerSec) continue;
                if (!_bg.IsEligibleContender(p.Id, game, out string name)) continue;
                if (EliteExclusions.IsExcluded(name)) continue;
                long start = ProcessIdentity.GetStartTime(p.Id);
                if (start != 0) result.Add((p.Id, start, name, ms));
            }
            catch { /* exited */ }
            finally { p.Dispose(); }
        }
        return result.OrderByDescending(r => r.Item4).Take(MaxPartitionedProcesses).Select(r => (r.Item1, r.Item2, r.Item3)).ToList();
    }

    private string? SetCpuSets(int pid, long start, string name, uint[] target, string role, IChangeJournal journal)
    {
        if (!ProcessIdentity.IsSameProcess(pid, start)) return null;
        using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        uint[]? original = EliteNative.ReadDefaultCpuSets(h);
        if (original is null) return null;
        if (original.Length == target.Length && original.OrderBy(x => x).SequenceEqual(target.OrderBy(x => x))) return null;
        // A process that already restricts itself to a subset (e.g. by its own choice) is not widened or moved.
        if (role == "background" && original.Length > 0) return null;

        JournalEntry entry;
        try
        {
            entry = journal.Record(ChangeKinds.EliteCpuSets, $"{name} ({pid}) → CPU-Sets {string.Join(",", target)} ({role})",
                new Dictionary<string, string>
                {
                    ["pid"] = Inv(pid), ["startTime"] = Inv(start), ["role"] = role,
                    ["originalCpuSetIds"] = string.Join(",", original.Select(Inv))
                });
        }
        catch (JournalWriteException ex) { Log.Error(Src, "Journal nicht schreibbar – keine Änderung", ex); return null; }

        if (!SetProcessDefaultCpuSets(h, target, (uint)target.Length))
        {
            journal.Remove(entry.Id);
            Log.Debug(Src, $"{name} ({pid}): CPU-Sets nicht setzbar: {ErrorText(Marshal.GetLastWin32Error())}");
            return null;
        }
        return entry.Id;
    }

    // =====================================================================================================
    // processor power (AC values of the active scheme)
    // =====================================================================================================

    private static (IReadOnlyList<ElitePowerChange> Changes, IReadOnlyList<string> Skipped) PlanPowerNow(CpuTopologyInfo topology)
    {
        var current = new Dictionary<Guid, uint>();
        Guid? scheme = PowerManager.GetActiveScheme();
        if (scheme is { } s)
        {
            foreach (var setting in new[] { ElitePlanner.PerfEnergyPreference, ElitePlanner.PerfBoostMode, ElitePlanner.CoreParkingMinCores })
                if (EliteNative.TryReadAc(s, setting, out uint v)) current[setting] = v;
        }
        return ElitePlanner.PlanPower(current, ElitePlanner.IsDualCcdX3d(topology));
    }

    public IReadOnlyList<ElitePowerChange> PlannedPowerChanges()
    {
        try { return PlanPowerNow(CpuOptimizer.QueryTopology()).Changes; }
        catch { return Array.Empty<ElitePowerChange>(); }
    }

    public bool ApplyCpuPower(IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        var ids = new List<string>();
        entryIds = ids;
        if (!_active || journal is null) return false;
        if (HardwareDetector.ReadPowerSource().Source == PowerSource.Battery) return false;
        Guid? active = PowerManager.GetActiveScheme();
        if (active is not { } scheme) return false;
        bool ok = true;
        foreach (var change in PlannedPowerChanges())
        {
            if (!EliteNative.TryReadAc(scheme, change.Setting, out uint original)) { ok = false; continue; }
            if (original == change.Target) continue;
            JournalEntry entry;
            try
            {
                entry = journal.Record(ChangeKinds.ElitePowerSetting, $"{change.Name} (Netzbetrieb) {original} → {change.Target}",
                    new Dictionary<string, string>
                    {
                        ["scheme"] = scheme.ToString("D"), ["setting"] = change.Setting.ToString("D"), ["acValue"] = Inv(original)
                    });
            }
            catch (JournalWriteException ex) { Log.Error(Src, "Journal nicht schreibbar – keine Änderung", ex); ok = false; continue; }
            if (!EliteNative.WriteAcAndApply(scheme, change.Setting, change.Target))
            {
                journal.Remove(entry.Id);
                ok = false;
                continue;
            }
            Log.Info(Src, $"{change.Name}: {original} → {change.Target} (Netzbetrieb).");
            ids.Add(entry.Id);
        }
        return ok;
    }

    // =====================================================================================================
    // restore handlers (journal replay guards: the journal file is user-writable)
    // =====================================================================================================

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() => CreateHandlers();

    /// <summary>Handlers for the Elite journal kinds; usable without an instance (watchdog, recovery, --restore-all).</summary>
    public static IEnumerable<IRestoreHandler> CreateHandlers() => new IRestoreHandler[]
    {
        new GpuPriorityRestoreHandler(), new CpuSetsRestoreHandler(), new PowerRestoreHandler()
    };

    private sealed class GpuPriorityRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.EliteGpuPriority;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!TryGetInt(entry, "pid", out int pid) || !TryGetLong(entry, "startTime", out long start) ||
                    !TryGetInt(entry, "originalClass", out int original) || original < 0 || original > GpuPriorityHigh)
                {
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id} (GPU-Priorität) ungültig – verworfen, nichts geändert.");
                    return true;
                }
                if (!ProcessIdentity.IsSameProcess(pid, start)) return true; // process gone = priority gone with it
                using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
                if (h.IsInvalid) return !ProcessIdentity.IsSameProcess(pid, start);
                int status = EliteNative.SetGpuPriority(h, original);
                if (status != 0) { Log.Warn(Src, $"GPU-Priorität nicht wiederherstellbar (0x{status:X8})."); return !ProcessIdentity.IsSameProcess(pid, start); }
                Log.Info(Src, $"GPU-Scheduling-Priorität von Prozess {pid} auf {original} zurückgesetzt.");
                return true;
            }
            catch (Exception ex) { Log.Warn(Src, "GPU-Priorität: Wiederherstellung fehlgeschlagen", ex); return false; }
        }
    }

    private sealed class CpuSetsRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.EliteCpuSets;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!TryGetInt(entry, "pid", out int pid) || !TryGetLong(entry, "startTime", out long start))
                {
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id} (CPU-Sets) ungültig – verworfen.");
                    return true;
                }
                if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                var system = CpuOptimizer.QueryTopology().CpuSets.Select(s => s.Id).ToHashSet();
                var original = new List<uint>();
                foreach (var part in entry.Get("originalCpuSetIds").Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) || !system.Contains(id))
                    {
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id}: unbekannte CPU-Set-Id „{part}“ – verworfen, nichts geändert.");
                        return true;
                    }
                    original.Add(id);
                }
                using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION, false, pid);
                if (h.IsInvalid) return !ProcessIdentity.IsSameProcess(pid, start);
                bool ok = original.Count == 0 ? SetProcessDefaultCpuSets(h, null, 0) : SetProcessDefaultCpuSets(h, original.ToArray(), (uint)original.Count);
                if (!ok) return !ProcessIdentity.IsSameProcess(pid, start);
                return true;
            }
            catch (Exception ex) { Log.Warn(Src, "CPU-Sets: Wiederherstellung fehlgeschlagen", ex); return false; }
        }
    }

    private sealed class PowerRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.ElitePowerSetting;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!Guid.TryParse(entry.Get("scheme"), out Guid scheme) || !Guid.TryParse(entry.Get("setting"), out Guid setting) ||
                    !TryGetUInt(entry, "acValue", out uint value) || ElitePlanner.MaxValue(setting) is not { } max || value > max)
                {
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Energieeinstellung) ungültig oder nicht von dieser App – verworfen, nichts geändert.");
                    return true;
                }
                var schemes = PowerManager.EnumerateSchemes();
                if (schemes is null) return false;           // retry later
                if (!schemes.Contains(scheme)) return true;  // scheme deleted – nothing to restore
                if (!EliteNative.WriteAcAndApply(scheme, setting, value)) return false;
                Log.Info(Src, $"Energieeinstellung {setting:D} auf {value} zurückgesetzt (Netzbetrieb).");
                return true;
            }
            catch (Exception ex) { Log.Warn(Src, "Energieeinstellung: Wiederherstellung fehlgeschlagen", ex); return false; }
        }
    }
}

/// <summary>Processes the Elite partition never moves: audio, input, network, display and shell paths stay on all cores.</summary>
internal static class EliteExclusions
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "audiodg", "dwm", "csrss", "winlogon", "explorer", "ctfmon", "TextInputHost", "sihost", "fontdrvhost",
        "svchost", "lsass", "services", "wininit", "smss", "spoolsv", "WmiPrvSE", "conhost", "dllhost", "RuntimeBroker",
        "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "MsMpEng", "NisSrv", "SecurityHealthService",
        "nvcontainer", "NVDisplay.Container", "atieclxx", "amdfendrsr", "RadeonSoftware", "AMDRSServ", "igfxEM",
        "Discord", "obs64", "obs32", "voicemeeter", "voicemeeterpro", "voicemeeter8", "VoiceMeeterClient",
        "47FrameCore", LegacyIdentity.ProcessName
    };

    public static bool IsExcluded(string name) => Names.Contains(name);
}

internal static class EliteNative
{
    private static readonly Lazy<bool> D3dkmt = new(() =>
    {
        try
        {
            IntPtr lib = NativeLibrary.Load("gdi32.dll");
            return NativeLibrary.TryGetExport(lib, "D3DKMTSetProcessSchedulingPriorityClass", out _) &&
                   NativeLibrary.TryGetExport(lib, "D3DKMTGetProcessSchedulingPriorityClass", out _);
        }
        catch { return false; }
    });

    public static bool HasD3dkmtPriority() => D3dkmt.Value;

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(SafeKernelHandle process, int priority);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTGetProcessSchedulingPriorityClass(SafeKernelHandle process, out int priority);

    public static bool TryGetGpuPriority(SafeKernelHandle h, out int cls)
    {
        cls = -1;
        try { return D3DKMTGetProcessSchedulingPriorityClass(h, out cls) == 0 && cls is >= 0 and <= 5; }
        catch { return false; }
    }

    public static int SetGpuPriority(SafeKernelHandle h, int cls)
    {
        if (cls is < 0 or > EliteSystemMode.GpuPriorityHigh) return unchecked((int)0xC000000D); // never REALTIME
        try { return D3DKMTSetProcessSchedulingPriorityClass(h, cls); }
        catch { return unchecked((int)0xC0000001); }
    }

    public static uint[]? ReadDefaultCpuSets(SafeKernelHandle h)
    {
        if (GetProcessDefaultCpuSets(h, null, 0, out uint required)) return Array.Empty<uint>();
        if (Marshal.GetLastWin32Error() != ERROR_INSUFFICIENT_BUFFER || required == 0) return null;
        var buf = new uint[required];
        return GetProcessDefaultCpuSets(h, buf, (uint)buf.Length, out uint got) ? buf.Take((int)got).ToArray() : null;
    }

    public static bool TryReadAc(Guid scheme, Guid setting, out uint value)
    {
        Guid s = scheme, sub = PowerManager.SubgroupProcessor, set = setting;
        return PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, out value) == 0;
    }

    /// <summary>Writes the AC value and re-applies the active scheme so the change takes effect now.</summary>
    public static bool WriteAcAndApply(Guid scheme, Guid setting, uint value)
    {
        Guid s = scheme, sub = PowerManager.SubgroupProcessor, set = setting;
        if (PowerWriteACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, value) != 0) return false;
        if (PowerManager.GetActiveScheme() is { } active && active == scheme)
        {
            Guid a = active;
            PowerSetActiveScheme(IntPtr.Zero, ref a);
        }
        return true;
    }
}
