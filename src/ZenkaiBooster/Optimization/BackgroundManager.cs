using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Optimization;

/// <summary>
/// Background load reduction during a boost: pauses configured services, optionally closes OneDrive (opt-in), and – for
/// the Adaptive Core Engine – EcoQoS + one-step lower priority (<see cref="BoosterConfig.DeprioritizeBackgroundProcesses"/>),
/// lower memory priority (<see cref="BoosterConfig.LowerBackgroundMemoryPriority"/>) or CPU-set confinement
/// (<see cref="BoosterConfig.UseCpuSetsForBackground"/>) of <b>measured</b> contender processes. The contender monitor
/// (<see cref="StartContenderMonitoring"/>, <see cref="GetContenders"/>) measures CPU, working set, I/O and – on demand –
/// GPU per process. There is no blind deprioritization: processes are only changed as part of an A/B/A experiment, never
/// the foreground program, never anything on the never-touch list, and no application is ever closed (OneDrive only with
/// explicit opt-in). Every change is journaled write-ahead and restored exactly.
/// </summary>
public sealed class BackgroundManager
{
    private const string Src = "Background";
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OneDriveTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MinCpuSampleInterval = TimeSpan.FromSeconds(5);
    private const int MaxConfiguredContenders = 8;

    private readonly BoosterConfig _cfg;
    private readonly CpuOptimizer _cpu;
    private readonly object _sync = new();

    private bool _oneDriveHandled;

    /// <summary>Previous CPU-time sample per configured background process (pid + creation time; guarded by _sync).</summary>
    private readonly Dictionary<(int Pid, long StartTime), (long CpuTime100ns, long TickMs)> _cpuSamples = new();

