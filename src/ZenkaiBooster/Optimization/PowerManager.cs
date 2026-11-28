using System.Runtime.InteropServices;
using System.Text;
using ZenkaiBooster.Core;
using static ZenkaiBooster.Optimization.OptimizationNative;

namespace ZenkaiBooster.Optimization;

/// <summary>
/// Power plan handling: switches to the built-in "High performance" scheme and forces the processor
/// minimum/maximum state of the active scheme to 100 % (AC only). Every change is journaled write-ahead.
/// </summary>
public sealed class PowerManager
{
    private const string Src = "Power";

    internal static readonly Guid HighPerformanceScheme = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    internal static readonly Guid UltimatePerformanceScheme = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
    internal static readonly Guid BalancedScheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    internal static readonly Guid PowerSaverScheme = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    internal static readonly Guid SubgroupProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    internal static readonly Guid ProcThrottleMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    internal static readonly Guid ProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    private readonly BoosterConfig _cfg;

    public PowerManager(BoosterConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        _cfg = cfg;
    }

    // ------------------------------------------------------------------ queries

    /// <summary>GUID of the currently active power scheme, null on failure.</summary>
    public static Guid? GetActiveScheme()
    {
        try
        {
            uint rc = PowerGetActiveScheme(IntPtr.Zero, out IntPtr p);
            if (rc != ERROR_SUCCESS || p == IntPtr.Zero)
            {
                Log.Warn(Src, $"Aktives Energieschema konnte nicht gelesen werden: {ErrorText((int)rc)}");
                return null;
            }
            try { return Marshal.PtrToStructure<Guid>(p); }
            finally { LocalFree(p); }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Aktives Energieschema konnte nicht gelesen werden", ex);
            return null;
        }
    }

