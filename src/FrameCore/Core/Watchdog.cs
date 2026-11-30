using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FrameCore.Core;

/// <summary>
/// Out-of-process safety net. The boosting app spawns a hidden copy of itself (<c>--watchdog &lt;pid&gt;</c>) that waits
/// for the app to exit – normally or by crash/kill – and then reverts every journal entry that is still pending.
/// It never restores while the parent is alive. The parent is identified by pid + creation time (not by exe path).
/// </summary>
public static class Watchdog
{
    private const string Src = "Watchdog";
    internal const string Argument = "--watchdog";
    /// <summary>Internal argument of the short-lived launcher process that starts the real watchdog.</summary>
    internal const string LauncherArgument = "--spawn-watchdog";
    private const int MaxRetries = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StartupConfirmTimeout = TimeSpan.FromSeconds(10); // two process starts

    /// <summary>Single-instance mutex of the main app (same name as in App.xaml.cs).</summary>
    private const string AppInstanceMutexName = @"Local\47FrameCore.App";

    internal static string MutexNameFor(int parentPid) => @"Local\47FrameCore.Watchdog." + parentPid;

    /// <summary>
    /// Starts <c>Environment.ProcessPath --watchdog &lt;parentPid&gt; &lt;parentCreationTime&gt;</c> hidden (inherits
    /// elevation) through a short-lived launcher copy (<c>--spawn-watchdog</c>). The creation time (FILETIME) lets the
    /// watchdog identify the parent by pid + start time instead of by executable path. Returns true if a watchdog was
    /// started or one is already watching this parent.
    /// </summary>
    /// <remarks>
    /// Launcher and watchdog are created with <c>CREATE_BREAKAWAY_FROM_JOB</c> so that a job object the app runs in
    /// (launcher, terminal, debugger – often with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) does not take the watchdog down with
    /// the app. If the job forbids breakaway (ERROR_ACCESS_DENIED) they are started inside the job (logged).
    /// Because the launcher exits right after starting the watchdog, the watchdog's parent is dead: "End process tree"
    /// (Task Manager) and <c>taskkill /T</c> walk the parent-pid lineage and therefore no longer reach it.
    /// </remarks>
    public static bool SpawnFor(int parentPid)
    {
        try
        {
            if (parentPid <= 0)
            {
                Log.Error(Src, $"Ungültige Eltern-PID {parentPid}");
                return false;
            }

            if (IsWatching(parentPid))
            {
                Log.Info(Src, $"Watchdog für Prozess {parentPid} läuft bereits");
                return true;
            }

            long parentStart = ProcessIdentity.GetStartTime(parentPid);
            if (parentStart == 0)
                Log.Warn(Src, $"Startzeit von Prozess {parentPid} nicht ermittelbar – Watchdog prüft die Identität über die Programmdatei");

            // Two-step start: a short-lived launcher copy (--spawn-watchdog) starts the real watchdog and exits at once.
            // The watchdog's parent is then dead, so "End process tree" / taskkill /T on the app no longer reach it.
            string launcherArgs = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} {1} {2}", LauncherArgument, parentPid, parentStart);
            if (!Elevation.TryBuildSelfLaunch(launcherArgs, out string fileName, out string args))
            {
                Log.Error(Src, "Pfad der eigenen Programmdatei unbekannt – Watchdog kann nicht gestartet werden");
                return false;
            }

            if (!StartDetached(fileName, args, "Watchdog-Starter", out SafeProcessHandle launcher, out int launcherPid))
                return false;

            using (launcher)
            {
                // Confirm the watchdog came up (it creates its mutex right after startup). The launcher's exit is NOT the
                // watchdog's exit: on success the launcher's exit code is the watchdog's pid.
                var sw = Stopwatch.StartNew();
                bool launcherExited = false;
                int watchdogPid = 0;
                SafeProcessHandle? watchdog = null;
                try
                {
                    while (sw.Elapsed < StartupConfirmTimeout)
                    {
                        if (IsWatching(parentPid))
                        {
                            Log.Info(Src, $"Watchdog gestartet{(watchdogPid > 0 ? $" (PID {watchdogPid})" : "")} – überwacht Prozess {parentPid}");
                            return true;
                        }

                        if (!launcherExited)
                        {
                            if (WatchdogNative.WaitForSingleObject(launcher, 50) != WatchdogNative.WAIT_OBJECT_0) continue;
                            launcherExited = true;
                            int code = WatchdogNative.GetExitCodeProcess(launcher, out uint exitCode) ? unchecked((int)exitCode) : -1;
                            if (code <= 0)
                            {
                                if (IsWatching(parentPid)) return true;
                                Log.Error(Src, $"Watchdog-Starter (PID {launcherPid}) konnte den Watchdog nicht starten (Exitcode {code})");
                                return false;
                            }
                            watchdogPid = code;
                            watchdog = WatchdogNative.OpenProcess(WatchdogNative.SYNCHRONIZE | WatchdogNative.PROCESS_QUERY_LIMITED_INFORMATION,
                                false, watchdogPid);
                            if (watchdog.IsInvalid) { watchdog.Dispose(); watchdog = null; }
                            continue;
                        }

                        if (watchdog != null)
                        {
                            if (WatchdogNative.WaitForSingleObject(watchdog, 50) == WatchdogNative.WAIT_OBJECT_0)
                            {
                                int code = WatchdogNative.GetExitCodeProcess(watchdog, out uint exitCode) ? unchecked((int)exitCode) : -1;
                                // Exit code 0 right away can only mean "another watchdog already owns this parent".
                                if (code == 0 && IsWatching(parentPid)) return true;
                                Log.Error(Src, $"Watchdog-Prozess (PID {watchdogPid}) wurde sofort beendet (Exitcode {code})");
                                return false;
                            }
                        }
                        else
                        {
                            Thread.Sleep(50);
                        }
                    }
                }
                finally
                {
                    watchdog?.Dispose();
                }

                if (!launcherExited)
                {
                    Log.Warn(Src, $"Watchdog-Starter (PID {launcherPid}) reagiert nicht – Watchdog-Bereitschaft nicht bestätigt");
                    return false;
                }
                Log.Warn(Src, $"Watchdog (PID {watchdogPid}) gestartet, Bereitschaft nicht bestätigt – läuft aber");
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Watchdog konnte nicht gestartet werden", ex);
            return false;
        }
    }