    public BackgroundManager(BoosterConfig cfg, CpuOptimizer cpu)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(cpu);
        _cfg = cfg;
        _cpu = cpu;
        _monitor = new ContenderMonitor(cfg);
    }

    private readonly ContenderMonitor _monitor;

    /// <summary>Contender actions by caller-chosen action id → journal + created entry ids (guarded by _actionsLock).</summary>
    private readonly Dictionary<string, (IChangeJournal Journal, List<string> EntryIds)> _actions = new(StringComparer.Ordinal);
    private readonly object _actionsLock = new();

    // Stop flag: own tiny lock (never held across work) so BeginStop never waits for a busy _sync.
    private readonly object _stopLock = new();
    private bool _stopping;

    /// <summary>
    /// The session is being restored: from now on this instance journals/applies no new change (checked before every
    /// Record), and a change whose apply was already in flight is reverted right after applying. Never blocks.
    /// </summary>
    public void BeginStop()
    {
        lock (_stopLock) _stopping = true;
        StopContenderMonitoring();
    }

    /// <summary>True once <see cref="BeginStop"/> was called.</summary>
    public bool IsStopping
    {
        get { lock (_stopLock) return _stopping; }
    }

    // ================================================================== services

    /// <summary>
    /// The services a session may actually pause with this configuration: the configured
    /// <see cref="BoosterConfig.ServicesToPause"/> narrowed to the compiled allow-list of pausable services (the shipped
    /// defaults). config.json can only remove services from that list, never add one – the restore side only ever restarts
    /// allow-listed services, so the app never stops anything it would refuse to restore. Empty when pausing is disabled.
    /// </summary>
    public static IReadOnlyList<string> GetEffectiveServicesToPause(BoosterConfig cfg)
    {
        if (cfg is null || !cfg.PauseServices || cfg.ServicesToPause is null) return Array.Empty<string>();
        var result = new List<string>();
        foreach (string configured in cfg.ServicesToPause)
        {
            if (RestoreGuards.TryGetPausableService(configured, out string canonical) &&
                !result.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                result.Add(canonical);
        }
        return result;
    }

    /// <summary>
    /// Stops the configured running services that are on the compiled allow-list (start type is never changed). Returns the
    /// number stopped.
    /// </summary>
    public int PauseServices(IChangeJournal journal)
    {
        if (journal is null || !_cfg.PauseServices) return 0;
        int stopped = 0;
        try
        {
            foreach (string configured in _cfg.ServicesToPause.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                if (!RestoreGuards.TryGetPausableService(configured, out _))
                    Log.Warn(Src, $"Dienst „{configured.Trim()}“ steht nicht auf der festen Liste anhaltbarer Dienste – wird nie angehalten.");
            }
            IReadOnlyList<string> services = GetEffectiveServicesToPause(_cfg);
            if (services.Count == 0) return 0;

            using SafeServiceHandle scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm.IsInvalid)
            {
                Log.Error(Src, $"Dienststeuerung nicht erreichbar: {ErrorText(Marshal.GetLastWin32Error())}");
                return 0;
            }

            foreach (string name in services)
            {
                if (IsStopping)
                {
                    Log.Info(Src, "Sitzung wird beendet – keine weiteren Dienste werden angehalten.");
                    break;
                }
                try
                {
                    if (StopOneService(scm, name, journal)) stopped++;
                }
                catch (Exception ex)
                {
                    Log.Warn(Src, $"Dienst {name}: Fehler beim Anhalten", ex);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Dienste konnten nicht angehalten werden", ex);
        }

        Log.Info(Src, $"{stopped} Dienst(e) für die Sitzung angehalten.");
        return stopped;
    }

    private static bool StopOneService(SafeServiceHandle scm, string name, IChangeJournal journal)
    {
        // Defence in depth: never stop a service the restore side would refuse to start again.
        if (!RestoreGuards.TryGetPausableService(name, out name)) return false;
        using SafeServiceHandle svc = OpenService(scm, name, SERVICE_QUERY_STATUS | SERVICE_STOP | SERVICE_QUERY_CONFIG);
        if (svc.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_SERVICE_DOES_NOT_EXIST) Log.Debug(Src, $"Dienst {name} existiert nicht – übersprungen.");
            else Log.Warn(Src, $"Dienst {name} kann nicht geöffnet werden (geschützt?): {ErrorText(err)} – übersprungen.");
            return false;
        }

        if (!TryQuery(svc, out SERVICE_STATUS_PROCESS st, out int qErr))
        {
            Log.Warn(Src, $"Status von Dienst {name} nicht lesbar: {ErrorText(qErr)}");
            return false;
        }
        if (st.dwCurrentState != SERVICE_RUNNING)
        {
            Log.Debug(Src, $"Dienst {name} läuft nicht (Status {st.dwCurrentState}) – übersprungen.");
            return false;
        }
        if ((st.dwControlsAccepted & SERVICE_ACCEPT_STOP) == 0)
        {
            Log.Info(Src, $"Dienst {name} akzeptiert derzeit kein Anhalten – übersprungen.");
            return false;
        }

        // A running service whose start type is Disabled could never be started again on restore (we never change the
        // start type) → skip it. Unknown start type → fail safe, skip as well.
        uint? startType = GetServiceStartType(svc, out int cfgErr);
        if (startType is null)
        {
            Log.Warn(Src, $"Starttyp von Dienst {name} nicht lesbar: {ErrorText(cfgErr)} – übersprungen.");
            return false;
        }
        if (startType == SERVICE_DISABLED)
        {
            Log.Info(Src, $"Dienst {name} läuft, ist aber deaktiviert und könnte danach nicht wieder gestartet werden – übersprungen.");
            return false;
        }

        JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.ServiceStopped, $"Dienst {name} angehalten",
            new Dictionary<string, string> { ["serviceName"] = name });
        if (entry is null) return false; // not durably journaled → service is not stopped

        if (!ControlService(svc, SERVICE_CONTROL_STOP, out _))
        {
            int err = Marshal.GetLastWin32Error();
            // The stop control was never delivered → nothing for us to restore.
            // (ERROR_SERVICE_NOT_ACTIVE: stopped on its own in the meantime.)
            TryRemove(journal, Src, entry.Id);
            if (err == ERROR_SERVICE_NOT_ACTIVE) Log.Debug(Src, $"Dienst {name} wurde inzwischen bereits beendet.");
            else Log.Warn(Src, $"Dienst {name} konnte nicht angehalten werden: {ErrorText(err)} – übersprungen.");
            return false;
        }

        // From here on the stop control WAS delivered: never drop the entry – the service may still stop later.
        // The restore handler does nothing for a service that is running anyway.
        uint final = WaitForState(svc, SERVICE_STOPPED, ServiceTimeout);
        if (final == SERVICE_STOPPED)
        {
            Log.Info(Src, $"Dienst {name} angehalten.");
            return true;
        }
        if (final == SERVICE_RUNNING)
        {
            Log.Warn(Src, $"Dienst {name} meldet nach dem Stopp-Befehl noch RUNNING – Eintrag bleibt; " +
                          "Neustart bei Wiederherstellung, falls er doch anhält.");
            return false;
        }
        // Still stop-pending (or unknown): keep the entry so the service gets started again on restore.
        Log.Warn(Src, $"Dienst {name} hält nach {ServiceTimeout.TotalSeconds:0} s noch an (Status {final}) – Neustart bei Wiederherstellung.");
        return false;
    }

    private static bool TryQuery(SafeServiceHandle svc, out SERVICE_STATUS_PROCESS st, out int error)
    {
        error = 0;
        if (QueryServiceStatusEx(svc, SC_STATUS_PROCESS_INFO, out st, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
            return true;
        error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>Polls until the service reaches <paramref name="target"/> or leaves its pending state. Returns the last state (0 if unreadable).</summary>
    private static uint WaitForState(SafeServiceHandle svc, uint target, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        uint last = 0;
        while (true)
        {
            if (!TryQuery(svc, out SERVICE_STATUS_PROCESS st, out _)) return last;
            last = st.dwCurrentState;
            if (last == target) return last;
            bool pending = last is SERVICE_START_PENDING or SERVICE_STOP_PENDING or SERVICE_CONTINUE_PENDING or SERVICE_PAUSE_PENDING;
            // A non-pending, non-target state shortly after the request may still change (SCM latency) → give it 1 s.
            if (!pending && sw.Elapsed > TimeSpan.FromSeconds(1)) return last;
            if (sw.Elapsed >= timeout) return last;
            int delay = (int)Math.Clamp(st.dwWaitHint / 10, 100u, 1000u);
            Thread.Sleep(delay);
        }
    }

    // ================================================================== processes

    /// <summary>
    /// Lowers the priority class by exactly one step (Above normal → Normal, Normal → Below normal; journaled). Returns the
    /// journal entry id, null when nothing was changed. Caller holds _sync and passes the current priority class.
    /// </summary>
    private string? TryLowerPriorityLocked(SafeKernelHandle h, int pid, long start, string name, uint current, IChangeJournal journal)
    {
        // Only Normal / Above normal are lowered, by one step: a High (or Realtime) process was set so deliberately, and
        // restoring "High" from the user-writable journal is refused by the replay guard (RestoreGuards.DecidePriorityRestore).
        if (RestoreGuards.ContenderPriorityTarget(current) is not { } target || IsStopping) return null;
        // Already lowered by us (another action, not yet reverted) → never a second step below the original.
        if (HasPendingEntry(journal, ChangeKinds.ProcessPriority, pid, start)) return null;
        JournalEntry? pe = TryRecord(journal, Src, ChangeKinds.ProcessPriority,
            $"Priorität {name} ({pid}): {PriorityName(current)} → {PriorityName(target)}",
            new Dictionary<string, string>
            {
                ["pid"] = Inv(pid),
                ["startTime"] = Inv(start),
                ["originalPriorityClass"] = Inv(current)
            });
        if (pe is null) return null; // not durably journaled → priority stays unchanged

        if (!SetPriorityClass(h, target))
        {
            int err = Marshal.GetLastWin32Error();
            TryRemove(journal, Src, pe.Id);
            Log.Warn(Src, $"{name} ({pid}): Priorität nicht änderbar: {ErrorText(err)}");
            return null;
        }
        Log.Info(Src, $"{name} ({pid}): Priorität {PriorityName(current)} → {PriorityName(target)}.");
        if (IsStopping)
        {
            CpuOptimizer.RevertIfStopping(true, CpuOptimizer.PriorityRestorer, pe, journal, Src);
            return null;
        }
        return pe.Id;
    }

    // ================================================================== measured contenders (Adaptive Core Engine)

    /// <summary>
    /// True when <paramref name="pid"/> may be throttled as a contender of the game: a live process of the user's session,
    /// not the game, not this app, not on the never-touch list (config + compiled list incl. prefix patterns) and not the
    /// process owning the current foreground window (the program the user is interacting with is never deprioritised).
    /// Returns the process name.
    /// </summary>
    /// <summary>True when <paramref name="imagePath"/> lies in the game's install root (or next to the game executable).</summary>
    internal static bool IsInsideGameInstall(string? imagePath, GameProcessInfo? game)
    {
        if (string.IsNullOrEmpty(imagePath) || game is null) return false;
        string? root = game.InstallRoot;
        if (string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(game.ImagePath)) root = Path.GetDirectoryName(game.ImagePath);
        if (string.IsNullOrEmpty(root)) return false;
        try
        {
            string full = Path.GetFullPath(imagePath);
            string dir = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public bool IsEligibleContender(int pid, GameProcessInfo game, out string name)
    {
        name = "";
        try
        {
            if (pid <= 4 || pid == Environment.ProcessId || (game is not null && pid == game.Pid)) return false;
            if (pid == GetForegroundProcessId()) return false;
            string? path = GetImagePath(pid);
            if (string.IsNullOrEmpty(path)) return false; // protected / exited → never touched
            name = BoosterConfig.StripExe(Path.GetFileName(path));
            // The compiled never-touch list applies even when config.json was edited (config can only add names).
            if (name.Length == 0 || _cfg.IsNeverTouch(name) || RestoreGuards.IsBuiltInNeverTouch(name)) return false;
            // Anything shipped with the game (web UI, crash/voice helpers, local server, whatever a future build adds) is part
            // of the game's input/render/network path – never a contender.
            if (IsInsideGameInstall(path, game)) return false;
            uint? mySession = CurrentSessionId;
            return mySession is not null && GetSessionId(pid) == mySession;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Prozess {pid} nicht prüfbar: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// CPU load of the running, eligible instances of <see cref="BoosterConfig.BackgroundProcessesToDeprioritize"/>,
    /// measured as process CPU time (GetProcessTimes) between two calls at least 5 s apart (ms CPU per second, share =
    /// % of one logical processor). Fallback contender source of the Adaptive Core Engine when no kernel scheduler window
    /// is available; the candidates it yields are still kept only on a measured FPS benefit (A/B/A). The first call for a
    /// process only takes the reference sample. Empty when neither contender action is enabled. Never throws.
    /// </summary>
    public IReadOnlyList<ContentionSample> SampleConfiguredBackgroundLoad(GameProcessInfo game)
    {
        var result = new List<ContentionSample>();
        if (!_cfg.DeprioritizeBackgroundProcesses && !_cfg.UseCpuSetsForBackground) return result;
        try
        {
            var names = _cfg.BackgroundProcessesToDeprioritize
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => BoosterConfig.StripExe(n.Trim()))
                .Where(n => !_cfg.IsNeverTouch(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 0) return result;

            Process[] all;
            try { all = Process.GetProcesses(); }
            catch (Exception ex)
            {
                Log.Debug(Src, "Prozessliste nicht lesbar: " + ex.Message);
                return result;
            }

            long now = Environment.TickCount64;
            var seen = new HashSet<(int, long)>();
            lock (_sync)
            {
                foreach (Process p in all)
                {
                    using (p)
                    {
                        int pid;
                        string processName;
                        try
                        {
                            pid = p.Id;
                            processName = p.ProcessName;
                        }
                        catch
                        {
                            continue;
                        }
                        if (!names.Contains(processName)) continue;
                        if (!IsEligibleContender(pid, game, out string name)) continue;
                        long start = ProcessIdentity.GetStartTime(pid);
                        if (start == 0 || !TryGetCpuTime(pid, out long cpu)) continue;

                        var key = (pid, start);
                        seen.Add(key);
                        if (!_cpuSamples.TryGetValue(key, out var prev))
                        {
                            _cpuSamples[key] = (cpu, now);
                            continue;
                        }
                        long elapsedMs = now - prev.TickMs;
                        if (elapsedMs < (long)MinCpuSampleInterval.TotalMilliseconds) continue; // keep the older reference
                        _cpuSamples[key] = (cpu, now);
                        double msPerSec = Math.Max(0, cpu - prev.CpuTime100ns) / 10_000.0 / (elapsedMs / 1000.0);
                        if (msPerSec < 0.05) continue;
                        result.Add(new ContentionSample(name, pid, Math.Round(msPerSec, 2), Math.Round(Math.Min(100, msPerSec / 10.0), 2)));
                    }
                }
                foreach (var stale in _cpuSamples.Keys.Where(k => !seen.Contains(k)).ToList())
                    _cpuSamples.Remove(stale);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "CPU-Last der konfigurierten Hintergrundprozesse nicht messbar", ex);
        }
        return result.OrderByDescending(s => s.StolenMsPerSec).Take(MaxConfiguredContenders).ToList();
    }

    /// <summary>Kernel + user CPU time of a process in 100-ns units.</summary>
    private static bool TryGetCpuTime(int pid, out long cpu100ns)
    {
        cpu100ns = 0;
        using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return false;
        if (!GetProcessTimes(h, out _, out _, out long kernel, out long user)) return false;
        cpu100ns = kernel + user;
        return true;
    }

    /// <summary>
    /// EcoQoS + Below normal priority for the given (measured) contender processes. Each change is journaled; the ids of
    /// the created entries are returned for an exact revert. Re-applicable after a revert (no "once per process" rule).
    /// Does nothing when <see cref="BoosterConfig.DeprioritizeBackgroundProcesses"/> is off. Returns the number of
    /// processes changed.
    /// </summary>
    public int ApplyEcoQos(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        var created = new List<string>();
        entryIds = created;
        if (pids is null || journal is null) return 0;
        if (!_cfg.DeprioritizeBackgroundProcesses)
        {
            Log.Info(Src, "Drosselung von Hintergrundprozessen ist in der Konfiguration deaktiviert – keine Änderung.");
            return 0;
        }
        int changed = 0, prioCount = 0, qosCount = 0;
        try
        {
            lock (_sync)
            {
                foreach (int pid in pids.Distinct())
                {
                    if (IsStopping) break;
                    try
                    {
                        if (!IsEligibleContender(pid, game!, out string name)) continue;
                        long start = ProcessIdentity.GetStartTime(pid);
                        if (start == 0) continue;
                        using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
                        if (h.IsInvalid)
                        {
                            Log.Debug(Src, $"{name} ({pid}) kann nicht geöffnet werden: {ErrorText(Marshal.GetLastWin32Error())}");
                            continue;
                        }
                        uint current = GetPriorityClass(h);
                        string? prio = current == 0 ? null : TryLowerPriorityLocked(h, pid, start, name, current, journal);
                        string? qos = EcoQosSupported ? TryEcoQosLocked(h, pid, start, name, journal) : null;
                        if (prio is not null) { created.Add(prio); prioCount++; }
                        if (qos is not null) { created.Add(qos); qosCount++; }
                        if (prio is not null || qos is not null) changed++;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Src, $"Prozess {pid}: EcoQoS fehlgeschlagen", ex);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "EcoQoS für konkurrierende Prozesse fehlgeschlagen", ex);
        }
        if (changed > 0)
        {
            Log.Info(Src, $"{changed} konkurrierende(r) Prozess(e) gedrosselt (EcoQoS: {qosCount}, niedrigere Priorität: {prioCount})" +
                          (EcoQosSupported ? "." : " – EcoQoS ist auf diesem Windows nicht verfügbar."));
        }
        return changed;
    }

    /// <summary>
    /// True when this Windows can read a process's PROCESS_POWER_THROTTLING_STATE (GetProcessInformation, Windows 11).
    /// EcoQoS for contenders is only applied when the original state can be read and journaled, so on Windows 10 the
    /// contender experiment only lowers priority – texts use this to describe what really happens. Probed once on the
    /// own process.
    /// </summary>
    public static bool EcoQosSupported => EcoQosProbe.Value;

    private static readonly Lazy<bool> EcoQosProbe = new(() =>
    {
        try
        {
            using SafeKernelHandle self = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, Environment.ProcessId);
            if (self.IsInvalid) return false;
            bool ok = TryGetProcessThrottling(self, out _, out _, out int err);
            if (!ok) Log.Info(Src, $"Energiedrosselungs-Status nicht lesbar ({ErrorText(err)}) – EcoQoS für Hintergrundprozesse nicht verfügbar.");
            return ok;
        }
        catch
        {
            return false;
        }
    });

    /// <summary>
    /// Confines the given (measured) contender processes to the topology-selected CPU sets (default CPU sets of the
    /// process, see <see cref="ConfinementPlan"/>). Journaled; returns the number changed and the created entry ids. Does
    /// nothing when <see cref="BoosterConfig.UseCpuSetsForBackground"/> is off.
    /// </summary>
    public int ConfineProcesses(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        var created = new List<string>();
        entryIds = created;
        if (pids is null || journal is null) return 0;
        if (!_cfg.UseCpuSetsForBackground)
        {
            Log.Info(Src, "CPU-Set-Begrenzung von Hintergrundprozessen ist in der Konfiguration deaktiviert – keine Änderung.");
            return 0;
        }
        int changed = 0;
        try
        {
            lock (_sync)
            {
                uint[]? ids = GetConfinementCpuSetIds();
                if (ids is null)
                {
                    Log.Warn(Src, "CPU-Set-Begrenzung nicht möglich (zu wenige logische Prozessoren oder keine CPU-Sets).");
                    return 0;
                }
                foreach (int pid in pids.Distinct())
                {
                    if (IsStopping) break;
                    try
                    {
                        if (!IsEligibleContender(pid, game!, out string name)) continue;
                        long start = ProcessIdentity.GetStartTime(pid);
                        if (start == 0) continue;
                        string? id = TryConfineLocked(pid, start, name, ids, journal);
                        if (id is null) continue;
                        created.Add(id);
                        changed++;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Src, $"Prozess {pid}: CPU-Set-Begrenzung fehlgeschlagen", ex);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "CPU-Set-Begrenzung konkurrierender Prozesse fehlgeschlagen", ex);
        }
        if (changed > 0)
            Log.Info(Src, $"{changed} konkurrierende(r) Prozess(e) begrenzt auf {_cpu.PlanBackgroundCpuSets()?.Description ?? "wenige logische Prozessoren"}.");
        return changed;
    }

    /// <summary>Number of logical processors contender processes are confined to, 0 when confinement is not possible.</summary>
    public int ConfinementProcessorCount
    {
        get
        {
            lock (_sync) return GetConfinementCpuSetIds()?.Length ?? 0;
        }
    }

    /// <summary>
    /// EcoQoS for one background process. The real original PROCESS_POWER_THROTTLING_STATE is read first and journaled, so
    /// restore puts back exactly what the process (e.g. a browser that manages its own efficiency mode) had. Other control
    /// bits (IGNORE_TIMER_RESOLUTION …) are preserved while boosting. If the state cannot be read, EcoQoS is skipped –
    /// better no change than wiping an unknown state on restore.
    /// </summary>
    private string? TryEcoQosLocked(SafeKernelHandle h, int pid, long start, string name, IChangeJournal journal)
    {
        if (IsStopping) return null;
        if (!TryGetProcessThrottling(h, out uint origControl, out uint origState, out int qErr))
        {
            Log.Debug(Src, $"{name} ({pid}): Energiedrosselungs-Status nicht lesbar ({ErrorText(qErr)}) – EcoQoS übersprungen.");
            return null;
        }
        if ((origControl & POWER_THROTTLING_EXECUTION_SPEED) != 0 && (origState & POWER_THROTTLING_EXECUTION_SPEED) != 0)
        {
            Log.Debug(Src, $"{name} ({pid}): EcoQoS ist bereits aktiv (vom Programm selbst gesetzt) – unverändert.");
            return null;
        }

        uint newControl = origControl | POWER_THROTTLING_EXECUTION_SPEED;
        uint newState = origState | POWER_THROTTLING_EXECUTION_SPEED;

        JournalEntry? qe = TryRecord(journal, Src, ChangeKinds.ProcessPowerThrottling,
            $"EcoQoS (Effizienzmodus) für {name} ({pid})",
            new Dictionary<string, string>
            {
                ["pid"] = Inv(pid),
                ["startTime"] = Inv(start),
                ["originalControlMask"] = Inv(origControl),
                ["originalStateMask"] = Inv(origState)
            });
        if (qe is null) return null; // not durably journaled → EcoQoS not applied

        if (!SetProcessThrottling(h, newControl, newState))
        {
            int err = Marshal.GetLastWin32Error();
            TryRemove(journal, Src, qe.Id);
            Log.Warn(Src, $"{name} ({pid}): EcoQoS nicht setzbar: {ErrorText(err)}");
            return null;
        }
        Log.Info(Src, $"{name} ({pid}): EcoQoS aktiviert (vorher Control 0x{origControl:X}, State 0x{origState:X}).");
        if (IsStopping)
        {
            CpuOptimizer.RevertIfStopping(true, CpuOptimizer.ThrottlingRestorer, qe, journal, Src);
            return null;
        }
        return qe.Id;
    }

    // ================================================================== contender monitor + actions (public API)

    /// <summary>
    /// Starts the resource-friendly contender measurement for this game instance (CPU, working set + growth, I/O; GPU on
    /// demand). Adaptive interval 5–30 s; nothing runs before this call or after <see cref="StopContenderMonitoring"/> /
    /// <see cref="BeginStop"/>. Never throws.
    /// </summary>
    public void StartContenderMonitoring(GameProcessInfo game)
    {
        if (game is null || IsStopping) return;
        _monitor.Start(game);
    }

    /// <summary>Synchronous scan of the contender monitor (tests / diagnostics).</summary>
    internal void ScanContendersNow() => _monitor.ScanNow();

    /// <summary>Stops the contender measurement (also done by <see cref="BeginStop"/>). Idempotent, never throws.</summary>
    public void StopContenderMonitoring()
    {
        try { _monitor.Stop(); }
        catch (Exception ex) { Log.Warn(Src, "Hintergrund-Messung konnte nicht beendet werden", ex); }
    }

    /// <summary>
    /// Measured background processes competing for <paramref name="kind"/>, strongest first (at most
    /// <paramref name="max"/>). Only eligible processes appear (own session, not the game/app, never-touch list honoured;
    /// the foreground check is done again when an action is applied). Reads the last scan – no system calls. Empty while
    /// monitoring is off. The first <see cref="ResourceKind.Gpu"/> request enables per-process GPU sampling. Never throws.
    /// </summary>
    public IReadOnlyList<ContenderInfo> GetContenders(ResourceKind kind, int max = 8)
    {
        try { return _monitor.GetContenders(kind, max); }
        catch (Exception ex)
        {
            Log.Debug(Src, "Konkurrenzprozesse nicht lesbar: " + ex.Message);
            return Array.Empty<ContenderInfo>();
        }
    }

    /// <summary>
    /// Efficiency action for measured contenders: EcoQoS (Windows 11, original state journaled) + priority class one step
    /// lower (Above normal → Normal, Normal → Below normal; never High/Realtime). Every change is journaled write-ahead and
    /// filed under <paramref name="actionId"/> for <see cref="RevertContenderActions"/>. Requires
    /// <see cref="BoosterConfig.DeprioritizeBackgroundProcesses"/>. Returns the number of processes changed; never throws.
    /// </summary>
    public int ApplyEfficiency(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, string actionId) =>
        RunAction(nameof(ApplyEfficiency), pids, game, journal, actionId, priority: true, ecoQos: true, memory: false);

    /// <summary>
    /// Lowers the memory priority (SetProcessInformation / ProcessMemoryPriority) of measured contenders from Normal (5) to
    /// Low (2): their pages leave the standby list before the game's. Journaled under <paramref name="actionId"/>; a
    /// process that set its own memory priority is left alone. Requires
    /// <see cref="BoosterConfig.DeprioritizeBackgroundProcesses"/> and <see cref="BoosterConfig.LowerBackgroundMemoryPriority"/>.
    /// Returns the number of processes changed; never throws.
    /// </summary>
    public int LowerMemoryPriority(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, string actionId) =>
        RunAction(nameof(LowerMemoryPriority), pids, game, journal, actionId, priority: false, ecoQos: false, memory: true);

    /// <summary>
    /// For I/O-heavy contenders (see <see cref="GetContenders"/> with <see cref="ResourceKind.DiskIo"/>): priority class one
    /// step lower + memory priority Low – the documented means available for another process. (Its I/O priority itself is
    /// not changed: Windows offers no documented API to set the I/O priority of another process; the lower CPU priority
    /// makes it issue I/O less often while the game runs.) Journaled under <paramref name="actionId"/>. Returns the number
    /// of processes changed; never throws.
    /// </summary>
    public int DeprioritizeDiskHeavy(IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, string actionId) =>
        RunAction(nameof(DeprioritizeDiskHeavy), pids, game, journal, actionId, priority: true, ecoQos: false, memory: true);

    /// <summary>
    /// Reverts exactly the changes filed under <paramref name="actionId"/> (through the same restore handlers and replay
    /// guards as a full restore). Entries that cannot be restored right now stay journaled (and filed) for the session
    /// restore. Unknown ids → 0. Returns the number of reverted changes; never throws.
    /// </summary>
    public int RevertContenderActions(string actionId)
    {
        if (string.IsNullOrEmpty(actionId)) return 0;
        try
        {
            IChangeJournal journal;
            string[] ids;
            lock (_actionsLock)
            {
                if (!_actions.TryGetValue(actionId, out var action)) return 0;
                journal = action.Journal;
                ids = action.EntryIds.ToArray();
            }
            if (ids.Length == 0)
            {
                lock (_actionsLock) _actions.Remove(actionId);
                return 0;
            }

            RestoreReport report = RestoreCoordinator.RestoreEntries(journal, ContenderRestoreHandlers(), ids);
            var stillPending = new HashSet<string>(journal.Entries.Select(e => e.Id), StringComparer.Ordinal);
            lock (_actionsLock)
            {
                if (_actions.TryGetValue(actionId, out var action))
                {
                    action.EntryIds.RemoveAll(id => !stillPending.Contains(id));
                    if (action.EntryIds.Count == 0) _actions.Remove(actionId);
                }
            }
            Log.Info(Src, $"Aktion „{actionId}“ zurückgesetzt: {report.Restored} Änderung(en)" +
                          (report.Failed > 0 ? $", {report.Failed} offen (bleiben im Journal)." : "."));
            return report.Restored;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Aktion „{actionId}“ konnte nicht zurückgesetzt werden", ex);
            return 0;
        }
    }

    /// <summary>Journal entry ids currently filed under an action id (empty when unknown).</summary>
    public IReadOnlyList<string> GetActionEntryIds(string actionId)
    {
        lock (_actionsLock)
            return _actions.TryGetValue(actionId ?? "", out var a) ? a.EntryIds.ToArray() : Array.Empty<string>();
    }

    private static IEnumerable<IRestoreHandler> ContenderRestoreHandlers() => new[]
    {
        CpuOptimizer.PriorityRestorer,
        CpuOptimizer.ThrottlingRestorer,
        new ProcessDefaultCpuSetsRestoreHandler(),
        MemoryPriorityRestorer
    };

    private static readonly IRestoreHandler MemoryPriorityRestorer = new ProcessMemoryPriorityRestoreHandler();

    private int RunAction(string what, IEnumerable<int> pids, GameProcessInfo game, IChangeJournal journal, string actionId,
        bool priority, bool ecoQos, bool memory)
    {
        if (pids is null || journal is null || string.IsNullOrWhiteSpace(actionId)) return 0;
        if (!_cfg.DeprioritizeBackgroundProcesses)
        {
            Log.Info(Src, "Drosselung von Hintergrundprozessen ist in der Konfiguration deaktiviert – keine Änderung.");
            return 0;
        }
        memory &= _cfg.LowerBackgroundMemoryPriority;
        if (!priority && !ecoQos && !memory) return 0;

        var created = new List<string>();
        int changed = 0;
        try
        {
            lock (_sync)
            {
                foreach (int pid in pids.Distinct())
                {
                    if (IsStopping) break;
                    try
                    {
                        if (!IsEligibleContender(pid, game!, out string name)) continue;
                        long start = ProcessIdentity.GetStartTime(pid);
                        if (start == 0) continue;
                        using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
                        if (h.IsInvalid)
                        {
                            Log.Debug(Src, $"{name} ({pid}) kann nicht geöffnet werden: {ErrorText(Marshal.GetLastWin32Error())}");
                            continue;
                        }
                        bool any = false;
                        if (priority)
                        {
                            uint current = GetPriorityClass(h);
                            string? id = current == 0 ? null : TryLowerPriorityLocked(h, pid, start, name, current, journal);
                            if (id is not null) { created.Add(id); any = true; }
                        }
                        if (ecoQos && EcoQosSupported)
                        {
                            string? id = TryEcoQosLocked(h, pid, start, name, journal);
                            if (id is not null) { created.Add(id); any = true; }
                        }
                        if (memory)
                        {
                            string? id = TryLowerMemoryPriorityLocked(h, pid, start, name, journal);
                            if (id is not null) { created.Add(id); any = true; }
                        }
                        if (any) changed++;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Src, $"Prozess {pid}: {what} fehlgeschlagen", ex);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"{what} für konkurrierende Prozesse fehlgeschlagen", ex);
        }

        if (created.Count > 0)
        {
            lock (_actionsLock)
            {
                if (!_actions.TryGetValue(actionId, out var action))
                {
                    action = (journal, new List<string>());
                    _actions[actionId] = action;
                }
                action.EntryIds.AddRange(created);
            }
        }
        if (changed > 0) Log.Info(Src, $"{what} („{actionId}“): {changed} Prozess(e), {created.Count} Änderung(en) aufgezeichnet.");
        return changed;
    }

    /// <summary>True when the journal still holds an entry of <paramref name="kind"/> for this exact process instance.</summary>
    private static bool HasPendingEntry(IChangeJournal journal, string kind, int pid, long start)
    {
        try
        {
            string p = Inv(pid), s = Inv(start);
            return journal.Entries.Any(e => e.Kind == kind && e.Get("pid") == p && e.Get("startTime") == s);
        }
        catch
        {
            return true; // unknown → do not stack a second change
        }
    }

    /// <summary>
    /// Memory priority Normal → Low for one process (journaled write-ahead). Only from Normal: a program that chose its own
    /// memory priority is left alone. Returns the entry id, null when nothing was changed. Caller holds _sync.
    /// </summary>
    private string? TryLowerMemoryPriorityLocked(SafeKernelHandle h, int pid, long start, string name, IChangeJournal journal)
    {
        if (IsStopping) return null;
        if (!TryGetMemoryPriority(h, out uint original, out int err))
        {
            Log.Debug(Src, $"{name} ({pid}): Speicherpriorität nicht lesbar ({ErrorText(err)}) – übersprungen.");
            return null;
        }
        if (original != MEMORY_PRIORITY_NORMAL)
        {
            Log.Debug(Src, $"{name} ({pid}): Speicherpriorität ist bereits {original} – unverändert.");
            return null;
        }
        if (HasPendingEntry(journal, ChangeKinds.ProcessMemoryPriority, pid, start)) return null;

        JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.ProcessMemoryPriority,
            $"Speicherpriorität {name} ({pid}): {original} → {ContenderMemoryPriority}",
            new Dictionary<string, string>
            {
                ["pid"] = Inv(pid),
                ["startTime"] = Inv(start),
                ["originalMemoryPriority"] = Inv(original)
            });
        if (entry is null) return null; // not durably journaled → unchanged

        if (!SetMemoryPriority(h, ContenderMemoryPriority))
        {
            int setErr = Marshal.GetLastWin32Error();
            TryRemove(journal, Src, entry.Id);
            Log.Warn(Src, $"{name} ({pid}): Speicherpriorität nicht änderbar: {ErrorText(setErr)}");
            return null;
        }
        Log.Info(Src, $"{name} ({pid}): Speicherpriorität Normal → Niedrig.");
        if (IsStopping)
        {
            CpuOptimizer.RevertIfStopping(true, MemoryPriorityRestorer, entry, journal, Src);
            return null;
        }
        return entry.Id;
    }

    // ================================================================== OneDrive

    /// <summary>
    /// <see cref="BoosterConfig.CloseOneDriveDuringSession"/> (opt-in): asks OneDrive to shut down for the session via the
    /// un-elevated shell (<c>OneDrive.exe /shutdown</c>), journaled as ProcessClosed so restore relaunches it un-elevated.
    /// One attempt per session. Returns 1 when OneDrive was closed, 0 otherwise (not running, disabled, failed, or still
    /// shutting down – then the relaunch on restore stays journaled). Never throws.
    /// </summary>
    public int CloseOneDriveForSession(GameProcessInfo game, IChangeJournal journal)
    {
        if (journal is null || !_cfg.CloseOneDriveDuringSession) return 0;
        try
        {
            lock (_sync)
            {
                if (IsStopping || _oneDriveHandled) return 0;
                return CloseOneDriveLocked(journal, game);
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "OneDrive konnte nicht beendet werden", ex);
            return 0;
        }
    }

    private int CloseOneDriveLocked(IChangeJournal journal, GameProcessInfo? game)
    {
        _oneDriveHandled = true; // one attempt per session – never fight a user who restarts OneDrive
        if (_cfg.IsNeverTouch("OneDrive")) return 0;

        uint? mySession = CurrentSessionId;
        if (mySession is null) return 0;

        // Only genuine OneDrive installs are considered (per-user %LOCALAPPDATA%\Microsoft\OneDrive or Program Files);
        // a process merely *named* OneDrive elsewhere is ignored.
        var running = new List<(int Pid, long Start, string Path)>();
        Process[] procs;
        try { procs = Process.GetProcessesByName("OneDrive"); }
        catch (Exception ex) { Log.Debug(Src, $"OneDrive-Prozesse nicht lesbar: {ex.Message}"); return 0; }
        foreach (Process p in procs)
        {
            using (p)
            {
                if (game is not null && p.Id == game.Pid) continue;
                if (GetSessionId(p.Id) != mySession) continue;
                long st = ProcessIdentity.GetStartTime(p.Id);
                if (st == 0) continue;
                string? img = GetImagePath(p.Id);
                if (!UnelevatedShell.IsTrustedOneDrivePath(img))
                {
                    Log.Warn(Src, $"Prozess „OneDrive“ ({p.Id}) liegt nicht im erwarteten Installationsordner ({img ?? "Pfad unbekannt"}) – ignoriert.");
                    continue;
                }
                running.Add((p.Id, st, img!));
            }
        }
        if (running.Count == 0) return 0;

        string path = Path.GetFullPath(running[0].Path);
        if (!File.Exists(path))
        {
            Log.Warn(Src, "OneDrive-Programmdatei nicht gefunden – OneDrive wird nicht beendet.");
            return 0;
        }
        // "/shutdown" must never run with our admin token (user-writable folder, OneDrive refuses to run elevated):
        // it is sent through the un-elevated desktop shell. Without a shell OneDrive is simply left running.
        if (!UnelevatedShell.ShellAvailable)
        {
            Log.Warn(Src, "Keine Desktop-Shell aktiv – OneDrive kann nicht ohne Administratorrechte beendet werden und läuft weiter.");
            return 0;
        }
        if (IsStopping) return 0;

        JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.ProcessClosed, "OneDrive während der Sitzung beendet",
            new Dictionary<string, string> { ["imagePath"] = path, ["arguments"] = "/background" });
        if (entry is null) return 0; // not durably journaled → OneDrive keeps running

        if (!UnelevatedShell.ShellExecute(path, "/shutdown", Path.GetDirectoryName(path), out string? launchError))
        {
            // The shutdown request was provably never issued → nothing to restore.
            TryRemove(journal, Src, entry.Id);
            Log.Warn(Src, $"OneDrive konnte nicht (ohne Administratorrechte) beendet werden: {launchError} – läuft weiter.");
            return 0;
        }

        // The request was issued (asynchronously via the shell). From here on the entry is never dropped: OneDrive may
        // still exit later (e.g. after finishing a sync); the restore handler does nothing if it is running anyway.
        var sw = Stopwatch.StartNew();
        TimeSpan wait = OneDriveTimeout + OneDriveTimeout;
        while (running.Any(r => ProcessIdentity.IsSameProcess(r.Pid, r.Start)) && sw.Elapsed < wait)
            Thread.Sleep(250);

        if (running.Any(r => ProcessIdentity.IsSameProcess(r.Pid, r.Start)))
        {
            Log.Warn(Src, "OneDrive beendet sich verzögert – Neustart bei Wiederherstellung bleibt vorgemerkt.");
            return 0;
        }

        Log.Info(Src, "OneDrive für die Sitzung beendet (Neustart ohne Administratorrechte bei Wiederherstellung).");
        // A restore that ran while OneDrive was still shutting down saw it running and dropped the entry → relaunch now.
        CpuOptimizer.RevertIfStopping(IsStopping, new ProcessClosedRestoreHandler(), entry, journal, Src);
        return 1;
    }

    // ================================================================== CPU set confinement

    /// <summary>
    /// CPU set ids for confined contenders, chosen by <see cref="CpuOptimizer.SelectBackgroundCpuSets"/> (E-cores, the
    /// smaller-L3 CCD, the last CCD or the last N logical processors), null if not possible.
    /// </summary>
    private uint[]? GetConfinementCpuSetIds() => _cpu.PlanBackgroundCpuSets()?.CpuSetIds.ToArray();

    /// <summary>
    /// Where confined contender processes would go on this PC (strategy, CPU set ids, German description); null when no
    /// split is possible. For the UI and the Adaptive Core Engine. Never throws.
    /// </summary>
    public BackgroundCpuSetPlan? ConfinementPlan => _cpu.PlanBackgroundCpuSets();

    /// <summary>Sets the default CPU sets of one process (journaled). Returns the entry id, null when nothing was changed.</summary>
    private string? TryConfineLocked(int pid, long start, string name, uint[] ids, IChangeJournal journal)
    {
        if (IsStopping) return null;
        if (!ProcessIdentity.IsSameProcess(pid, start)) return null;

        using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid)
        {
            Log.Debug(Src, $"{name} ({pid}) kann für CPU-Sets nicht geöffnet werden: {ErrorText(Marshal.GetLastWin32Error())}");
            return null;
        }

        uint[]? original = ReadDefaultCpuSets(h, out int readErr);
        if (original is null)
        {
            Log.Debug(Src, $"{name} ({pid}): Standard-CPU-Sets nicht lesbar: {ErrorText(readErr)}");
            return null;
        }
        if (original.Length == ids.Length && original.OrderBy(x => x).SequenceEqual(ids.OrderBy(x => x)))
        {
            Log.Debug(Src, $"{name} ({pid}) ist bereits auf diese CPU-Sets begrenzt – unverändert.");
            return null;
        }

        JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.ProcessDefaultCpuSets,
            $"{name} ({pid}) auf CPU-Sets {string.Join(",", ids)} begrenzt",
            new Dictionary<string, string>
            {
                ["pid"] = Inv(pid),
                ["startTime"] = Inv(start),
                ["originalCpuSetIds"] = string.Join(",", original.Select(Inv))
            });
        if (entry is null) return null; // not durably journaled → CPU sets stay unchanged

        if (!SetProcessDefaultCpuSets(h, ids, (uint)ids.Length))
        {
            int err = Marshal.GetLastWin32Error();
            TryRemove(journal, Src, entry.Id);
            Log.Warn(Src, $"{name} ({pid}): CPU-Sets nicht setzbar: {ErrorText(err)}");
            return null;
        }
        Log.Info(Src, $"{name} ({pid}) auf CPU-Sets {string.Join(",", ids)} begrenzt.");
        if (IsStopping)
        {
            CpuOptimizer.RevertIfStopping(true, new ProcessDefaultCpuSetsRestoreHandler(), entry, journal, Src);
            return null;
        }
        return entry.Id;
    }

    /// <summary>Current default CPU set ids of a process (empty array = none assigned), null on failure.</summary>
    private static uint[]? ReadDefaultCpuSets(SafeKernelHandle h, out int error)
    {
        error = 0;
        if (GetProcessDefaultCpuSets(h, null, 0, out uint required))
            return Array.Empty<uint>();
        error = Marshal.GetLastWin32Error();
        if (error != ERROR_INSUFFICIENT_BUFFER || required == 0) return null;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new uint[required];
            if (GetProcessDefaultCpuSets(h, buf, (uint)buf.Length, out uint got))
            {
                error = 0;
                return buf.Take((int)Math.Min(got, (uint)buf.Length)).ToArray();
            }
            error = Marshal.GetLastWin32Error();
            if (error != ERROR_INSUFFICIENT_BUFFER || got == 0) return null;
            required = got;
        }
        return null;
    }

    // ================================================================== restore

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() => new IRestoreHandler[]
    {
        new ServiceStoppedRestoreHandler(),
        new ProcessDefaultCpuSetsRestoreHandler(),
        new ProcessClosedRestoreHandler(),
        new ProcessMemoryPriorityRestoreHandler()
    };

    private sealed class ProcessMemoryPriorityRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.ProcessMemoryPriority;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!TryGetInt(entry, "pid", out int pid) || !TryGetLong(entry, "startTime", out long start))
                {
                    Log.Error(Src, $"Journal-Eintrag {entry.Id} (Speicherpriorität) ohne gültige pid/startTime – verworfen.");
                    return true;
                }
                if (!ProcessIdentity.IsSameProcess(pid, start)) return true; // process gone → nothing to restore
                if (!TryGetUInt(entry, "originalMemoryPriority", out uint original))
                {
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id}: ungültige ursprüngliche Speicherpriorität – verworfen.");
                    return true;
                }

                // Journal replay guard (the journal is user-writable): only a process this app could have changed.
                string? targetReason = CheckRestoreTarget(pid);
                if (targetReason is not null)
                {
                    if (ProcessIdentity.IsSameProcess(pid, start))
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Speicherpriorität, Prozess {pid}) abgelehnt: {targetReason} – verworfen, nichts geändert.");
                    return true;
                }

                using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
                if (h.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Speicherpriorität von Prozess {pid} nicht wiederherstellbar (Öffnen): {ErrorText(err)}");
                    return false;
                }
                if (!TryGetMemoryPriority(h, out uint current, out int readErr))
                {
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Speicherpriorität von Prozess {pid} nicht lesbar: {ErrorText(readErr)} – erneuter Versuch später.");
                    return false;
                }

                switch (RestoreGuards.DecideMemoryPriorityRestore(original, current, out string reason))
                {
                    case RestoreGuards.MemoryPriorityAction.Reject:
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Speicherpriorität, Prozess {pid}) abgelehnt: {reason} – verworfen, nichts geändert.");
                        return true;
                    case RestoreGuards.MemoryPriorityAction.None:
                        if (reason.Length > 0) Log.Info(Src, $"Prozess {pid}: {reason}.");
                        return true;
                }

                if (!SetMemoryPriority(h, original))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Speicherpriorität von Prozess {pid} nicht wiederherstellbar: {ErrorText(err)}");
                    return false;
                }
                Log.Info(Src, $"Speicherpriorität von Prozess {pid} wiederhergestellt ({original}).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung der Speicherpriorität fehlgeschlagen", ex);
                return false;
            }
        }
    }

    private sealed class ServiceStoppedRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.ServiceStopped;

        private static bool IsServiceRunning(SafeServiceHandle scm, string name)
        {
            using SafeServiceHandle svc = OpenService(scm, name, SERVICE_QUERY_STATUS);
            return !svc.IsInvalid && TryQuery(svc, out SERVICE_STATUS_PROCESS st, out _) &&
                   st.dwCurrentState is SERVICE_RUNNING or SERVICE_START_PENDING or SERVICE_CONTINUE_PENDING;
        }

        public bool Restore(JournalEntry entry)
        {
            try
            {
                // Journal replay guard: only the compiled allow-list of pausable services is ever started (the journal is
                // user-writable, config.json too) – an entry naming any other service is dropped without action.
                string raw = entry.Get("serviceName").Trim();
                if (!RestoreGuards.TryGetPausableService(raw, out string name))
                {
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id}: Dienst „{raw}“ wird von dieser App nie angehalten – verworfen, nicht gestartet.");
                    return true;
                }

                // Stopped before the last real boot: the reboot has already put the service back under its normal start
                // type, so there is nothing of ours left to undo (Fast Startup keeps the uptime – then this never applies).
                if (RestoreGuards.PredatesBoot(entry.CreatedUtc, DateTime.UtcNow, Environment.TickCount64))
                {
                    Log.Info(Src, $"Dienst {name} wurde vor dem letzten Neustart angehalten – durch den Neustart bereits im Normalzustand.");
                    return true;
                }

                using SafeServiceHandle scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
                if (scm.IsInvalid)
                {
                    Log.Warn(Src, $"Dienststeuerung nicht erreichbar: {ErrorText(Marshal.GetLastWin32Error())}");
                    return false;
                }
                using SafeServiceHandle svc = OpenService(scm, name, SERVICE_QUERY_STATUS | SERVICE_START | SERVICE_QUERY_CONFIG);
                if (svc.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err is ERROR_SERVICE_DOES_NOT_EXIST or ERROR_SERVICE_MARKED_FOR_DELETE)
                    {
                        Log.Warn(Src, $"Dienst {name} existiert nicht mehr – nichts wiederherzustellen.");
                        return true;
                    }
                    // Without admin rights (reboot recovery before elevation): a service that runs anyway needs nothing.
                    if (err == ERROR_ACCESS_DENIED && IsServiceRunning(scm, name))
                    {
                        Log.Info(Src, $"Dienst {name} läuft bereits.");
                        return true;
                    }
                    Log.Warn(Src, $"Dienst {name} kann nicht geöffnet werden: {ErrorText(err)}");
                    return false;
                }

                if (!TryQuery(svc, out SERVICE_STATUS_PROCESS st, out int qErr))
                {
                    Log.Warn(Src, $"Status von Dienst {name} nicht lesbar: {ErrorText(qErr)}");
                    return false;
                }

                if (st.dwCurrentState is SERVICE_RUNNING or SERVICE_START_PENDING or SERVICE_CONTINUE_PENDING
                    or SERVICE_PAUSED or SERVICE_PAUSE_PENDING)
                {
                    Log.Info(Src, $"Dienst {name} läuft bereits.");
                    return true;
                }
                // The SCM only starts a service that is fully STOPPED; StartService on a STOP_PENDING service fails with
                // ERROR_SERVICE_ALREADY_RUNNING. Keep the entry (retry later) until it has really stopped.
                if (st.dwCurrentState == SERVICE_STOP_PENDING &&
                    WaitForState(svc, SERVICE_STOPPED, ServiceTimeout) != SERVICE_STOPPED)
                {
                    Log.Warn(Src, $"Dienst {name} hält noch an – Neustart wird später erneut versucht.");
                    return false;
                }

                // Never start a service whose start type is (now) Disabled – we never change start types.
                uint? startType = GetServiceStartType(svc, out int cfgErr);
                if (startType is null)
                {
                    Log.Warn(Src, $"Starttyp von Dienst {name} nicht lesbar: {ErrorText(cfgErr)} – erneuter Versuch später.");
                    return false;
                }
                if (!RestoreGuards.IsRestartableStartType(startType.Value))
                {
                    Log.Warn(Src, startType == SERVICE_DISABLED
                        ? $"Dienst {name} ist deaktiviert und wird NICHT wieder gestartet – Eintrag verworfen."
                        : $"Dienst {name} hat den unerwarteten Starttyp {startType} und wird NICHT gestartet – Eintrag verworfen.");
                    return true;
                }

                if (!StartService(svc, 0, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_SERVICE_ALREADY_RUNNING)
                    {
                        // Only a real "running" state counts as restored; STOPPED/STOP_PENDING → retry later.
                        if (TryQuery(svc, out SERVICE_STATUS_PROCESS st2, out _) &&
                            st2.dwCurrentState is SERVICE_RUNNING or SERVICE_START_PENDING or SERVICE_CONTINUE_PENDING
                                or SERVICE_PAUSED or SERVICE_PAUSE_PENDING)
                        {
                            Log.Info(Src, $"Dienst {name} läuft bereits.");
                            return true;
                        }
                        Log.Warn(Src, $"Dienst {name} konnte noch nicht gestartet werden (Status unklar/hält an) – erneuter Versuch später.");
                        return false;
                    }
                    if (err is ERROR_SERVICE_DISABLED or ERROR_SERVICE_MARKED_FOR_DELETE)
                    {
                        // Start type was changed by someone else during the session (we never touch it) – nothing we may do.
                        Log.Error(Src, $"Dienst {name} wurde während der Sitzung deaktiviert und wird NICHT wieder gestartet.");
                        return true;
                    }
                    Log.Warn(Src, $"Dienst {name} konnte nicht gestartet werden: {ErrorText(err)}");
                    return false;
                }

                uint final = WaitForState(svc, SERVICE_RUNNING, ServiceTimeout);
                if (final == SERVICE_RUNNING) Log.Info(Src, $"Dienst {name} wieder gestartet.");
                else if (final == SERVICE_STOPPED) Log.Info(Src, $"Dienst {name} gestartet und von selbst wieder beendet (bedarfsgesteuert).");
                else Log.Info(Src, $"Dienst {name} gestartet (Status {final}).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung eines Dienstes fehlgeschlagen", ex);
                return false;
            }
        }
    }

    private sealed class ProcessDefaultCpuSetsRestoreHandler : IRestoreHandler
    {
        /// <summary>Ids of all CPU sets of this machine (GetSystemCpuSetInformation), read once per process on demand.</summary>
        private static readonly Lazy<IReadOnlyCollection<uint>> SystemCpuSetIds = new(() =>
            CpuOptimizer.QueryTopology().CpuSets.Select(s => s.Id).ToHashSet());

        public string Kind => ChangeKinds.ProcessDefaultCpuSets;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                if (!TryGetInt(entry, "pid", out int pid) || !TryGetLong(entry, "startTime", out long start))
                {
                    Log.Error(Src, $"Journal-Eintrag {entry.Id} (CPU-Sets) ohne gültige pid/startTime – verworfen.");
                    return true;
                }
                if (!ProcessIdentity.IsSameProcess(pid, start)) return true;

                // Journal replay guard (the journal is user-writable): only a process this app could have confined.
                string? targetReason = CheckRestoreTarget(pid);
                if (targetReason is not null)
                {
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"Journal-Eintrag {entry.Id} (CPU-Sets, Prozess {pid}) abgelehnt: {targetReason} – verworfen, nichts geändert.");
                    return true;
                }

                using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_LIMITED_INFORMATION, false, pid);
                if (h.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"CPU-Sets von Prozess {pid} nicht wiederherstellbar (Öffnen): {ErrorText(err)}");
                    return false;
                }

                uint[]? current = ReadDefaultCpuSets(h, out int readErr);
                if (current is null)
                {
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"CPU-Sets von Prozess {pid} nicht lesbar: {ErrorText(readErr)} – erneuter Versuch später.");
                    return false;
                }

                // Only "clear" or an original made of real system CPU-set ids, and only while a confinement is in place.
                var action = RestoreGuards.DecideCpuSetRestore(entry.Get("originalCpuSetIds"), current, SystemCpuSetIds.Value,
                    out uint[] ids, out string reason);
                switch (action)
                {
                    case RestoreGuards.CpuSetAction.Reject:
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (CPU-Sets, Prozess {pid}) abgelehnt: {reason} – verworfen, nichts geändert.");
                        return true;
                    case RestoreGuards.CpuSetAction.None:
                        Log.Info(Src, $"CPU-Sets von Prozess {pid} sind bereits im ursprünglichen Zustand.");
                        return true;
                    case RestoreGuards.CpuSetAction.Clear when reason.Length > 0:
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (CPU-Sets, Prozess {pid}): {reason}.");
                        break;
                }

                // Clear → NULL/0 clears the default CPU sets (process may run on all processors again).
                bool ok = action == RestoreGuards.CpuSetAction.Clear
                    ? SetProcessDefaultCpuSets(h, null, 0)
                    : SetProcessDefaultCpuSets(h, ids, (uint)ids.Length);
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (!ProcessIdentity.IsSameProcess(pid, start)) return true;
                    Log.Warn(Src, $"CPU-Sets von Prozess {pid} nicht wiederherstellbar: {ErrorText(err)}");
                    return false;
                }
                Log.Info(Src, action == RestoreGuards.CpuSetAction.Clear
                    ? $"CPU-Set-Begrenzung von Prozess {pid} aufgehoben."
                    : $"CPU-Sets von Prozess {pid} wiederhergestellt ({string.Join(",", ids)}).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung der CPU-Sets fehlgeschlagen", ex);
                return false;
            }
        }
    }

    private sealed class ProcessClosedRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.ProcessClosed;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                string path = entry.Get("imagePath").Trim();
                // Only OneDrive is ever closed by us. Re-validate the journaled path (the journal file could have been
                // tampered with): never launch anything outside the genuine OneDrive install folders.
                if (!UnelevatedShell.IsTrustedOneDrivePath(path))
                {
                    Log.Error(Src, $"Journal-Eintrag {entry.Id}: Programmpfad „{path}“ ist kein OneDrive-Installationspfad – kein Neustart, verworfen.");
                    return true;
                }
                path = Path.GetFullPath(path);
                if (!File.Exists(path))
                {
                    Log.Warn(Src, $"Programm „{path}“ existiert nicht mehr – kein Neustart.");
                    return true;
                }
                string arguments = entry.Get("arguments").Trim();
                if (arguments.Length > 0 && !string.Equals(arguments, "/background", StringComparison.OrdinalIgnoreCase))
                    arguments = "/background";

                // Already running in our session (user restarted it) → nothing to do.
                uint? mySession = CurrentSessionId;
                Process[] procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
                bool running = false;
                foreach (Process p in procs)
                {
                    using (p)
                        running |= mySession is null || GetSessionId(p.Id) == mySession;
                }
                if (running)
                {
                    Log.Info(Src, $"{Path.GetFileName(path)} läuft bereits.");
                    return true;
                }

                // Launched by the running desktop shell → un-elevated, with the shell user's environment. Without a shell
                // (logoff, explorer crashed) nothing is started elevated: the entry stays for a later restore.
                if (!UnelevatedShell.ShellExecute(path, arguments, Path.GetDirectoryName(path), out string? error))
                {
                    Log.Warn(Src, $"{Path.GetFileName(path)} konnte nicht ohne Administratorrechte neu gestartet werden: {error} – erneuter Versuch später.");
                    return false;
                }
                Log.Info(Src, $"{Path.GetFileName(path)} wird ohne Administratorrechte neu gestartet.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Neustart eines beendeten Programms fehlgeschlagen", ex);
                return false;
            }
        }
    }
}
