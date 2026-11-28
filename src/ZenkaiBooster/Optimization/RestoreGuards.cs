using System.Globalization;
using System.IO;
using ZenkaiBooster.Core;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Optimization;

/// <summary>
/// Validation of journal entries before they are replayed. The journal lives in the user-writable
/// %LOCALAPPDATA%\47ZenkaiBooster and is replayed with administrator rights (app, watchdog, crash recovery,
/// <c>--restore-all</c>), so a non-admin process of the same user could plant entries. Every restore handler therefore
/// checks its entry against what this app can legitimately have recorded – using only constants compiled into the
/// binary (never config.json, which is equally user-writable). A rejected entry is dropped (the handler returns true,
/// logged as WARN) so it can neither trigger an elevated action nor block later restores.
/// <para>The methods here are pure (no system calls) so they can be unit-tested; the handlers supply the live state.</para>
/// </summary>
internal static class RestoreGuards
{
    // ================================================================== services

    /// <summary>
    /// The only services this app ever stops (and therefore ever restarts): the pausable services shipped as the compiled
    /// default of <see cref="BoosterConfig.ServicesToPause"/>. config.json can only narrow this list, never extend it.
    /// </summary>
    internal static IReadOnlyList<string> PausableServices { get; } = Array.AsReadOnly(
        new BoosterConfig().ServicesToPause
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray());

