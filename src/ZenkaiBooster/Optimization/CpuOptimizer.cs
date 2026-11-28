using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using ZenkaiBooster.Hardware;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Optimization;

public sealed record CpuTopologyInfo(int LogicalProcessors, int PhysicalCores, IReadOnlyList<CpuSetEntry> CpuSets)
{
    /// <summary>
    /// L3 cache domains with their sizes (GetLogicalProcessorInformationEx). Empty when unavailable – then CPU sets are grouped
    /// by <see cref="CpuSetEntry.LastLevelCacheIndex"/> without sizes.
    /// </summary>
    public IReadOnlyList<L3CacheDomain> L3Domains { get; init; } = Array.Empty<L3CacheDomain>();
}

public sealed record CpuSetEntry(uint Id, byte Group, byte LogicalProcessorIndex, byte CoreIndex,
    byte LastLevelCacheIndex, byte EfficiencyClass, bool Parked, bool Allocated);

/// <summary>How the CPU sets for confined background processes were chosen.</summary>
public enum BackgroundCpuSetStrategy
{
    /// <summary>Homogeneous CPU (or topology-aware selection off): the last N logical processors.</summary>
    LastLogicalProcessors,
    /// <summary>Hybrid CPU: the cores of the lowest EfficiencyClass (E-cores); the P-cores stay free for the game.</summary>
    EfficiencyCores,
    /// <summary>L3 domains of different sizes (dual-CCD X3D): the smaller one; the game keeps the large-cache CCD.</summary>
    SmallerL3Domain,
    /// <summary>Several equal L3 domains (multi-CCD): the last one.</summary>
    LastL3Domain
}

/// <param name="CpuSetIds">CPU set ids background processes are confined to (never all CPU sets of the system).</param>
/// <param name="Description">German, e.g. "die 16 Effizienzkerne (E-Kerne)".</param>
public sealed record BackgroundCpuSetPlan(BackgroundCpuSetStrategy Strategy, IReadOnlyList<uint> CpuSetIds, string Description)
{
    public int LogicalProcessorCount => CpuSetIds.Count;
}

/// <summary>
/// Game process CPU tuning: priority class and High-QoS (power throttling disabled) for the process and all of
/// its threads. Also owns the restore handlers for ProcessPriority / ProcessPowerThrottling / ThreadPowerThrottling,
/// which BackgroundManager reuses for the deprioritized (EcoQoS) background processes.
/// </summary>
public sealed class CpuOptimizer
{
    private const string Src = "CPU";

    private readonly BoosterConfig _cfg;
    private readonly object _sync = new();

    // Game thread tagging state (guarded by _sync).
    private readonly HashSet<int> _seenThreads = new();
    private int _gamePid;
    private long _gameStartTime;
    private IChangeJournal? _journal;
    private JournalEntry? _threadEntry;
    private bool _threadTaggingEnabled;

    // Stop flag: guarded by its own tiny lock (never held across work) so BeginStop never waits for a busy _sync.
    private readonly object _stopLock = new();
    private bool _stopping;

    public CpuOptimizer(BoosterConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        _cfg = cfg;
        Topology = QueryTopology();
    }

    public CpuTopologyInfo Topology { get; }

    /// <summary>
    /// The session is being restored: from now on no new change is journaled/applied by this instance, and a change
    /// whose apply was already in flight is reverted right after applying. Never blocks.
    /// </summary>
    public void BeginStop()
    {
        lock (_stopLock) _stopping = true;
    }

    /// <summary>True once <see cref="BeginStop"/> was called.</summary>
    public bool IsStopping
    {
        get { lock (_stopLock) return _stopping; }
    }

    /// <summary>
    /// Called right after a change was applied: if the session started restoring in the meantime, the restore may already
    /// have processed (and dropped) the entry before the change existed → revert it here and drop the entry.
    /// </summary>
    internal static void RevertIfStopping(bool stopping, IRestoreHandler handler, JournalEntry entry, IChangeJournal journal, string src)
    {
        if (!stopping) return;
        if (handler.Restore(entry))
        {
            TryRemove(journal, src, entry.Id);
            Log.Info(src, $"Sitzung wird beendet – soeben angewendete Änderung sofort zurückgesetzt: {entry.Description}");
        }
        else
        {
            Log.Warn(src, $"Sitzung wird beendet – Änderung konnte nicht sofort zurückgesetzt werden (bleibt im Journal): {entry.Description}");
        }
    }

    internal static IRestoreHandler PriorityRestorer { get; } = new ProcessPriorityRestoreHandler();
    internal static IRestoreHandler ThrottlingRestorer { get; } = new ProcessPowerThrottlingRestoreHandler();
    private static readonly IRestoreHandler ThreadRestorer = new ThreadPowerThrottlingRestoreHandler();

    // ------------------------------------------------------------------ topology

