using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ZenkaiBooster.Core;

/// <summary>
/// Reverts every pending journal entry through the matching <see cref="IRestoreHandler"/>.
/// Serialized per user by a named mutex (owner-verified, see <see cref="CreateRestoreMutex"/>) so the app, its watchdog
/// and a freshly started instance never restore concurrently. Order: first the changes that survive a reboot (power plan, power setting values, registry values,
/// Radeon Chill – all fast), then everything else; each group in reverse creation order. That way a logoff/shutdown that
/// kills the process mid-restore (e.g. while slow service starts are running) never leaves a persistent change behind.
/// Successful restores are removed from the journal, failed ones (and entries of unknown kind) are kept for a later
/// attempt. Never throws.
/// </summary>
public static class RestoreCoordinator
{
    private const string Src = "Restore";
    private const string GlobalMutexName = @"Global\47ZenkaiBooster.Restore";
    private const string LocalMutexName = @"Local\47ZenkaiBooster.Restore";

    /// <summary>Upper bound for waiting on another restore (service starts can take up to 15 s each).</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Restores every pending entry (no time limit).</summary>
    public static RestoreReport RestoreAll(IChangeJournal journal, IEnumerable<IRestoreHandler> handlers) =>
        RestoreAll(journal, handlers, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Like <see cref="RestoreAll(IChangeJournal, IEnumerable{IRestoreHandler})"/> but with a total time budget (lock wait
    /// included), e.g. for Windows session end. No new entry is started once the budget is used up; the remaining entries
    /// stay in the journal (counted as failed/open) for the watchdog or the next start. A running handler is not
    /// interrupted. <see cref="Timeout.InfiniteTimeSpan"/> = no limit.
    /// </summary>
    public static RestoreReport RestoreAll(IChangeJournal journal, IEnumerable<IRestoreHandler> handlers, TimeSpan budget) =>
        RestoreLocked(journal, handlers, budget, null);

    /// <summary>
    /// Restores only the journal entries with the given ids (e.g. the changes of one adaptive experiment) – same mutex,
    /// same ordering rules (persistent kinds first, then reverse creation order), same keep-on-failure semantics as
    /// <see cref="RestoreAll(IChangeJournal, IEnumerable{IRestoreHandler})"/>. Ids that are no longer in the journal
    /// (already restored) are ignored. Never throws.
    /// </summary>
    public static RestoreReport RestoreEntries(IChangeJournal journal, IEnumerable<IRestoreHandler> handlers,
        IReadOnlyCollection<string> entryIds)
    {
        if (entryIds == null || entryIds.Count == 0)
            return new RestoreReport(0, 0, Array.Empty<string>());
        var only = new HashSet<string>(entryIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
        if (only.Count == 0)
            return new RestoreReport(0, 0, Array.Empty<string>());
        return RestoreLocked(journal, handlers, Timeout.InfiniteTimeSpan, only);
    }

    private static RestoreReport RestoreLocked(IChangeJournal journal, IEnumerable<IRestoreHandler> handlers, TimeSpan budget,
        IReadOnlySet<string>? only)
    {
        var budgetClock = System.Diagnostics.Stopwatch.StartNew();
        bool limited = budget != Timeout.InfiniteTimeSpan;
        if (limited && budget < TimeSpan.Zero) budget = TimeSpan.Zero;
        var messages = new List<string>();
        if (journal == null)
        {
            Log.Error(Src, "RestoreAll ohne Journal aufgerufen");
            messages.Add("Interner Fehler: kein Änderungsjournal vorhanden.");
            return new RestoreReport(0, 0, messages);
        }

        Mutex? mutex = CreateRestoreMutex();
        bool owned = false;
        try
        {
            if (mutex != null)
            {
                try
                {
                    owned = mutex.WaitOne(limited && budget < LockTimeout ? budget : LockTimeout);
                }
                catch (AbandonedMutexException)
                {
                    owned = true; // previous restorer died – we own it now; journal state is still consistent
                    Log.Warn(Src, "Vorherige Wiederherstellung wurde abgebrochen (verwaister Mutex) – setze fort");
                }

                if (!owned)
                {
                    int pending = SafePendingCount(journal);
                    Log.Warn(Src, $"Eine andere Wiederherstellung läuft noch – {pending} Änderung(en) bleiben vorerst offen");
                    messages.Add("Eine andere Wiederherstellung läuft noch. Offene Änderungen werden später zurückgesetzt.");
                    return new RestoreReport(0, pending, messages);
                }
            }
            else
            {
                Log.Warn(Src, "Wiederherstellungs-Mutex nicht verfügbar – fahre ohne prozessübergreifende Sperre fort");
            }

            TimeSpan? deadline = limited ? budget : null;
            return RestoreCore(journal, handlers, messages, budgetClock, deadline, only);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Unerwarteter Fehler bei der Wiederherstellung", ex);
            messages.Add($"Unerwarteter Fehler bei der Wiederherstellung: {ex.Message}");
            return new RestoreReport(0, SafePendingCount(journal), messages);
        }
        finally
        {
            if (owned)
            {
                try { mutex!.ReleaseMutex(); } catch (Exception ex) { Log.Warn(Src, "Mutex-Freigabe fehlgeschlagen", ex); }
            }
            mutex?.Dispose();
        }
    }

    private static RestoreReport RestoreCore(IChangeJournal journal, IEnumerable<IRestoreHandler> handlers, List<string> messages,
        System.Diagnostics.Stopwatch budgetClock, TimeSpan? budget, IReadOnlySet<string>? only)
    {
        try { journal.Reload(); }
        catch (Exception ex) { Log.Warn(Src, "Journal konnte nicht neu geladen werden – verwende Stand im Speicher", ex); }

        IReadOnlyList<JournalEntry> snapshot;
        try { snapshot = journal.Entries; }
        catch (Exception ex)
        {
            Log.Error(Src, "Journal-Einträge nicht lesbar", ex);
            messages.Add("Journal-Einträge konnten nicht gelesen werden.");
            return new RestoreReport(0, 0, messages);
        }

        if (snapshot.Count == 0)
        {
            Log.Info(Src, "Keine offenen Änderungen – nichts wiederherzustellen");
            return new RestoreReport(0, 0, messages);
        }

        var map = BuildHandlerMap(handlers);

        // Tier 0 = persistent (survives reboot) and fast, tier 1 = everything else. Inside each tier reverse creation
        // order; list position breaks ties (the journal keeps insertion order). Restoring the persistent kinds first is
        // always safe – no other kind depends on them – and PowerSettingValue still precedes PowerScheme as before.
        var ordered = snapshot
            .Select((entry, index) => (entry, index))
            .Where(x => x.entry != null && (only == null || only.Contains(x.entry.Id)))
            .OrderBy(x => Tier(x.entry.Kind))
            .ThenByDescending(x => x.entry.CreatedUtc)
            .ThenByDescending(x => x.index)
            .Select(x => x.entry)
            .ToList();

        Log.Info(Src, budget is { } b
            ? $"Starte Wiederherstellung von {ordered.Count} Änderung(en) (Zeitbudget {b.TotalSeconds:0.#} s)"
            : $"Starte Wiederherstellung von {ordered.Count} Änderung(en)");
        int restored = 0, failed = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            var entry = ordered[i];
            string what = Describe(entry);
            string kind = entry.Kind ?? "";

            if (budget is { } limit && budgetClock.Elapsed >= limit)
            {
                int remaining = ordered.Count - i;
                failed += remaining;
                Log.Warn(Src, $"Zeitbudget erschöpft – {remaining} Änderung(en) bleiben im Journal (Watchdog/nächster Start)");
                messages.Add($"Zeitlimit erreicht – {remaining} Änderung(en) werden später zurückgesetzt.");
                break;
            }

            if (!map.TryGetValue(kind, out var handler))
            {
                failed++;
                Log.Warn(Src, $"Kein Handler für Änderungstyp '{kind}' – Eintrag bleibt erhalten: {what} (Id {entry.Id})");
                messages.Add($"Unbekannter Änderungstyp \"{kind}\" – Eintrag bleibt erhalten: {what}");
                continue;
            }

            bool ok;
            try
            {
                ok = handler.Restore(entry);
            }
            catch (Exception ex)
            {
                ok = false;
                Log.Error(Src, $"Handler für '{kind}' hat eine Ausnahme ausgelöst: {what}", ex);
            }

            if (ok)
            {
                try { journal.Remove(entry.Id); }
                catch (Exception ex) { Log.Error(Src, $"Eintrag konnte nicht aus dem Journal entfernt werden: {what}", ex); }
                restored++;
                Log.Info(Src, $"Wiederhergestellt [{kind}]: {what}");
                messages.Add($"Wiederhergestellt: {what}");
            }
            else
            {
                failed++;
                Log.Warn(Src, $"Wiederherstellung fehlgeschlagen [{kind}]: {what} – Eintrag bleibt für erneuten Versuch erhalten");
                messages.Add($"Fehlgeschlagen (wird erneut versucht): {what}");
            }
        }

        Log.Info(Src, $"Wiederherstellung abgeschlossen: {restored} erfolgreich, {failed} fehlgeschlagen/offen");
        return new RestoreReport(restored, failed, messages);
    }

    /// <summary>Restore priority: 0 = changes that persist across a reboot (fast), 1 = session-only changes.</summary>
    private static int Tier(string? kind) =>
        kind is ChangeKinds.PowerSettingValue or ChangeKinds.PowerScheme or ChangeKinds.RegistryValue or ChangeKinds.AdlxChill
            ? 0
            : 1;

    private static Dictionary<string, IRestoreHandler> BuildHandlerMap(IEnumerable<IRestoreHandler> handlers)
    {
        var map = new Dictionary<string, IRestoreHandler>(StringComparer.Ordinal);
        if (handlers == null)
        {
            Log.Warn(Src, "Keine Restore-Handler übergeben");
            return map;
        }

        try
        {
            foreach (var handler in handlers)
            {
                if (handler == null) continue;
                string kind;
                try { kind = handler.Kind ?? ""; }
                catch (Exception ex)
                {
                    Log.Error(Src, $"Restore-Handler {handler.GetType().Name} liefert keinen Kind-Wert", ex);
                    continue;
                }
                if (!map.TryAdd(kind, handler))
                    Log.Warn(Src, $"Doppelter Restore-Handler für '{kind}' ({handler.GetType().Name}) – erster wird verwendet");
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Restore-Handler konnten nicht vollständig erzeugt werden", ex);
        }
        return map;
    }

    /// <summary>
    /// The restore lock. Its name carries the user SID (the journal lives in that user's data dir, so only that user's
    /// processes need to be serialized) and it is created with a DACL for SYSTEM, Administrators and this user only.
    /// Any user can create objects in <c>Global\</c>, so an existing object is used only when its owner is this user,
    /// SYSTEM or Administrators – a mutex squatted by another account (which could otherwise hold it forever and make
    /// every restore time out) is ignored and the session-local name used instead; if that is unusable too, the restore
    /// runs without a cross-process lock rather than not at all.
    /// </summary>
    private static Mutex? CreateRestoreMutex()
    {
        SecurityIdentifier? user;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            user = identity.User;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Benutzerkennung nicht ermittelbar – Wiederherstellung ohne prozessübergreifende Sperre", ex);
            return null;
        }
        if (user == null) return null;

        foreach (string prefix in new[] { GlobalMutexName, LocalMutexName })
        {
            string name = prefix + "." + user.Value;
            try
            {
                var mutex = OpenTrustedMutex(name, user);
                if (mutex != null) return mutex;
            }
            catch (Exception ex)
            {
                Log.Debug(Src, $"Wiederherstellungs-Mutex '{name}' nicht verfügbar ({ex.GetType().Name}: {ex.Message})");
            }
        }
        return null;
    }

    /// <summary>Creates/opens the named mutex with a restrictive DACL; null when an existing object has a foreign owner.</summary>
    private static Mutex? OpenTrustedMutex(string name, SecurityIdentifier user)
    {
        string sddl = $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{user.Value})";
        if (!RestoreNative.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr sd, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        IntPtr handle;
        try
        {
            var sa = new RestoreNative.SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<RestoreNative.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = 0
            };
            handle = RestoreNative.CreateMutexExW(ref sa, name, 0, RestoreNative.MUTEX_ALL_ACCESS);
            if (handle == IntPtr.Zero)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            RestoreNative.LocalFree(sd);
        }

        var safe = new SafeWaitHandle(handle, ownsHandle: true);
        try
        {
            SecurityIdentifier? owner = GetOwner(safe);
            bool trusted = owner != null &&
                           (owner.Equals(user) ||
                            owner.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                            owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
            if (!trusted)
            {
                Log.Warn(Src, $"Wiederherstellungs-Mutex '{name}' gehört einem fremden Konto ({owner?.Value ?? "?"}) – wird nicht verwendet");
                safe.Dispose();
                return null;
            }

            var mutex = new Mutex(false); // unnamed wrapper object; its handle is swapped for the verified one
            mutex.SafeWaitHandle.Dispose();
            mutex.SafeWaitHandle = safe;
            return mutex;
        }
        catch
        {
            safe.Dispose();
            throw;
        }
    }

    private static SecurityIdentifier? GetOwner(SafeWaitHandle handle)
    {
        uint rc = RestoreNative.GetSecurityInfo(handle, RestoreNative.SE_KERNEL_OBJECT, RestoreNative.OWNER_SECURITY_INFORMATION,
            out IntPtr owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out IntPtr sd);
        if (rc != 0) return null;
        try
        {
            return owner == IntPtr.Zero ? null : new SecurityIdentifier(owner);
        }
        finally
        {
            RestoreNative.LocalFree(sd);
        }
    }

    private static class RestoreNative
    {
        public const uint MUTEX_ALL_ACCESS = 0x001F0001;
        public const int SE_KERNEL_OBJECT = 6;
        public const uint OWNER_SECURITY_INFORMATION = 0x00000001;

        [StructLayout(LayoutKind.Sequential)]
        public struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor,
            uint stringSdRevision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        public static extern IntPtr CreateMutexExW(ref SECURITY_ATTRIBUTES attributes, string name, uint flags, uint desiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern uint GetSecurityInfo(SafeHandle handle, int objectType, uint securityInfo, out IntPtr owner,
            IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern IntPtr LocalFree(IntPtr mem);
    }

    private static int SafePendingCount(IChangeJournal journal)
    {
        try { return journal.Entries.Count; } catch { return 0; }
    }

    private static string Describe(JournalEntry entry) =>
        string.IsNullOrWhiteSpace(entry.Description) ? (entry.Kind ?? "?") : entry.Description;
}