    /// <summary>True when <paramref name="name"/> is on the compiled allow-list; returns the canonical spelling.</summary>
    internal static bool TryGetPausableService(string? name, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(name)) return false;
        string n = name.Trim();
        foreach (string s in PausableServices)
        {
            if (string.Equals(s, n, StringComparison.OrdinalIgnoreCase))
            {
                canonical = s;
                return true;
            }
        }
        return false;
    }

    /// <summary>Safety margin for <see cref="PredatesBoot"/> (tick resolution, clock adjustments).</summary>
    internal static readonly TimeSpan BootMargin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// True when a change recorded at <paramref name="createdUtc"/> happened clearly before the last real system boot
    /// (boot = now − uptime, minus <see cref="BootMargin"/>). Used for session-only changes (stopped services) that a
    /// reboot has already undone. Fast Startup resumes the kernel and keeps the uptime, so it never counts as a boot here.
    /// </summary>
    internal static bool PredatesBoot(DateTime createdUtc, DateTime nowUtc, long uptimeMs)
    {
        if (uptimeMs <= 0) return false;
        DateTime bootUtc = nowUtc - TimeSpan.FromMilliseconds(uptimeMs);
        return createdUtc.ToUniversalTime() < bootUtc - BootMargin;
    }

    /// <summary>
    /// Start types under which a stopped service may be started again: Automatic (incl. delayed) and Manual. Disabled is
    /// never started (we never change start types), boot/system start types do not exist for the allow-listed services.
    /// </summary>
    internal static bool IsRestartableStartType(uint startType) =>
        startType is SERVICE_AUTO_START or SERVICE_DEMAND_START;

    // ================================================================== power

    internal enum SchemeAction { Reject, AlreadyActive, Activate, Fallback, Retry }

    /// <summary>
    /// PowerScheme restore: only a scheme that currently exists is ever activated. A scheme that no longer exists leads to
    /// the compiled fallback (Balanced, only when "High performance" is still active); an unreadable scheme list → retry.
    /// </summary>
    internal static SchemeAction DecideSchemeRestore(JournalEntry entry, Guid? active, IReadOnlyCollection<Guid>? installed,
        out Guid original, out string reason)
    {
        reason = "";
        if (!Guid.TryParse(entry.Get("originalScheme"), out original) || original == Guid.Empty)
        {
            reason = "kein gültiges Energieschema";
            return SchemeAction.Reject;
        }
        if (active == original) return SchemeAction.AlreadyActive;
        if (installed is null)
        {
            reason = "Liste der Energieschemas nicht lesbar";
            return SchemeAction.Retry;
        }
        return installed.Contains(original) ? SchemeAction.Activate : SchemeAction.Fallback;
    }

    /// <summary>The only power settings this app ever writes: processor minimum/maximum state (AC), 0..100 %.</summary>
    internal static bool IsAllowedPowerSetting(Guid subgroup, Guid setting) =>
        subgroup == PowerManager.SubgroupProcessor &&
        (setting == PowerManager.ProcThrottleMin || setting == PowerManager.ProcThrottleMax);

    internal const uint MaxProcessorStatePercent = 100;

    internal enum GuardVerdict { Accept, Reject, Retry }

    /// <summary>
    /// PowerSettingValue restore: subgroup/setting must be the processor min/max state, the value 0..100 and the scheme must
    /// currently exist (unreadable scheme list → retry).
    /// </summary>
    internal static GuardVerdict CheckPowerSettingRestore(JournalEntry entry, IReadOnlyCollection<Guid>? installed,
        out Guid scheme, out Guid subgroup, out Guid setting, out uint acValue, out string reason)
    {
        reason = "";
        subgroup = setting = Guid.Empty;
        acValue = 0;
        if (!Guid.TryParse(entry.Get("scheme"), out scheme) || scheme == Guid.Empty ||
            !Guid.TryParse(entry.Get("subgroup"), out subgroup) ||
            !Guid.TryParse(entry.Get("setting"), out setting) ||
            !uint.TryParse(entry.Get("acValue"), NumberStyles.None, CultureInfo.InvariantCulture, out acValue))
        {
            reason = "Eintrag unvollständig oder nicht lesbar";
            return GuardVerdict.Reject;
        }
        if (!IsAllowedPowerSetting(subgroup, setting))
        {
            reason = $"Energieeinstellung {subgroup:D}/{setting:D} wird von dieser App nie geändert";
            return GuardVerdict.Reject;
        }
        if (acValue > MaxProcessorStatePercent)
        {
            reason = $"Wert {acValue} liegt außerhalb von 0–100 %";
            return GuardVerdict.Reject;
        }
        if (installed is null)
        {
            reason = "Liste der Energieschemas nicht lesbar";
            return GuardVerdict.Retry;
        }
        if (!installed.Contains(scheme))
        {
            reason = $"Energieschema {scheme:D} existiert nicht (mehr)";
            return GuardVerdict.Reject;
        }
        return GuardVerdict.Accept;
    }

    // ================================================================== processes

    /// <summary>
    /// Processes this app never touches, whatever config.json says: the compiled default of
    /// <see cref="BoosterConfig.NeverTouchProcesses"/> (core OS, security, anti-cheat, this app). config.json can only add
    /// names to the never-touch list.
    /// </summary>
    private static readonly string[] BuiltInNeverTouch =
        new BoosterConfig().NeverTouchProcesses.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToArray();

    /// <summary>
    /// True for a process name (with or without ".exe") on the compiled never-touch list – exact names and the compiled
    /// prefix patterns (<c>Discord*</c>, <c>lghub*</c> …).
    /// </summary>
    internal static bool IsBuiltInNeverTouch(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string name = BoosterConfig.StripExe(processName.Trim());
        foreach (string pattern in BuiltInNeverTouch)
        {
            if (BoosterConfig.MatchesProcessPattern(pattern, name)) return true;
        }
        return false;
    }

    /// <summary>
    /// A process-related entry (priority, power throttling, thread throttling, CPU sets) may only target a process this app
    /// could have changed: a real user process in the restorer's own interactive session (never session 0 services, never
    /// another user's session), with a readable image path, not on the compiled never-touch list and not this process.
    /// Returns null when acceptable, else the reason.
    /// </summary>
    internal static string? CheckProcessTarget(int pid, int ownPid, uint? targetSession, uint? ownSession, string? imagePath)
    {
        if (pid <= 4) return $"Prozess-ID {pid} ist ein Systemprozess";
        if (pid == ownPid) return "Ziel ist dieser Prozess selbst";
        if (ownSession is null or 0) return "eigene Sitzung unbekannt";
        if (targetSession is null) return "Sitzung des Zielprozesses nicht ermittelbar";
        if (targetSession != ownSession) return $"Zielprozess läuft in Sitzung {targetSession}, nicht in Sitzung {ownSession}";
        if (string.IsNullOrWhiteSpace(imagePath)) return "Programmpfad des Zielprozesses nicht lesbar (geschützter Prozess?)";
        string name;
        try { name = Path.GetFileName(imagePath.Trim()); }
        catch (ArgumentException) { return "Programmpfad des Zielprozesses ungültig"; }
        if (IsBuiltInNeverTouch(name)) return $"„{name}“ steht auf der festen Ausschlussliste";
        return null;
    }

    // ---------------------------------------------------------------- priority

    internal enum PriorityAction { None, Set, Reject }

    /// <summary>
    /// ProcessPriority restore. Legitimate entries come from exactly two changes:
    /// <list type="bullet">
    /// <item>game raised to Normal/Above normal/High from a LOWER original (Idle … Above normal) → restore lowers;</item>
    /// <item>background contender lowered by exactly one step (Normal → Below normal, Above normal → Normal) → restore
    ///   raises it back by that step; entries of 2.1 and older (Above normal → Below normal) are still accepted.</item>
    /// </list>
    /// So the original is never Realtime or High, and a raise only ever undoes our own demotion. Everything else is
    /// rejected – restore never raises a priority the app did not lower.
    /// </summary>
    internal static PriorityAction DecidePriorityRestore(uint original, uint current, out string reason)
    {
        reason = "";
        if (original == REALTIME_PRIORITY_CLASS)
        {
            reason = "ursprüngliche Priorität „Echtzeit“ wird nie gesetzt";
            return PriorityAction.Reject;
        }
        if (original == HIGH_PRIORITY_CLASS)
        {
            reason = "ursprüngliche Priorität „Hoch“ kann diese App nicht aufgezeichnet haben";
            return PriorityAction.Reject;
        }
        if (Rank(original) < 0)
        {
            reason = $"ungültige ursprüngliche Priorität 0x{original:X}";
            return PriorityAction.Reject;
        }
        if (current == original) return PriorityAction.None;
        int rc = Rank(current);
        if (rc < 0)
        {
            reason = $"aktuelle Priorität 0x{current:X} unbekannt";
            return PriorityAction.Reject;
        }

        if (Rank(original) > rc)
        {
            // Raise: only to undo our own contender demotion – Below normal → Normal/Above normal, Normal → Above normal.
            if (current == BELOW_NORMAL_PRIORITY_CLASS && original is NORMAL_PRIORITY_CLASS or ABOVE_NORMAL_PRIORITY_CLASS)
                return PriorityAction.Set;
            if (current == NORMAL_PRIORITY_CLASS && original == ABOVE_NORMAL_PRIORITY_CLASS)
                return PriorityAction.Set;
            reason = $"Anhebung {PriorityName(current)} → {PriorityName(original)} entspricht keiner Änderung dieser App";
            return PriorityAction.Reject;
        }

        // Lower: only from a priority this app sets for the game (Normal/Above normal/High).
        if (rc >= Rank(NORMAL_PRIORITY_CLASS)) return PriorityAction.Set;
        reason = $"Absenkung {PriorityName(current)} → {PriorityName(original)} entspricht keiner Änderung dieser App";
        return PriorityAction.Reject;
    }

    /// <summary>
    /// Priority class a background contender is lowered to: exactly one step below its original, only from Normal or
    /// Above normal (High/Realtime were set deliberately and are never touched; Below normal/Idle are low already).
    /// Null when the process must not be lowered.
    /// </summary>
    internal static uint? ContenderPriorityTarget(uint original) => original switch
    {
        ABOVE_NORMAL_PRIORITY_CLASS => NORMAL_PRIORITY_CLASS,
        NORMAL_PRIORITY_CLASS => BELOW_NORMAL_PRIORITY_CLASS,
        _ => null
    };

    // ---------------------------------------------------------------- process memory priority

    internal enum MemoryPriorityAction { None, Set, Reject }

    /// <summary>
    /// ProcessMemoryPriority restore. The app only ever lowers a process from MEMORY_PRIORITY_NORMAL (5) to
    /// <see cref="OptimizationNative.ContenderMemoryPriority"/>, so: the original must be Normal, and the restore only acts
    /// while our value is still in place. A process that changed its memory priority itself in the meantime is left alone
    /// (None) – restore never fights a program's own choice and never raises above Normal.
    /// </summary>
    internal static MemoryPriorityAction DecideMemoryPriorityRestore(uint original, uint current, out string reason)
    {
        reason = "";
        if (original != MEMORY_PRIORITY_NORMAL)
        {
            reason = original is >= MEMORY_PRIORITY_VERY_LOW and < MEMORY_PRIORITY_NORMAL
                ? $"ursprüngliche Speicherpriorität {original} – diese App senkt nur von „Normal“ (5) ab"
                : $"ungültige ursprüngliche Speicherpriorität {original}";
            return MemoryPriorityAction.Reject;
        }
        if (current == original) return MemoryPriorityAction.None;
        if (current == ContenderMemoryPriority) return MemoryPriorityAction.Set;
        reason = $"Speicherpriorität ist {current} statt {ContenderMemoryPriority} – vom Programm selbst geändert, bleibt unverändert";
        return MemoryPriorityAction.None;
    }

    // ---------------------------------------------------------------- process power throttling

    /// <summary>Documented PROCESS_POWER_THROTTLING_* bits (EXECUTION_SPEED, IGNORE_TIMER_RESOLUTION).</summary>
    internal const uint KnownProcessThrottlingBits = POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;

    internal enum ThrottlingAction { None, Set, Reject }

    /// <summary>
    /// ProcessPowerThrottling restore. The app only ever flips the EXECUTION_SPEED bit (High-QoS for the game, EcoQoS for
    /// contenders) and always sets it in the ControlMask. So: the original masks may only contain documented bits, our
    /// change must still be in place (EXECUTION_SPEED controlled), and restore only puts the EXECUTION_SPEED bit back –
    /// all other bits are taken from the current state, never from the journal.
    /// </summary>
    internal static ThrottlingAction DecideThrottlingRestore(uint origControl, uint origState, uint curControl, uint curState,
        out uint control, out uint state, out string reason)
    {
        reason = "";
        control = curControl;
        state = curState & curControl;
        if ((origControl & ~KnownProcessThrottlingBits) != 0 || (origState & ~KnownProcessThrottlingBits) != 0)
        {
            reason = $"unbekannte Bits im ursprünglichen Zustand (Control 0x{origControl:X}, State 0x{origState:X})";
            return ThrottlingAction.Reject;
        }
        if ((curControl & POWER_THROTTLING_EXECUTION_SPEED) == 0)
        {
            reason = "Energiedrosselung wird nicht (mehr) von dieser App gesteuert";
            return ThrottlingAction.Reject;
        }
        const uint exec = POWER_THROTTLING_EXECUTION_SPEED;
        control = (curControl & ~exec) | (origControl & exec);
        state = ((curState & ~exec) | (origState & exec)) & control;
        return control == curControl && state == (curState & curControl) ? ThrottlingAction.None : ThrottlingAction.Set;
    }

    // ---------------------------------------------------------------- default CPU sets

    internal enum CpuSetAction { None, Clear, SetOriginal, Reject }

    /// <summary>
    /// ProcessDefaultCpuSets restore. The app only ever confines a process (non-empty default CPU sets), so restore only
    /// acts while a confinement is in place. It either clears the default CPU sets (empty original) or sets an original
    /// whose ids are all real system CPU sets (distinct, as GetProcessDefaultCpuSets returns them); any other original is
    /// not trusted and the confinement is just cleared instead.
    /// </summary>
    internal static CpuSetAction DecideCpuSetRestore(string? rawOriginal, IReadOnlyCollection<uint> current,
        IReadOnlyCollection<uint> systemIds, out uint[] original, out string reason)
    {
        reason = "";
        original = Array.Empty<uint>();

        var ids = new List<uint>();
        bool valid = true;
        foreach (string part in (rawOriginal ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) || ids.Contains(id) ||
                !systemIds.Contains(id))
            {
                valid = false;
                break;
            }
            ids.Add(id);
        }

        if (current.Count == 0)
        {
            if (ids.Count == 0 && valid) return CpuSetAction.None;
            reason = "Prozess ist nicht (mehr) auf CPU-Sets begrenzt";
            return CpuSetAction.Reject;
        }
        if (!valid)
        {
            reason = "ursprüngliche CPU-Set-IDs ungültig oder keine System-CPU-Sets – Begrenzung wird nur aufgehoben";
            return CpuSetAction.Clear;
        }
        if (ids.Count == 0) return CpuSetAction.Clear;
        if (ids.Count == current.Count && ids.All(current.Contains)) return CpuSetAction.None;
        original = ids.ToArray();
        return CpuSetAction.SetOriginal;
    }

    // ================================================================== GPU

    /// <summary>
    /// AdlxChill restore: the app only ever DISABLES Radeon Chill and journals "wasEnabled" = "true". An entry asking to
    /// restore a disabled state is not something this app records and is rejected.
    /// </summary>
    internal static string? CheckChillEntry(JournalEntry entry)
    {
        if (!bool.TryParse(entry.Get("wasEnabled"), out bool wasEnabled)) return "ohne gültiges 'wasEnabled'";
        if (!wasEnabled) return "'wasEnabled' = false – diese App deaktiviert Radeon Chill nur und stellt nur den aktiven Zustand wieder her";
        return null;
    }

    /// <summary>
    /// RegistryValue (HKCU\…\UserGpuPreferences only): the value name must be a fully qualified program path and the data
    /// the documented "Key=Value;…" format (bounded length). Returns null when acceptable.
    /// </summary>
    internal static string? CheckGpuPreferenceValue(string valueName, string data)
    {
        if (string.IsNullOrWhiteSpace(valueName) || valueName.Length > 32767 || valueName.IndexOf('\0') >= 0)
            return "ungültiger Wertname";
        bool qualified;
        try { qualified = Path.IsPathFullyQualified(valueName); }
        catch (ArgumentException) { qualified = false; }
        if (!qualified) return "Wertname ist kein vollständiger Programmpfad";
        if (data.Length > 256) return "Wertdaten zu lang";
        foreach (string pair in data.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) return "Wertdaten nicht im Format „Schlüssel=Wert;“";
            if (!pair[..eq].All(char.IsAsciiLetterOrDigit) || !pair[(eq + 1)..].All(char.IsAsciiLetterOrDigit))
                return "Wertdaten enthalten unerwartete Zeichen";
        }
        return null;
    }
}