    /// <summary>
    /// Entry of the short-lived launcher process (<c>--spawn-watchdog &lt;pid&gt; &lt;start&gt;</c>): starts the real
    /// <c>--watchdog</c> process detached (breakaway from the job, no window) and returns at once. The returned value is
    /// the process exit code: the watchdog's pid on success, -1 on failure.
    /// </summary>
    public static int RunLauncher(int parentPid, long parentStartTime)
    {
        try
        {
            if (parentPid <= 0) return -1;
            string watchdogArgs = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} {1} {2}", Argument, parentPid, parentStartTime);
            if (!Elevation.TryBuildSelfLaunch(watchdogArgs, out string fileName, out string args))
            {
                Log.Error(Src, "Pfad der eigenen Programmdatei unbekannt – Watchdog kann nicht gestartet werden");
                return -1;
            }
            if (!StartDetached(fileName, args, "Watchdog", out SafeProcessHandle process, out int pid)) return -1;
            process.Dispose();
            return pid;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Watchdog-Starter fehlgeschlagen", ex);
            return -1;
        }
    }

    /// <summary>
    /// CreateProcessW with CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB; falls back to a start without breakaway when the
    /// current job does not allow it. Returns the process handle (caller disposes) and pid.
    /// </summary>
    private static bool StartDetached(string fileName, string args, string what, out SafeProcessHandle process, out int pid)
    {
        process = new SafeProcessHandle();
        pid = 0;

        bool inJob = false;
        try
        {
            if (!WatchdogNative.IsProcessInJob(WatchdogNative.GetCurrentProcess(), IntPtr.Zero, out inJob))
                inJob = true; // unknown → try breakaway anyway (harmless when not in a job)
        }
        catch
        {
            inJob = true;
        }

        uint baseFlags = WatchdogNative.CREATE_NO_WINDOW;
        if (TryCreateProcess(fileName, args, baseFlags | WatchdogNative.CREATE_BREAKAWAY_FROM_JOB, out process, out pid, out int err))
        {
            Log.Info(Src, inJob
                ? $"{what} (PID {pid}) aus dem Job-Objekt gelöst gestartet (CREATE_BREAKAWAY_FROM_JOB)"
                : $"{what} (PID {pid}) gestartet – kein Job-Objekt");
            return true;
        }

        if (err != WatchdogNative.ERROR_ACCESS_DENIED)
        {
            Log.Error(Src, $"{what}-Prozess konnte nicht gestartet werden (CreateProcess-Fehler {err})");
            return false;
        }

        Log.Warn(Src, $"Job-Objekt erlaubt kein Herauslösen (Zugriff verweigert) – {what} wird innerhalb des Jobs gestartet; " +
                      "wird der Job beendet, endet auch der Watchdog (Wiederherstellung dann beim nächsten Start)");
        if (TryCreateProcess(fileName, args, baseFlags, out process, out pid, out err))
        {
            Log.Info(Src, $"{what} (PID {pid}) ohne Job-Breakaway gestartet");
            return true;
        }

        Log.Error(Src, $"{what}-Prozess konnte nicht gestartet werden (CreateProcess-Fehler {err})");
        return false;
    }

    private static bool TryCreateProcess(string fileName, string args, uint flags, out SafeProcessHandle process, out int pid,
        out int error)
    {
        process = new SafeProcessHandle();
        pid = 0;
        error = 0;

        // lpCommandLine must be a writable buffer; argv[0] is the quoted program path.
        var commandLine = new System.Text.StringBuilder(
            string.IsNullOrEmpty(args) ? $"\"{fileName}\"" : $"\"{fileName}\" {args}");

        var si = new WatchdogNative.STARTUPINFOW
        {
            cb = Marshal.SizeOf<WatchdogNative.STARTUPINFOW>(),
            dwFlags = WatchdogNative.STARTF_USESHOWWINDOW,
            wShowWindow = WatchdogNative.SW_HIDE
        };

        string? workDir = string.IsNullOrEmpty(AppContext.BaseDirectory) ? null : AppContext.BaseDirectory;
        if (!WatchdogNative.CreateProcessW(fileName, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero,
                workDir, ref si, out var pi))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        if (pi.hThread != IntPtr.Zero) WatchdogNative.CloseHandle(pi.hThread);
        process = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
        pid = pi.dwProcessId;
        return true;
    }

    /// <summary>
    /// Watchdog main loop (runs in the <c>--watchdog</c> process) without a known parent creation time.
    /// Prefer <see cref="Run(int, long, IChangeJournal, Func{IEnumerable{IRestoreHandler}})"/>.
    /// </summary>
    public static int Run(int parentPid, IChangeJournal journal, Func<IEnumerable<IRestoreHandler>> handlerFactory) =>
        Run(parentPid, 0, journal, handlerFactory);

    /// <summary>
    /// Watchdog main loop (runs in the <c>--watchdog</c> process). Waits for the parent (identified by pid + creation
    /// FILETIME <paramref name="parentStartTime"/>, 0 = unknown) to exit, then restores all pending entries (retrying
    /// failed ones up to 3× with a 2 s pause) and stops orphaned ETW sessions (frame capture, kernel analysis). Returns the process exit
    /// code: 0 = nothing left to restore, 1 = entries remain, 2 = error.
    /// </summary>
    public static int Run(int parentPid, long parentStartTime, IChangeJournal journal, Func<IEnumerable<IRestoreHandler>> handlerFactory)
    {
        if (parentPid <= 0 || parentPid == Environment.ProcessId || journal == null || handlerFactory == null)
        {
            Log.Error(Src, $"Ungültiger Watchdog-Aufruf (Eltern-PID {parentPid})");
            return 2;
        }

        Mutex? mutex = null;
        bool owned = false;
        try
        {
            try
            {
                mutex = new Mutex(true, MutexNameFor(parentPid), out bool createdNew);
                owned = createdNew;
                if (!owned)
                {
                    try { owned = mutex.WaitOne(0); }
                    catch (AbandonedMutexException) { owned = true; } // previous watchdog died
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Watchdog-Mutex nicht verfügbar – fahre ohne Einzelinstanz-Schutz fort", ex);
            }

            if (mutex != null && !owned)
            {
                Log.Info(Src, $"Ein anderer Watchdog überwacht Prozess {parentPid} bereits – beende");
                return 0;
            }

            Log.Info(Src, parentStartTime != 0
                ? $"Watchdog aktiv – überwacht Prozess {parentPid} (Startzeit {parentStartTime})"
                : $"Watchdog aktiv – überwacht Prozess {parentPid}");
            WaitForParentExit(parentPid, parentStartTime);
            Log.Info(Src, $"Prozess {parentPid} ist beendet – prüfe offene Änderungen");

            try
            {
                return RestoreAfterParentExit(parentPid, parentStartTime, journal, handlerFactory);
            }
            finally
            {
                // ETW real-time sessions (frame capture, kernel scheduler analysis) outlive a killed/crashed app; they are
                // not journaled, so clean them up here.
                StopOrphanedEtwSessions();
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Watchdog-Fehler", ex);
            return 2;
        }
        finally
        {
            if (owned)
            {
                try { mutex!.ReleaseMutex(); } catch { /* ignore */ }
            }
            mutex?.Dispose();
        }
    }

    private static int RestoreAfterParentExit(int parentPid, long parentStartTime, IChangeJournal journal,
        Func<IEnumerable<IRestoreHandler>> handlerFactory)
    {
        // The app is gone: if it showed its overlay through RTSS, take the text out of RTSS' OSD (our slot only).
        try
        {
            if (new FrameCore.Overlay.RtssOsdClient().Release()) Log.Info(Src, "RTSS-Overlay-Eintrag der beendeten App entfernt");
        }
        catch (Exception ex) { Log.Warn(Src, "RTSS-Overlay-Eintrag konnte nicht entfernt werden", ex); }

        var scoped = new ParentScopedJournal(journal, parentPid, parentStartTime);
        scoped.Reload();
        if (!scoped.HasPendingEntries)
        {
            Log.Info(Src, "Keine offenen Änderungen – Sitzung wurde sauber beendet");
            return 0;
        }

        List<IRestoreHandler> handlers;
        try
        {
            handlers = (handlerFactory() ?? Enumerable.Empty<IRestoreHandler>()).Where(h => h != null).ToList();
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Restore-Handler konnten nicht erzeugt werden – Änderungen bleiben im Journal", ex);
            return 2;
        }

        Log.Warn(Src, $"{scoped.Entries.Count} offene Änderung(en) nach Ende von Prozess {parentPid} – starte Wiederherstellung");
        var knownKinds = new HashSet<string>(handlers.Select(SafeKind).OfType<string>(), StringComparer.Ordinal);

        for (int attempt = 0; ; attempt++)
        {
            var report = RestoreCoordinator.RestoreAll(scoped, handlers);
            Log.Info(Src, $"Durchgang {attempt + 1}: {report.Restored} wiederhergestellt, {report.Failed} offen");

            if (!scoped.HasPendingEntries) return 0;

            bool retryable = scoped.Entries.Any(e => knownKinds.Contains(e.Kind ?? ""));
            if (!retryable || attempt >= MaxRetries) break;
            Thread.Sleep(RetryDelay);
        }

        Log.Error(Src, $"{scoped.Entries.Count} Änderung(en) konnten nicht wiederhergestellt werden – bleiben im Journal für den nächsten App-Start");
        return 1;
    }

    /// <summary>
    /// Stops the ETW sessions (frame capture + kernel scheduler analysis) left behind by the dead parent. Skipped when
    /// another app instance is running (it may own live sessions of the same names and cleans up stale ones itself) or
    /// without admin rights.
    /// </summary>
    private static void StopOrphanedEtwSessions()
    {
        try
        {
            if (!Elevation.IsElevated) return;
            if (IsAppInstanceRunning())
            {
                Log.Info(Src, "Eine andere App-Instanz läuft – deren ETW-Sitzungen werden nicht angetastet");
                return;
            }
            FrameCore.Monitoring.EtwSessionCleanup.StopStaleSessions();
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Verwaiste ETW-Sitzungen konnten nicht beendet werden", ex);
        }
    }

    /// <summary>True when a (new) main app instance holds the single-instance mutex. The dead parent's handle is gone.</summary>
    private static bool IsAppInstanceRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(AppInstanceMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists, created by a process with a different integrity level
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ parent wait

    private static void WaitForParentExit(int parentPid, long parentStartTime)
    {
        using var handle = WatchdogNative.OpenProcess(
            WatchdogNative.SYNCHRONIZE | WatchdogNative.PROCESS_QUERY_LIMITED_INFORMATION, false, parentPid);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == WatchdogNative.ERROR_INVALID_PARAMETER)
            {
                Log.Info(Src, $"Prozess {parentPid} existiert nicht mehr");
                return;
            }
            // The process exists but cannot be opened (e.g. access denied) – never restore while it may be alive.
            Log.Warn(Src, $"OpenProcess({parentPid}) fehlgeschlagen (Fehler {err}) – überwache per Abfrage");
            PollUntilGone(parentPid, parentStartTime);
            return;
        }

        // Identity check on the very handle we are going to wait on (no race between check and wait).
        if (IsDifferentProcess(handle, parentStartTime))
        {
            Log.Info(Src, $"PID {parentPid} gehört inzwischen zu einem anderen Prozess – ursprünglicher Prozess ist beendet");
            return;
        }

        uint result = WatchdogNative.WaitForSingleObject(handle, WatchdogNative.INFINITE);
        if (result == WatchdogNative.WAIT_OBJECT_0) return;

        Log.Warn(Src, $"WaitForSingleObject lieferte {result:X} (Fehler {Marshal.GetLastWin32Error()}) – überwache per Abfrage");
        PollUntilGone(parentPid, parentStartTime);
    }

    /// <summary>
    /// True only when the opened process is provably NOT our parent (pid recycled). Primary check: creation time of the
    /// handle vs. the parent's creation time passed on the command line. Fallback (start time unknown): the resolved image
    /// file of the process vs. our own resolved image file (both via QueryFullProcessImageNameW, compared by file identity
    /// where possible – junctions, symlinks and 8.3 names therefore match). Any uncertainty → "same process", so the
    /// watchdog never restores while the parent may still be alive.
    /// </summary>
    private static bool IsDifferentProcess(SafeProcessHandle handle, long parentStartTime)
    {
        try
        {
            if (parentStartTime != 0 &&
                WatchdogNative.GetProcessTimes(handle, out long creation, out _, out _, out _))
            {
                return creation != parentStartTime;
            }

            string? other = QueryImagePath(handle);
            string? own = null;
            using (var self = WatchdogNative.OpenProcess(WatchdogNative.PROCESS_QUERY_LIMITED_INFORMATION, false, Environment.ProcessId))
            {
                if (!self.IsInvalid) own = QueryImagePath(self);
            }
            if (string.IsNullOrEmpty(other) || string.IsNullOrEmpty(own)) return false; // unknown → assume same

            bool? sameFile = IsSameFile(other, own);
            if (sameFile.HasValue) return !sameFile.Value;
            return !string.Equals(Path.GetFullPath(other), Path.GetFullPath(own), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? QueryImagePath(SafeProcessHandle handle)
    {
        var buffer = new char[32768];
        uint size = (uint)buffer.Length;
        return WatchdogNative.QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
    }

    /// <summary>Compares volume serial + file index of two files; null when either cannot be queried.</summary>
    private static bool? IsSameFile(string a, string b)
    {
        if (!TryGetFileId(a, out var idA) || !TryGetFileId(b, out var idB)) return null;
        return idA == idB;
    }

    private static bool TryGetFileId(string path, out (uint Volume, uint High, uint Low) id)
    {
        id = default;
        try
        {
            using var file = WatchdogNative.CreateFileW(path, 0 /* query attributes only */,
                WatchdogNative.FILE_SHARE_READ | WatchdogNative.FILE_SHARE_WRITE | WatchdogNative.FILE_SHARE_DELETE,
                IntPtr.Zero, WatchdogNative.OPEN_EXISTING, WatchdogNative.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (file.IsInvalid) return false;
            if (!WatchdogNative.GetFileInformationByHandle(file, out var info)) return false;
            id = (info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void PollUntilGone(int parentPid, long parentStartTime)
    {
        string ownName = "";
        try
        {
            using var self = Process.GetCurrentProcess();
            ownName = self.ProcessName;
        }
        catch { /* ignore – then only existence is checked */ }

        while (true)
        {
            try
            {
                using var p = Process.GetProcessById(parentPid); // throws ArgumentException when not running

                // Creation time is authoritative when it can be read; 0 = not queryable (e.g. access denied) → name check.
                long current = parentStartTime != 0 ? ProcessIdentity.GetStartTime(parentPid) : 0;
                if (current != 0)
                {
                    if (current != parentStartTime) return; // pid recycled
                }
                else if (!string.IsNullOrEmpty(ownName) &&
                         !string.Equals(p.ProcessName, ownName, StringComparison.OrdinalIgnoreCase))
                {
                    return; // pid recycled by another program
                }
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Debug(Src, $"Prozessabfrage fehlgeschlagen: {ex.Message}");
            }
            Thread.Sleep(PollInterval);
        }
    }

    // ------------------------------------------------------------------ helpers

    internal static bool IsWatching(int parentPid)
    {
        try
        {
            if (Mutex.TryOpenExisting(MutexNameFor(parentPid), out var existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists, but owned by a process with a different integrity level
        }
        catch
        {
            return false;
        }
    }

    private static string? SafeKind(IRestoreHandler h)
    {
        try { return h.Kind; } catch { return null; }
    }

    /// <summary>
    /// True when the watchdog of the dead parent (<paramref name="parentPid"/>, creation time
    /// <paramref name="parentStartTime"/>, 0 = unknown) may revert <paramref name="entry"/>. An entry is the parent's only
    /// when pid AND creation time match: a new instance that got the recycled pid records its own (later) creation time
    /// and its live changes must never be reverted. Every other entry is included only when its owner is provably no
    /// longer running (or when it carries no owner information).
    /// </summary>
    internal static bool IsRestorableAfterParentExit(JournalEntry? entry, int parentPid, long parentStartTime)
    {
        if (entry == null) return false;
        if (!ChangeJournal.TryGetOwner(entry, out int ownerPid, out long ownerStart)) return true;
        if (ownerPid == parentPid && (parentStartTime == 0 || ownerStart == parentStartTime)) return true;
        return !ProcessIdentity.IsSameProcess(ownerPid, ownerStart); // owner dead → ours to restore
    }

    /// <summary>
    /// Journal view that hides entries owned by another process that is still alive (e.g. a new app instance that
    /// started boosting right after the parent died, possibly under the parent's recycled pid) – the watchdog must only
    /// revert the parent's (dead) changes. Entries without owner information are included.
    /// </summary>
    private sealed class ParentScopedJournal : IChangeJournal
    {
        private readonly IChangeJournal _inner;
        private readonly int _parentPid;
        private readonly long _parentStartTime;

        public ParentScopedJournal(IChangeJournal inner, int parentPid, long parentStartTime)
        {
            _inner = inner;
            _parentPid = parentPid;
            _parentStartTime = parentStartTime;
        }

        public string FilePath => _inner.FilePath;
        public IReadOnlyList<JournalEntry> Entries =>
            _inner.Entries.Where(e => IsRestorableAfterParentExit(e, _parentPid, _parentStartTime)).ToList();
        public bool HasPendingEntries => Entries.Count > 0;
        public JournalEntry Record(string kind, string description, IDictionary<string, string> data) =>
            _inner.Record(kind, description, data);
        public void Remove(string entryId) => _inner.Remove(entryId);
        public void Reload() => _inner.Reload();
    }

    private static class WatchdogNative
    {
        public const uint SYNCHRONIZE = 0x00100000;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint INFINITE = 0xFFFFFFFF;
        public const uint WAIT_OBJECT_0 = 0;
        public const int ERROR_INVALID_PARAMETER = 87;
        public const int ERROR_ACCESS_DENIED = 5;

        public const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
        public const uint CREATE_NO_WINDOW = 0x08000000;
        public const int STARTF_USESHOWWINDOW = 0x00000001;
        public const short SW_HIDE = 0;

        public const uint FILE_SHARE_READ = 0x1;
        public const uint FILE_SHARE_WRITE = 0x2;
        public const uint FILE_SHARE_DELETE = 0x4;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        // FILETIME members are 4-byte aligned in the native struct → Pack = 4 keeps the 52-byte layout.
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public long ftCreationTime;
            public long ftLastAccessTime;
            public long ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageNameW(SafeProcessHandle hProcess, uint dwFlags,
            [Out] char[] lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(SafeProcessHandle hProcess, out long lpCreationTime, out long lpExitTime,
            out long lpKernelTime, out long lpUserTime);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcessW(string? lpApplicationName, System.Text.StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern IntPtr GetCurrentProcess(); // pseudo handle, must not be closed

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsProcessInJob(IntPtr processHandle, IntPtr jobHandle,
            [MarshalAs(UnmanagedType.Bool)] out bool result);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        public static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);
    }
}