    /// <summary>Localized friendly name of a power scheme; the GUID string if the name cannot be read.</summary>
    public static string GetSchemeName(Guid scheme)
    {
        try
        {
            Guid g = scheme;
            uint size = 0;
            uint rc = PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (rc == ERROR_SUCCESS && size > 0)
            {
                var buf = new byte[size];
                rc = PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buf, ref size);
                if (rc == ERROR_SUCCESS)
                {
                    string s = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(size, (uint)buf.Length));
                    int nul = s.IndexOf('\0');
                    if (nul >= 0) s = s[..nul];
                    s = s.Trim();
                    if (s.Length > 0) return s;
                }
            }
            Log.Debug(Src, $"Name des Energieschemas {scheme:D} nicht lesbar: {ErrorText((int)rc)}");
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Name des Energieschemas {scheme:D} nicht lesbar: {ex.Message}");
        }
        return scheme.ToString("D");
    }

    /// <summary>True/false if the scheme exists, null if the enumeration itself failed.</summary>
    internal static bool? SchemeExists(Guid scheme)
    {
        List<Guid>? all = EnumerateSchemes();
        return all?.Contains(scheme);
    }

    /// <summary>All installed power schemes, null if the enumeration failed.</summary>
    internal static List<Guid>? EnumerateSchemes()
    {
        try
        {
            var result = new List<Guid>();
            var buf = new byte[16];
            for (uint i = 0; i < 1024; i++)
            {
                uint size = (uint)buf.Length;
                uint rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ACCESS_SCHEME, i, buf, ref size);
                if (rc == ERROR_NO_MORE_ITEMS) return result;
                if (rc != ERROR_SUCCESS || size < 16)
                {
                    Log.Debug(Src, $"PowerEnumerate fehlgeschlagen: {ErrorText((int)rc)}");
                    return null;
                }
                result.Add(new Guid(buf));
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"PowerEnumerate fehlgeschlagen: {ex.Message}");
            return null;
        }
    }

    /// <summary>Built-in "High performance" or "Ultimate Performance" scheme.</summary>
    internal static bool IsHighPerformanceScheme(Guid scheme) =>
        scheme == HighPerformanceScheme || scheme == UltimatePerformanceScheme;

    /// <summary>
    /// True when switching away from <paramref name="scheme"/> would not gain anything: High/Ultimate Performance, or any
    /// other plan (custom / duplicated Ultimate) that is not Balanced/Power saver and already has a minimum processor
    /// state of 100 % on AC.
    /// </summary>
    internal static bool IsAlreadyHighPerformance(Guid scheme)
    {
        if (IsHighPerformanceScheme(scheme)) return true;
        if (scheme == BalancedScheme || scheme == PowerSaverScheme) return false;
        return TryReadAc(scheme, ProcThrottleMin, out uint min) == ERROR_SUCCESS && min >= 100;
    }

    private static uint TryReadAc(Guid scheme, Guid setting, out uint value)
    {
        value = 0;
        try
        {
            Guid s = scheme, sub = SubgroupProcessor, set = setting;
            return PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, out value);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Energieeinstellung {setting:D} nicht lesbar: {ex.Message}");
            return unchecked((uint)ERROR_INVALID_PARAMETER);
        }
    }

    // ------------------------------------------------------------------ apply

    /// <summary>Applies the configured power changes. Returns false if any requested step failed.</summary>
    public bool Apply(IChangeJournal journal) => ApplyCore(journal, null);

    /// <summary>
    /// Like <see cref="Apply(IChangeJournal)"/> and additionally returns the ids of the journal entries this call created
    /// (in creation order), so the change can be reverted exactly via <c>RestoreCoordinator.RestoreEntries</c>.
    /// </summary>
    public bool Apply(IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        var created = new List<string>();
        bool ok = ApplyCore(journal, created);
        entryIds = created;
        return ok;
    }

    /// <summary>
    /// True when the active plan is High/Ultimate Performance or another plan that already behaves like one
    /// (not Balanced/Power saver and minimum processor state 100 % on AC). Null when the active plan is unreadable.
    /// </summary>
    public static bool? IsActivePlanHighPerformance()
    {
        Guid? active = GetActiveScheme();
        return active is null ? null : IsAlreadyHighPerformance(active.Value);
    }

    /// <summary>
    /// True when <see cref="Apply(IChangeJournal)"/> would change something with the current configuration: a plan switch
    /// to "High performance", or an AC minimum/maximum processor state below 100 % on the plan that would be active.
    /// </summary>
    public bool WouldChangeSystem() => PlannedActions().Any;

    /// <summary>What <see cref="Apply(IChangeJournal)"/> would do right now with this configuration.</summary>
    public PowerPlanActions PlannedActions() => Plan(_cfg);

    /// <summary>
    /// What <see cref="Apply(IChangeJournal)"/> would do right now with <paramref name="cfg"/> – same rules as
    /// SwitchToHighPerformance/ForceProcessorStates, so UI texts never promise a plan switch that is not made (e.g. on
    /// systems that only ship "Balanced"). Never throws (unknown = nothing planned).
    /// </summary>
    public static PowerPlanActions Plan(BoosterConfig cfg)
    {
        try
        {
            Guid? active = GetActiveScheme();
            if (active is null || cfg is null) return new PowerPlanActions(false, false, null);
            bool? highPerfExists = cfg.SwitchToHighPerformancePlan ? SchemeExists(HighPerformanceScheme) : null;
            bool switchScheme = cfg.SwitchToHighPerformancePlan && !IsAlreadyHighPerformance(active.Value) && highPerfExists != false;

            bool states = false;
            if (cfg.ForceMinProcessorState100)
            {
                // ForceProcessorStates works on the plan that is active after the (possible) switch.
                Guid target = switchScheme ? HighPerformanceScheme : active.Value;
                foreach (Guid setting in new[] { ProcThrottleMin, ProcThrottleMax })
                {
                    if (TryReadAc(target, setting, out uint v) == ERROR_SUCCESS && v < 100) { states = true; break; }
                }
            }
            return new PowerPlanActions(switchScheme, states, highPerfExists);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Prüfung des Energiesparplans fehlgeschlagen: " + ex.Message);
            return new PowerPlanActions(false, false, null);
        }
    }

    private bool ApplyCore(IChangeJournal journal, List<string>? created)
    {
        if (journal is null)
        {
            Log.Error(Src, "Apply ohne Journal aufgerufen – keine Änderungen vorgenommen.");
            return false;
        }

        bool ok = true;
        try
        {
            if (_cfg.SwitchToHighPerformancePlan)
                ok &= SwitchToHighPerformance(journal, created);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Wechsel auf Höchstleistung fehlgeschlagen", ex);
            ok = false;
        }

        try
        {
            if (_cfg.ForceMinProcessorState100)
                ok &= ForceProcessorStates(journal, created);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Prozessorleistungszustand konnte nicht gesetzt werden", ex);
            ok = false;
        }
        return ok;
    }

    private static bool SwitchToHighPerformance(IChangeJournal journal, List<string>? created)
    {
        Guid? active = GetActiveScheme();
        if (active is null) return false;

        if (IsHighPerformanceScheme(active.Value))
        {
            Log.Info(Src, $"Energieschema „{GetSchemeName(active.Value)}“ ist bereits aktiv – kein Wechsel nötig.");
            return true;
        }
        if (IsAlreadyHighPerformance(active.Value))
        {
            // Ultimate Performance duplicate or custom high-performance plan: switching to "High performance" would be a
            // downgrade. The processor states of this plan are still enforced by ForceProcessorStates.
            Log.Info(Src, $"Energieschema „{GetSchemeName(active.Value)}“ ist bereits ein Hochleistungsplan " +
                          "(minimaler Prozessorzustand 100 %) – kein Wechsel.");
            return true;
        }

        bool? exists = SchemeExists(HighPerformanceScheme);
        if (exists == false)
        {
            // Duplicating the hidden scheme is intentionally not done (see architecture) – skip.
            Log.Warn(Src, "Das Energieschema „Höchstleistung“ ist auf diesem System nicht vorhanden – Wechsel übersprungen.");
            return true;
        }

        string originalName = GetSchemeName(active.Value);
        JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.PowerScheme,
            $"Energieschema „{originalName}“ → „Höchstleistung“",
            new Dictionary<string, string> { ["originalScheme"] = active.Value.ToString("D") });
        if (entry is null) return false; // not durably journaled → do not switch

        Guid target = HighPerformanceScheme;
        uint rc;
        try { rc = PowerSetActiveScheme(IntPtr.Zero, ref target); }
        catch
        {
            TryRemove(journal, Src, entry.Id);
            throw;
        }

        if (rc != ERROR_SUCCESS)
        {
            TryRemove(journal, Src, entry.Id);
            if (rc == ERROR_FILE_NOT_FOUND)
            {
                Log.Warn(Src, "Das Energieschema „Höchstleistung“ ist auf diesem System nicht vorhanden – Wechsel übersprungen.");
                return true;
            }
            Log.Error(Src, $"Wechsel auf „Höchstleistung“ fehlgeschlagen: {ErrorText((int)rc)}");
            return false;
        }

        created?.Add(entry.Id);
        Log.Info(Src, $"Energieschema gewechselt: „{originalName}“ → „{GetSchemeName(HighPerformanceScheme)}“.");
        return true;
    }

    private static bool ForceProcessorStates(IChangeJournal journal, List<string>? created)
    {
        Guid? active = GetActiveScheme();
        if (active is null) return false;
        Guid scheme = active.Value;

        bool ok = true;
        bool changed = false;
        foreach (var (setting, label) in new[] { (ProcThrottleMin, "Minimaler Prozessorzustand"), (ProcThrottleMax, "Maximaler Prozessorzustand") })
        {
            // Only the AC (plugged-in) value is ever read, changed or restored – battery (DC) values are never touched.
            Guid s = scheme, sub = SubgroupProcessor, set = setting;
            uint rcAc = PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, out uint ac);
            if (rcAc != ERROR_SUCCESS)
            {
                Log.Warn(Src, $"{label} (Netzbetrieb) konnte nicht gelesen werden: {ErrorText((int)rcAc)}");
                ok = false;
                continue;
            }

            if (ac >= 100)
            {
                Log.Info(Src, $"{label} (Netzbetrieb) ist bereits {ac} %.");
                continue;
            }

            JournalEntry? entry = TryRecord(journal, Src, ChangeKinds.PowerSettingValue,
                $"{label} (Netzbetrieb) {ac} % → 100 %",
                new Dictionary<string, string>
                {
                    ["scheme"] = scheme.ToString("D"),
                    ["subgroup"] = SubgroupProcessor.ToString("D"),
                    ["setting"] = setting.ToString("D"),
                    ["acValue"] = Inv(ac)
                });
            if (entry is null)
            {
                ok = false; // not durably journaled → value stays unchanged
                continue;
            }

            uint rcW;
            try { rcW = PowerWriteACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, 100); }
            catch
            {
                TryRemove(journal, Src, entry.Id);
                throw;
            }

            if (rcW != ERROR_SUCCESS)
            {
                TryRemove(journal, Src, entry.Id);
                Log.Error(Src, $"{label} konnte nicht auf 100 % gesetzt werden: {ErrorText((int)rcW)}");
                ok = false;
                continue;
            }

            changed = true;
            created?.Add(entry.Id);
            Log.Info(Src, $"{label} (Netzbetrieb): {ac} % → 100 %.");
        }

        if (changed)
        {
            // Re-activating the scheme makes the written values effective immediately.
            Guid s = scheme;
            uint rc = PowerSetActiveScheme(IntPtr.Zero, ref s);
            if (rc != ERROR_SUCCESS)
            {
                Log.Warn(Src, $"Energieschema konnte nicht neu aktiviert werden – Werte wirken evtl. erst später: {ErrorText((int)rc)}");
                ok = false;
            }
        }
        return ok;
    }

    private static string SettingLabel(Guid setting) =>
        setting == ProcThrottleMin ? "Minimaler Prozessorzustand"
        : setting == ProcThrottleMax ? "Maximaler Prozessorzustand"
        : $"Energieeinstellung {setting:D}";

    // ------------------------------------------------------------------ restore

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() =>
        new IRestoreHandler[] { new PowerSchemeRestoreHandler(), new PowerSettingRestoreHandler() };

    private sealed class PowerSchemeRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.PowerScheme;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                // Journal replay guard: only a scheme that exists right now is ever activated – never an arbitrary GUID.
                Guid? active = GetActiveScheme();
                List<Guid>? schemes = EnumerateSchemes();
                switch (RestoreGuards.DecideSchemeRestore(entry, active, schemes, out Guid original, out string reason))
                {
                    case RestoreGuards.SchemeAction.Reject:
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Energieschema) abgelehnt: {reason} – verworfen, nichts geändert.");
                        return true;
                    case RestoreGuards.SchemeAction.AlreadyActive:
                        Log.Info(Src, $"Energieschema „{GetSchemeName(original)}“ ist bereits aktiv.");
                        return true;
                    case RestoreGuards.SchemeAction.Retry:
                        Log.Warn(Src, $"Energieschema {original:D} nicht prüfbar ({reason}) – erneuter Versuch später.");
                        return false;
                    case RestoreGuards.SchemeAction.Fallback:
                        return RestoreFallback(original, active, schemes!);
                }

                Guid g = original;
                uint rc = PowerSetActiveScheme(IntPtr.Zero, ref g);
                if (rc != ERROR_SUCCESS)
                {
                    Log.Warn(Src, $"Energieschema „{GetSchemeName(original)}“ konnte nicht reaktiviert werden: {ErrorText((int)rc)}");
                    return false;
                }

                Log.Info(Src, $"Energieschema wiederhergestellt: „{GetSchemeName(original)}“.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung des Energieschemas fehlgeschlagen", ex);
                return false;
            }
        }

        /// <summary>
        /// The original scheme was deleted during the session. Never leave "High performance" active permanently:
        /// activate Balanced (or another installed non-High-performance scheme) instead.
        /// </summary>
        private static bool RestoreFallback(Guid original, Guid? active, List<Guid> schemes)
        {
            if (active is null)
            {
                Log.Warn(Src, $"Ursprüngliches Energieschema {original:D} existiert nicht mehr und das aktive Schema ist nicht lesbar – erneuter Versuch später.");
                return false;
            }
            if (active.Value != HighPerformanceScheme)
            {
                Log.Info(Src, $"Ursprüngliches Energieschema {original:D} existiert nicht mehr; inzwischen ist „{GetSchemeName(active.Value)}“ " +
                              "aktiv (vom Benutzer/anderem Programm gewählt) – unverändert.");
                return true;
            }

            Guid? fallback = schemes.Contains(BalancedScheme)
                ? BalancedScheme
                : schemes.Where(g => g != HighPerformanceScheme).Select(g => (Guid?)g).FirstOrDefault();
            if (fallback is null)
            {
                Log.Warn(Src, $"Ursprüngliches Energieschema {original:D} existiert nicht mehr und kein anderes Schema ist vorhanden – „Höchstleistung“ bleibt aktiv.");
                return true;
            }

            Guid g2 = fallback.Value;
            uint rc = PowerSetActiveScheme(IntPtr.Zero, ref g2);
            if (rc != ERROR_SUCCESS)
            {
                Log.Warn(Src, $"Ersatz-Energieschema „{GetSchemeName(fallback.Value)}“ konnte nicht aktiviert werden: {ErrorText((int)rc)}");
                return false;
            }
            Log.Warn(Src, $"Ursprüngliches Energieschema {original:D} wurde während der Sitzung gelöscht – " +
                          $"stattdessen „{GetSchemeName(fallback.Value)}“ aktiviert.");
            return true;
        }
    }

    private sealed class PowerSettingRestoreHandler : IRestoreHandler
    {
        public string Kind => ChangeKinds.PowerSettingValue;

        public bool Restore(JournalEntry entry)
        {
            try
            {
                // Journal replay guard: only the processor min/max state (AC) this app writes, only 0..100 %, only on a
                // scheme that exists right now.
                switch (RestoreGuards.CheckPowerSettingRestore(entry, EnumerateSchemes(), out Guid scheme, out Guid subgroup,
                            out Guid setting, out uint acValue, out string reason))
                {
                    case RestoreGuards.GuardVerdict.Reject:
                        Log.Warn(Src, $"Journal-Eintrag {entry.Id} (Energieeinstellung) abgelehnt: {reason} – verworfen, nichts geändert.");
                        return true;
                    case RestoreGuards.GuardVerdict.Retry:
                        Log.Warn(Src, $"Energieeinstellung nicht prüfbar ({reason}) – erneuter Versuch später.");
                        return false;
                }
                // Only AC is restored: Apply never changes battery (DC) values, so restore must not touch them either
                // (a journaled "dcValue" from older versions is ignored).
                Guid s = scheme, sub = subgroup, set = setting;
                uint rcAc = PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, out uint curAc);
                if (rcAc == ERROR_FILE_NOT_FOUND)
                {
                    Log.Warn(Src, $"Energieschema {scheme:D} existiert nicht mehr – Einstellung nicht wiederherstellbar.");
                    return true;
                }

                bool wrote = false;
                if (rcAc != ERROR_SUCCESS || curAc != acValue)
                {
                    uint rc = PowerWriteACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, acValue);
                    if (rc == ERROR_FILE_NOT_FOUND) { Log.Warn(Src, $"Energieschema {scheme:D} existiert nicht mehr."); return true; }
                    if (rc != ERROR_SUCCESS)
                    {
                        Log.Warn(Src, $"{SettingLabel(setting)} (AC) konnte nicht zurückgesetzt werden: {ErrorText((int)rc)}");
                        return false;
                    }
                    wrote = true;
                }

                if (wrote && GetActiveScheme() == scheme)
                {
                    Guid a = scheme;
                    uint rc = PowerSetActiveScheme(IntPtr.Zero, ref a);
                    if (rc != ERROR_SUCCESS)
                        Log.Warn(Src, $"Energieschema konnte nach dem Zurücksetzen nicht neu aktiviert werden: {ErrorText((int)rc)}");
                }

                Log.Info(Src, $"{SettingLabel(setting)} (Netzbetrieb) wiederhergestellt: {acValue} %.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, "Wiederherstellung einer Energieeinstellung fehlgeschlagen", ex);
                return false;
            }
        }
    }
}

/// <summary>Planned power changes (see <see cref="PowerManager.Plan"/>).</summary>
/// <param name="SwitchScheme">The plan would be switched to "High performance".</param>
/// <param name="ProcessorStates">The AC minimum/maximum processor state would be raised to 100 %.</param>
/// <param name="HighPerformanceExists">Whether "High performance" is installed (null = unknown or not asked).</param>
public readonly record struct PowerPlanActions(bool SwitchScheme, bool ProcessorStates, bool? HighPerformanceExists)
{
    public bool Any => SwitchScheme || ProcessorStates;
}