    /// <summary>Reads all CPU sets via GetSystemCpuSetInformation. Falls back to Environment.ProcessorCount.</summary>
    internal static CpuTopologyInfo QueryTopology()
    {
        try
        {
            GetSystemCpuSetInformation(null, 0, out uint needed, IntPtr.Zero, 0);
            if (needed == 0)
            {
                Log.Warn(Src, $"GetSystemCpuSetInformation lieferte keine Größe: {ErrorText(Marshal.GetLastWin32Error())}");
                return Fallback();
            }

            byte[] buf = new byte[needed];
            if (!GetSystemCpuSetInformation(buf, needed, out uint returned, IntPtr.Zero, 0))
            {
                Log.Warn(Src, $"GetSystemCpuSetInformation fehlgeschlagen: {ErrorText(Marshal.GetLastWin32Error())}");
                return Fallback();
            }

            var sets = new List<CpuSetEntry>();
            int end = (int)Math.Min(returned, (uint)buf.Length);
            int off = 0;
            // Records are variable-sized: always advance by the record's own Size field.
            while (off + 8 <= end)
            {
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off));
                int type = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(off + 4));
                if (size < 8 || off + size > end) break;

                // CpuSetInformation = 0; CpuSet layout: Id@8 Group@12 LPI@14 Core@15 LLC@16 Numa@17 Eff@18 Flags@19
                if (type == 0 && size >= 20)
                {
                    uint id = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off + 8));
                    ushort group = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 12));
                    byte lpi = buf[off + 14];
                    byte core = buf[off + 15];
                    byte llc = buf[off + 16];
                    byte eff = buf[off + 18];
                    byte flags = buf[off + 19];
                    sets.Add(new CpuSetEntry(id, (byte)Math.Min(group, (ushort)byte.MaxValue), lpi, core, llc, eff,
                        Parked: (flags & 0x1) != 0, Allocated: (flags & 0x2) != 0));
                }
                off += (int)size;
            }

            if (sets.Count == 0)
            {
                Log.Warn(Src, "Keine CPU-Sets gefunden – verwende Prozessoranzahl.");
                return Fallback();
            }

            sets.Sort((a, b) => a.Group != b.Group ? a.Group.CompareTo(b.Group) : a.LogicalProcessorIndex.CompareTo(b.LogicalProcessorIndex));
            int cores = sets.Select(s => (s.Group, s.CoreIndex)).Distinct().Count();
            IReadOnlyList<L3CacheDomain> l3 = CpuTopologyReader.Read()?.L3Domains ?? Array.Empty<L3CacheDomain>();
            var info = new CpuTopologyInfo(sets.Count, cores, sets.AsReadOnly()) { L3Domains = l3 };
            string l3Text = l3.Count > 0
                ? $"{l3.Count} L3-Cache-Domäne(n) ({string.Join(" + ", l3.Select(d => MbText(d.SizeBytes)))})"
                : $"{sets.Select(s => (s.Group, s.LastLevelCacheIndex)).Distinct().Count()} L3-Cache-Domäne(n)";
            string hybrid = sets.Select(s => s.EfficiencyClass).Distinct().Count() > 1 ? ", Hybrid (P-/E-Kerne)" : "";
            Log.Info(Src, $"CPU-Topologie: {info.LogicalProcessors} logische Prozessoren, {info.PhysicalCores} Kerne, {l3Text}{hybrid}.");
            return info;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "CPU-Topologie konnte nicht gelesen werden", ex);
            return Fallback();
        }

        static CpuTopologyInfo Fallback() =>
            new(Environment.ProcessorCount, Environment.ProcessorCount, Array.Empty<CpuSetEntry>());
    }

    // ------------------------------------------------------------------ background CPU sets (topology-aware)

    /// <summary>
    /// CPU sets for confined background processes on this PC (config: <see cref="BoosterConfig.BackgroundLogicalProcessorCount"/>,
    /// <see cref="BoosterConfig.TopologyAwareBackgroundCpuSets"/>). Null when no split is possible. Never throws.
    /// </summary>
    public BackgroundCpuSetPlan? PlanBackgroundCpuSets()
    {
        try { return SelectBackgroundCpuSets(Topology, _cfg.BackgroundLogicalProcessorCount, _cfg.TopologyAwareBackgroundCpuSets); }
        catch (Exception ex)
        {
            Log.Warn(Src, "Auswahl der Hintergrund-CPU-Sets fehlgeschlagen", ex);
            return null;
        }
    }

    /// <summary>
    /// Pure selection of the CPU sets background processes are confined to (the game's affinity is never touched):
    /// <list type="number">
    /// <item>Hybrid CPU (more than one EfficiencyClass) → all CPU sets of the lowest class (E-cores).</item>
    /// <item>Several L3 domains (each ≥ 2 logical processors) with different, known sizes (dual-CCD X3D) → the domain with
    /// the smallest L3, so the game keeps the large-cache (3D V-Cache) CCD.</item>
    /// <item>Several equal (or size-unknown) L3 domains (multi-CCD) → the last domain.</item>
    /// <item>Otherwise (one homogeneous domain, or <paramref name="topologyAware"/> false) → the last
    /// <paramref name="homogeneousCount"/> logical processors (clamped to 1 … all − 1).</item>
    /// </list>
    /// The result never contains every CPU set of the system. Null with fewer than two CPU sets.
    /// </summary>
    public static BackgroundCpuSetPlan? SelectBackgroundCpuSets(CpuTopologyInfo topology, int homogeneousCount, bool topologyAware)
    {
        if (topology?.CpuSets is not { Count: >= 2 } sets) return null;
        var ordered = sets.OrderBy(s => s.Group).ThenBy(s => s.LogicalProcessorIndex).ToList();

        if (topologyAware)
        {
            var classes = ordered.Select(s => s.EfficiencyClass).Distinct().ToList();
            if (classes.Count > 1)
            {
                byte min = classes.Min();
                var e = ordered.Where(s => s.EfficiencyClass == min).ToList();
                if (e.Count > 0 && e.Count < ordered.Count)
                    return new BackgroundCpuSetPlan(BackgroundCpuSetStrategy.EfficiencyCores, Ids(e),
                        $"die Effizienzkerne (E-Kerne, {e.Count} logische Prozessoren) – die P-Kerne bleiben dem Spiel");
            }

            var domains = GroupByL3(ordered, topology.L3Domains);
            if (domains.Count > 1 && domains.All(d => d.Sets.Count >= 2))
            {
                bool sizesKnown = domains.All(d => d.SizeBytes > 0);
                if (sizesKnown && domains.Select(d => d.SizeBytes).Distinct().Count() > 1)
                {
                    long smallest = domains.Min(d => d.SizeBytes), largest = domains.Max(d => d.SizeBytes);
                    var pick = domains.Last(d => d.SizeBytes == smallest);
                    return new BackgroundCpuSetPlan(BackgroundCpuSetStrategy.SmallerL3Domain, Ids(pick.Sets),
                        $"die L3-Domäne mit dem kleineren Cache ({MbText(smallest)}, {pick.Sets.Count} logische Prozessoren) – " +
                        $"die Domäne mit {MbText(largest)} L3 (3D V-Cache) bleibt dem Spiel");
                }
                var last = domains[^1];
                return new BackgroundCpuSetPlan(BackgroundCpuSetStrategy.LastL3Domain, Ids(last.Sets),
                    $"die letzte von {domains.Count} L3-Domänen (CCD, {last.Sets.Count} logische Prozessoren)");
            }
        }

        int n = Math.Clamp(homogeneousCount, 1, ordered.Count - 1);
        return new BackgroundCpuSetPlan(BackgroundCpuSetStrategy.LastLogicalProcessors, Ids(ordered.Skip(ordered.Count - n)),
            n == 1 ? "den letzten logischen Prozessor" : $"die letzten {n} logischen Prozessoren");

        static uint[] Ids(IEnumerable<CpuSetEntry> s) => s.Select(x => x.Id).ToArray();
    }

    /// <summary>
    /// CPU sets grouped by L3 domain, ordered by their first logical processor. Uses the measured L3 domains (with sizes)
    /// when every CPU set lies in one of them, else <see cref="CpuSetEntry.LastLevelCacheIndex"/> (size 0 = unknown).
    /// </summary>
    private static List<(long SizeBytes, List<CpuSetEntry> Sets)> GroupByL3(List<CpuSetEntry> ordered, IReadOnlyList<L3CacheDomain>? l3)
    {
        if (l3 is { Count: > 0 })
        {
            var byDomain = new Dictionary<int, List<CpuSetEntry>>();
            var order = new List<int>();
            bool allMatched = true;
            foreach (var s in ordered)
            {
                var d = l3.FirstOrDefault(x => x.Contains(s.Group, s.LogicalProcessorIndex));
                if (d is null) { allMatched = false; break; }
                if (!byDomain.TryGetValue(d.Index, out var list))
                {
                    byDomain[d.Index] = list = new List<CpuSetEntry>();
                    order.Add(d.Index);
                }
                list.Add(s);
            }
            if (allMatched)
                return order.Select(i => (l3.First(x => x.Index == i).SizeBytes, byDomain[i])).ToList();
        }
        return ordered.GroupBy(s => (s.Group, s.LastLevelCacheIndex))
                      .Select(g => (0L, g.ToList()))
                      .ToList();
    }

    private static string MbText(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.GetCultureInfo("de-DE")) + " MB";

    // ------------------------------------------------------------------ game

    /// <summary>
    /// Applies priority class and High-QoS to the game process and all its threads. Returns false if any step failed
    /// (failures are logged; remaining steps still run).
    /// </summary>
    public bool ApplyToGame(GameProcessInfo game, IChangeJournal journal)
    {
        if (game is null || journal is null)
        {
            Log.Error(Src, "ApplyToGame ohne Spiel oder Journal aufgerufen.");
            return false;
        }

        try
        {
            lock (_sync)
            {
                if (IsStopping)
                {
                    Log.Info(Src, "Sitzung wird beendet – keine CPU-Optimierung mehr.");
                    return false;
                }
                if (IsStrictNeverTouch(game.Name))
                {
                    Log.Warn(Src, $"„{game.Name}“ steht auf der Ausschlussliste – keine CPU-Optimierung.");
                    return false;
                }

                long start = game.StartTime != 0 ? game.StartTime : ProcessIdentity.GetStartTime(game.Pid);
                if (start == 0 || !ProcessIdentity.IsSameProcess(game.Pid, start))
                {
                    Log.Warn(Src, $"Spielprozess {game.Name} ({game.Pid}) ist nicht (mehr) abfragbar – CPU-Optimierung übersprungen.");
                    return false;
                }
                // Same check the restore side applies to the journaled entries – never change what restore would refuse.
                string? targetReason = CheckRestoreTarget(game.Pid);
                if (targetReason is not null)
                {
                    Log.Warn(Src, $"Spielprozess {game.Name} ({game.Pid}) wird nicht verändert: {targetReason}.");
                    return false;
                }

                // New session/game: reset thread tagging state.
                _seenThreads.Clear();
                _gamePid = game.Pid;
                _gameStartTime = start;
                _journal = journal;
                _threadEntry = null;
                _threadTaggingEnabled = false;

                bool ok = true;
                using (SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, game.Pid))
                {
                    if (h.IsInvalid)
                    {
                        Log.Warn(Src, $"Spielprozess {game.Name} ({game.Pid}) konnte nicht geöffnet werden " +
                                      $"({ErrorText(Marshal.GetLastWin32Error())}) – Priorität/QoS übersprungen.");
                        ok = false;
                    }
                    else
                    {
                        ok &= ApplyPriority(h, game, start, journal, null);
                        if (_cfg.SetGameHighQos)
                            ok &= ApplyProcessHighQos(h, game, start, journal, null);
                    }
                }

                if (_cfg.SetGameHighQos)
                {
                    _threadTaggingEnabled = true;
                    var (tagged, failed) = TagNewThreadsLocked();
                    if (tagged == 0 && failed > 0) ok = false;
                }
                return ok;
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"CPU-Optimierung für {game.Name} ({game.Pid}) fehlgeschlagen", ex);
            return false;
        }
    }

    /// <summary>Tags game threads that were not seen before with High-QoS. Returns the number of newly tagged threads.</summary>
    public int RefreshGameThreads(GameProcessInfo game)
    {
        if (game is null) return 0;
        try
        {
            lock (_sync)
            {
                if (IsStopping) return 0;
                if (!_threadTaggingEnabled || game.Pid != _gamePid ||
                    (game.StartTime != 0 && game.StartTime != _gameStartTime))
                    return 0;
                return TagNewThreadsLocked().Tagged;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Aktualisierung der Spiel-Threads fehlgeschlagen", ex);
            return 0;
        }
    }

    // ------------------------------------------------------------------ single actions (Adaptive Core Engine)

    /// <summary>
    /// Raises the game's priority class to the configured level (never Realtime). Returns false on failure; the ids of
    /// the journal entries created (none when the priority already was high enough) are returned for an exact revert.
    /// </summary>
    public bool ApplyGamePriority(GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        var created = new List<string>();
        entryIds = created;
        if (game is null || journal is null) return false;
        try
        {
            lock (_sync)
            {
                if (!CheckGame(game, out long start)) return false;
                using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, game.Pid);
                if (h.IsInvalid)
                {
                    Log.Warn(Src, $"Spielprozess {game.Name} ({game.Pid}) konnte nicht geöffnet werden: {ErrorText(Marshal.GetLastWin32Error())}");
                    return false;
                }
                return ApplyPriority(h, game, start, journal, created);
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"Priorität für {game.Name} ({game.Pid}) konnte nicht gesetzt werden", ex);
            return false;
        }
    }

    /// <summary>
    /// High-QoS (power throttling off) for the game process and all of its threads; new threads are tagged by
    /// <see cref="RefreshGameThreads"/> until <see cref="StopGameThreadTagging"/>. Returns the created journal entry ids.
    /// </summary>
    public bool ApplyGameQos(GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        var created = new List<string>();
        entryIds = created;
        if (game is null || journal is null) return false;
        try
        {
            lock (_sync)
            {
                if (!CheckGame(game, out long start)) return false;

                _seenThreads.Clear();
                _gamePid = game.Pid;
                _gameStartTime = start;
                _journal = journal;
                _threadEntry = null;
                _threadTaggingEnabled = false;

                bool ok;
                using (SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, game.Pid))
                {
                    if (h.IsInvalid)
                    {
                        Log.Warn(Src, $"Spielprozess {game.Name} ({game.Pid}) konnte nicht geöffnet werden: {ErrorText(Marshal.GetLastWin32Error())}");
                        return false;
                    }
                    ok = ApplyProcessHighQos(h, game, start, journal, created);
                }

                _threadTaggingEnabled = true;
                var (tagged, failed) = TagNewThreadsLocked();
                if (_threadEntry is not null && journal.Entries.Any(e => e.Id == _threadEntry.Id))
                    created.Add(_threadEntry.Id);
                if (tagged == 0 && failed > 0) ok = false;
                return ok;
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"High-QoS für {game.Name} ({game.Pid}) fehlgeschlagen", ex);
            return false;
        }
    }

    /// <summary>
    /// Stops tagging new game threads (before the High-QoS change is reverted) and returns the id of the thread-QoS journal
    /// entry, if one exists – it may have been created after <see cref="ApplyGameQos"/> by <see cref="RefreshGameThreads"/>.
    /// </summary>
    public string? StopGameThreadTagging()
    {
        lock (_sync)
        {
            _threadTaggingEnabled = false;
            string? id = _threadEntry?.Id;
            _threadEntry = null;
            _seenThreads.Clear();
            return id;
        }
    }

    /// <summary>True when the game's priority class is below the configured target (and the target is above Normal).</summary>
    public bool NeedsGamePriority(GameProcessInfo game)
    {
        try
        {
            uint desired = MapGamePriority(_cfg.GamePriority);
            if (game is null || desired == NORMAL_PRIORITY_CLASS) return false;
            using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, game.Pid);
            if (h.IsInvalid) return false;
            uint current = GetPriorityClass(h);
            return current != 0 && Rank(current) < Rank(desired);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Priorität des Spiels nicht prüfbar: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// True when High-QoS is configured and the game process does not have it explicitly yet.
    /// <paramref name="ecoQosActive"/> is true when the process is currently EcoQoS-throttled.
    /// </summary>
    public bool NeedsGameQos(GameProcessInfo game, out bool ecoQosActive)
    {
        ecoQosActive = false;
        try
        {
            if (game is null || !_cfg.SetGameHighQos) return false;
            using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, game.Pid);
            if (h.IsInvalid) return false;
            if (!TryGetProcessThrottling(h, out uint control, out uint state, out _)) return false;
            bool explicitHigh = (control & POWER_THROTTLING_EXECUTION_SPEED) != 0 && (state & POWER_THROTTLING_EXECUTION_SPEED) == 0;
            ecoQosActive = (control & POWER_THROTTLING_EXECUTION_SPEED) != 0 && (state & POWER_THROTTLING_EXECUTION_SPEED) != 0;
            return !explicitHigh;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "QoS-Status des Spiels nicht prüfbar: " + ex.Message);
            return false;
        }
    }

    /// <summary>Common checks for the single actions. Caller holds _sync.</summary>
    private bool CheckGame(GameProcessInfo game, out long start)
    {
        start = 0;
        if (IsStopping)
        {
            Log.Info(Src, "Sitzung wird beendet – keine CPU-Optimierung mehr.");
            return false;
        }
        if (IsStrictNeverTouch(game.Name))
        {
            Log.Warn(Src, $"„{game.Name}“ steht auf der Ausschlussliste – keine CPU-Optimierung.");
            return false;
        }
        start = game.StartTime != 0 ? game.StartTime : ProcessIdentity.GetStartTime(game.Pid);
        if (start == 0 || !ProcessIdentity.IsSameProcess(game.Pid, start))
        {
            Log.Warn(Src, $"Spielprozess {game.Name} ({game.Pid}) ist nicht (mehr) abfragbar – übersprungen.");
            return false;
        }
        // Same check the restore side applies to the journaled entry – never change what restore would refuse to revert.
        string? reason = CheckRestoreTarget(game.Pid);
        if (reason is not null)
        {
            Log.Warn(Src, $"Spielprozess {game.Name} ({game.Pid}) wird nicht verändert: {reason}.");
            return false;
        }
        return true;
    }

    /// <summary>Config never-touch list plus the compiled one (config.json can only add names, never remove them).</summary>
    private bool IsStrictNeverTouch(string name) =>
        _cfg.NeverTouchProcesses.Any(n => string.Equals(n, BoosterConfig.StripExe(name ?? ""), StringComparison.OrdinalIgnoreCase))
        || RestoreGuards.IsBuiltInNeverTouch(name);

    private static uint MapGamePriority(string? setting) => setting switch
    {
        "Normal" => NORMAL_PRIORITY_CLASS,
        "High" => HIGH_PRIORITY_CLASS,
        _ => ABOVE_NORMAL_PRIORITY_CLASS // "AboveNormal" and anything unexpected; Realtime is never used
    };

    private bool ApplyPriority(SafeKernelHandle h, GameProcessInfo game, long start, IChangeJournal journal, List<string>? created)
    {
        uint desired = MapGamePriority(_cfg.GamePriority);
        uint current = GetPriorityClass(h);
        if (current == 0)
        {
            Log.Warn(Src, $"Priorität von {game.Name} nicht lesbar: {ErrorText(Marshal.GetLastWin32Error())}");
            return false;
        }
        if (Rank(current) >= Rank(desired))
        {
            Log.Info(Src, $"Priorität von {game.Name} ist bereits „{PriorityName(current)}“ – unverändert.");
            return true;
        }

        if (IsStopping) return false;
        JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.ProcessPriority,
            $"Priorität {game.Name} ({game.Pid}): {PriorityName(current)} → {PriorityName(desired)}",
            new Dictionary<string, string>
            {
                ["pid"] = Inv(game.Pid),
                ["startTime"] = Inv(start),
                ["originalPriorityClass"] = Inv(current)
            });
        if (entry is null) return false; // not durably journaled → priority stays unchanged

        if (!SetPriorityClass(h, desired))
        {
            int err = Marshal.GetLastWin32Error();
            TryRemove(journal, Src, entry.Id);
            Log.Warn(Src, $"Priorität von {game.Name} konnte nicht gesetzt werden: {ErrorText(err)}");
            return false;
        }
        created?.Add(entry.Id);
        Log.Info(Src, $"Priorität von {game.Name} ({game.Pid}): {PriorityName(current)} → {PriorityName(desired)}.");
        RevertIfStopping(IsStopping, PriorityRestorer, entry, journal, Src);
        return true;
    }

    private bool ApplyProcessHighQos(SafeKernelHandle h, GameProcessInfo game, long start, IChangeJournal journal, List<string>? created)
    {
        // Read the real original state so restore puts back exactly what the process had (incl. bits we don't touch,
        // e.g. IGNORE_TIMER_RESOLUTION). If it cannot be read, skip rather than wipe an unknown state on restore.
        if (!TryGetProcessThrottling(h, out uint origControl, out uint origState, out int qErr))
        {
            Log.Warn(Src, $"Energiedrosselungs-Status von {game.Name} nicht lesbar ({ErrorText(qErr)}) – High-QoS übersprungen.");
            return false;
        }
        if ((origControl & POWER_THROTTLING_EXECUTION_SPEED) != 0 && (origState & POWER_THROTTLING_EXECUTION_SPEED) == 0)
        {
            Log.Info(Src, $"High-QoS für {game.Name} ist bereits gesetzt – unverändert.");
            return true;
        }

        uint newControl = origControl | POWER_THROTTLING_EXECUTION_SPEED;
        uint newState = origState & ~POWER_THROTTLING_EXECUTION_SPEED;

        if (IsStopping) return false;
        JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.ProcessPowerThrottling,
            $"High-QoS (keine Energiedrosselung) für {game.Name} ({game.Pid})",
            new Dictionary<string, string>
            {
                ["pid"] = Inv(game.Pid),
                ["startTime"] = Inv(start),
                ["originalControlMask"] = Inv(origControl),
                ["originalStateMask"] = Inv(origState)
            });
        if (entry is null) return false; // not durably journaled → QoS stays unchanged

        if (!SetProcessThrottling(h, newControl, newState))
        {
            int err = Marshal.GetLastWin32Error();
            TryRemove(journal, Src, entry.Id);
            Log.Warn(Src, $"High-QoS für {game.Name} konnte nicht gesetzt werden: {ErrorText(err)}");
            return false;
        }
        created?.Add(entry.Id);
        Log.Info(Src, $"High-QoS für Prozess {game.Name} ({game.Pid}) aktiviert (vorher Control 0x{origControl:X}, State 0x{origState:X}).");
        RevertIfStopping(IsStopping, ThrottlingRestorer, entry, journal, Src);
        return true;
    }

    /// <summary>Tags all not yet seen game threads. Caller holds _sync.</summary>
    private (int Tagged, int Failed) TagNewThreadsLocked()
    {
        if (!_threadTaggingEnabled || _journal is null) return (0, 0);
        if (IsStopping)
        {
            _threadTaggingEnabled = false;
            return (0, 0);
        }
        if (!ProcessIdentity.IsSameProcess(_gamePid, _gameStartTime))
        {
            _threadTaggingEnabled = false;
            return (0, 0);
        }

        // Entry restored by the coordinator in the meantime → this boost is over, stop tagging.
        if (_threadEntry is not null && _journal.Entries.All(e => e.Id != _threadEntry.Id))
        {
            _threadTaggingEnabled = false;
            return (0, 0);
        }

        List<int>? tids = GetThreadIds(_gamePid, out int snapErr);
        if (tids is null)
        {
            Log.Warn(Src, $"Threads des Spiels konnten nicht aufgelistet werden: {ErrorText(snapErr)}");
            return (0, 0);
        }

        var fresh = tids.Where(t => !_seenThreads.Contains(t)).ToList();
        if (fresh.Count == 0) return (0, 0);

        bool recordedNow = false;
        if (_threadEntry is null)
        {
            JournalEntry? e = TryRecord(_journal, Src, ChangeKinds.ThreadPowerThrottling,
                $"High-QoS für alle Threads von Prozess {_gamePid}",
                new Dictionary<string, string>
                {
                    ["pid"] = Inv(_gamePid),
                    ["startTime"] = Inv(_gameStartTime)
                });
            if (e is null) return (0, fresh.Count); // not durably journaled → threads stay untouched (retried next refresh)
            _threadEntry = e;
            recordedNow = true;
        }

        int tagged = 0, failed = 0, lastErr = 0;
        foreach (int tid in fresh)
        {
            _seenThreads.Add(tid); // attempted once; failures (exited/protected threads) are not retried
            using SafeKernelHandle th = OpenThread(THREAD_SET_INFORMATION, false, tid);
            if (th.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != ERROR_INVALID_PARAMETER) { failed++; lastErr = err; } // 87 = thread already exited
                continue;
            }
            if (SetThreadThrottling(th, POWER_THROTTLING_EXECUTION_SPEED, 0)) tagged++;
            else { failed++; lastErr = Marshal.GetLastWin32Error(); }
        }

        if (recordedNow && tagged == 0)
        {
            TryRemove(_journal, Src, _threadEntry!.Id);
            _threadEntry = null;
        }
        else if (tagged > 0 && IsStopping)
        {
            // Restore may have reset the threads before these were tagged → reset them (all threads) again now.
            RevertIfStopping(true, ThreadRestorer, _threadEntry!, _journal, Src);
            _threadTaggingEnabled = false;
        }

        if (tagged > 0)
            Log.Info(Src, $"High-QoS für {tagged} Spiel-Thread(s) gesetzt{(failed > 0 ? $", {failed} fehlgeschlagen" : "")}.");
        else if (failed > 0)
            Log.Warn(Src, $"High-QoS für Spiel-Threads fehlgeschlagen ({failed}×): {ErrorText(lastErr)}");
        return (tagged, failed);
    }

    // ------------------------------------------------------------------ restore

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() => new IRestoreHandler[]
    {
        new ProcessPriorityRestoreHandler(),
        new ProcessPowerThrottlingRestoreHandler(),
        new ThreadPowerThrottlingRestoreHandler()
    };

    /// <summary>Parses pid/startTime and checks the process is still the same instance.</summary>
    private static bool TryGetLiveProcess(JournalEntry entry, out int pid, out long startTime, out bool gone)
    {
        gone = false;
        startTime = 0;
        if (!TryGetInt(entry, "pid", out pid) || !TryGetLong(entry, "startTime", out startTime))
        {
            Log.Error(Src, $"Journal-Eintrag {entry.Id} ({entry.Kind}) ohne gültige pid/startTime – verworfen.");
            gone = true;
            return false;
        }
        if (!ProcessIdentity.IsSameProcess(pid, startTime))
        {
            gone = true;
            return false;
        }
        // Journal replay guard (the journal is user-writable): only a process this app could have changed – a user process
        // of our own session that is not on the compiled never-touch list. Anything else is dropped without action.
        string? reason = CheckRestoreTarget(pid);
        if (reason is not null)
        {
            if (ProcessIdentity.IsSameProcess(pid, startTime))
                Log.Warn(Src, $"Journal-Eintrag {entry.Id} ({entry.Kind}, Prozess {pid}) abgelehnt: {reason} – verworfen, nichts geändert.");
            gone = true;
            return false;
        }
        return true;
    }

    private sealed class ProcessPriorityRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.ProcessPriority;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!TryGetLiveProcess(entry, out int pid, out long start, out bool gone)) return gone;
                if (!TryGetUInt(entry, "originalPriorityClass", out uint original))
                {
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id}: ungültige ursprüngliche Priorität – verworfen.");
                    return true;
                }

                using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
                if (h.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Priorität von Prozess {pid} nicht wiederherstellbar (Öffnen): {ErrorText(err)}");
                    return false;
                }

                uint current = GetPriorityClass(h);
                if (current == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Priorität von Prozess {pid} nicht lesbar: {ErrorText(err)} – erneuter Versuch später.");
                    return false;
                }

                // Journal replay guard: never Realtime/High, never a raise that does not undo our own Below-normal demotion.
                switch (RestoreGuards.DecidePriorityRestore(original, current, out string reason))
                {
                    case RestoreGuards.PriorityAction.Reject:
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Priorität, Prozess {pid}) abgelehnt: {reason} – verworfen, nichts geändert.");
                        return true;
                    case RestoreGuards.PriorityAction.None:
                        return true;
                }

                if (!SetPriorityClass(h, original))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Priorität von Prozess {pid} nicht wiederherstellbar: {ErrorText(err)}");
                    return false;
                }
                Log.Info(Src, $"Priorität von Prozess {pid} wiederhergestellt: {PriorityName(original)}.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung der Prozesspriorität fehlgeschlagen", ex);
                return false;
            }
        }
    }

    private sealed class ProcessPowerThrottlingRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.ProcessPowerThrottling;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!TryGetLiveProcess(entry, out int pid, out long start, out bool gone)) return gone;
                // Original masks as stored (0/0 = system managed, the documented default).
                uint origControl = TryGetUInt(entry, "originalControlMask", out uint c) ? c : 0;
                uint origState = TryGetUInt(entry, "originalStateMask", out uint s) ? s : 0;

                using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
                if (h.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Energiedrosselung von Prozess {pid} nicht wiederherstellbar (Öffnen): {ErrorText(err)}");
                    return false;
                }

                // Apply only ever happened after reading the current state, so it is readable whenever our change exists.
                if (!TryGetProcessThrottling(h, out uint curControl, out uint curState, out int qErr))
                {
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Energiedrosselung, Prozess {pid}) abgelehnt: aktueller Zustand nicht lesbar " +
                                  $"({ErrorText(qErr)}) – verworfen, nichts geändert.");
                    return true;
                }

                // Journal replay guard: documented bits only, our change must be in place, only the EXECUTION_SPEED bit
                // is put back (all other bits stay as they are now).
                switch (RestoreGuards.DecideThrottlingRestore(origControl, origState, curControl, curState,
                            out uint control, out uint state, out string reason))
                {
                    case RestoreGuards.ThrottlingAction.Reject:
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Energiedrosselung, Prozess {pid}) abgelehnt: {reason} – verworfen, nichts geändert.");
                        return true;
                    case RestoreGuards.ThrottlingAction.None:
                        return true;
                }
                if (!SetProcessThrottling(h, control, state))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Energiedrosselung von Prozess {pid} nicht wiederherstellbar: {ErrorText(err)}");
                    return false;
                }
                Log.Info(Src, control == 0
                    ? $"Energiedrosselung von Prozess {pid} wieder systemverwaltet."
                    : $"Energiedrosselung von Prozess {pid} wiederhergestellt (Control 0x{control:X}, State 0x{state:X}).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung der Prozess-Energiedrosselung fehlgeschlagen", ex);
                return false;
            }
        }
    }

    private sealed class ThreadPowerThrottlingRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.ThreadPowerThrottling;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!TryGetLiveProcess(entry, out int pid, out long start, out bool gone)) return gone;

                List<int>? tids = GetThreadIds(pid, out int snapErr);
                if (tids is null)
                {
                    Log.Warn(Src, $"Threads von Prozess {pid} nicht auflistbar: {ErrorText(snapErr)}");
                    return !ProcessIdentity.IsSameProcess(pid, start);
                }

                int reset = 0, failed = 0, lastErr = 0;
                foreach (int tid in tids)
                {
                    using SafeKernelHandle th = OpenThread(THREAD_SET_INFORMATION, false, tid);
                    if (th.IsInvalid)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != ERROR_INVALID_PARAMETER) { failed++; lastErr = err; } // 87 = thread exited meanwhile
                        continue;
                    }
                    // 0/0 = system-managed throttling for the thread.
                    if (SetThreadThrottling(th, 0, 0)) reset++;
                    else { failed++; lastErr = Marshal.GetLastWin32Error(); }
                }

                if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                if (reset == 0 && failed > 0)
                {
                    Log.Warn(Src, $"Thread-Energiedrosselung von Prozess {pid} nicht wiederherstellbar: {ErrorText(lastErr)}");
                    return false;
                }
                if (failed > 0)
                    Log.Warn(Src, $"Thread-Energiedrosselung von Prozess {pid}: {reset} zurückgesetzt, {failed} fehlgeschlagen ({ErrorText(lastErr)}).");
                else
                    Log.Info(Src, $"Thread-Energiedrosselung von Prozess {pid} zurückgesetzt ({reset} Threads).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung der Thread-Energiedrosselung fehlgeschlagen", ex);
                return false;
            }
        }
    }
}
