using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Update;

/// <summary>
/// <c>--update-helper &lt;plan&gt;</c> mode. Runs in two phases of the same executable:
/// <list type="number">
/// <item><b>Stage</b> (started from the install dir, elevated for per-machine installs): validates the plan against its
///   own location, re-verifies manifest signature + installer hash, copies itself and the installer to a staging folder
///   (inside the install dir for per-machine installs – inherits the admin-only ACL of Program Files – otherwise below
///   %LOCALAPPDATA%) and starts that copy. Nothing the elevated part executes ever comes from a user-writable place.</item>
/// <item><b>Install</b> (runs from the staging copy so every installed file can be replaced): waits for the app to exit,
///   backs up the install dir (with per-file SHA-256; elevated: below the admin-only staging root of the install dir,
///   otherwise %LOCALAPPDATA%\47ZenkaiBooster\rollback), re-checks that the version on disk is older than the one to
///   install, runs the verified Inno Setup installer silently, checks the installed version, starts it un-elevated with <c>--post-update</c> and waits for its health marker. Any failure:
///   kill the new instance, restore the backup (hash-checked), start the old version with <c>--update-failed</c>.</item>
/// </list>
/// Everything is logged (source "Updater"); the installer writes its own log next to ours.
/// </summary>
public static class UpdateHelper
{
    public const string Argument = "--update-helper";
    private const string Src = "Updater";

    public const int ExitSuccess = 0;
    public const int ExitFailedRolledBack = 1;
    public const int ExitInvalid = 2;
    public const int ExitRollbackFailed = 3;

    /// <summary>Entry point for App.xaml.cs. Blocking – call on a worker thread. Never throws.</summary>
    public static int Run(string planPath, IProgress<string>? status) => Run(planPath, new HelperOptions(), status);

    internal static int Run(string planPath, HelperOptions opt, IProgress<string>? status)
    {
        UpdatePlan plan;
        try
        {
            planPath = Path.GetFullPath(planPath);
            plan = UpdatePlan.Load(planPath);
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Update-Plan ungültig – Update nicht möglich", ex);
            return ExitInvalid;
        }

        string self = UpdatePaths.NormalizeDir(AppContext.BaseDirectory);
        bool installPhase = plan.StagingDir != null && UpdatePaths.SameDir(plan.StagingDir, self) && UpdatePaths.IsInside(planPath, self);
        Log.Info(Src, $"Update-Helfer ({(installPhase ? "Installation" : "Vorbereitung")}) v{plan.OldVersion} → {plan.NewVersion}, " +
                      $"Administrator: {(Elevation.IsElevated ? "ja" : "nein")}, Ordner {self}");
        return installPhase ? RunInstallPhase(plan, opt, status) : RunStagePhase(plan, opt, status);
    }

    // =============================================================================================== stage phase

    private static int RunStagePhase(UpdatePlan plan, HelperOptions opt, IProgress<string>? status)
    {
        string installDir = UpdatePaths.CurrentInstallDir;
        string? staging = null;
        try
        {
            status?.Report("Update wird vorbereitet …");
            if (!UpdatePaths.SameDir(plan.InstallDir, installDir))
                throw new UpdateException("Der Update-Plan gehört zu einer anderen Installation.");
            ValidateDataDir(plan.DataDir);

            var manifest = plan.VerifyManifest(opt.TrustedKeys, opt.CurrentVersion);
            if (!FileHash.Matches(plan.InstallerPath, manifest.Installer.Size, manifest.Installer.Sha256))
                throw new UpdateVerificationException("Der Installer stimmt nicht mit dem signierten Manifest überein.");

            // The plan file lies in a user-writable folder: everything that decides where an elevated helper stages and
            // runs its copy is derived here, not taken from the plan.
            var kind = InstallLocator.Detect(installDir);
            if (kind == InstallKind.Portable)
                throw new UpdateException("Diese Kopie ist nicht über das Setup installiert – bitte manuell aktualisieren.");
            bool adminOnly = Elevation.IsElevated;
            if (adminOnly && kind != InstallKind.PerMachine)
                throw new UpdateException("Eine Installation für den aktuellen Benutzer wird nicht mit Administratorrechten aktualisiert. " +
                                          "Bitte 47 ZENKAI BOOSTER ohne Administratorrechte starten und das Update erneut versuchen.");
            plan.PerUser = kind == InstallKind.PerUser;
            plan.OldVersion = opt.CurrentVersion;

            string root = adminOnly
                ? Path.Combine(installDir, UpdatePaths.InstallDirStagingFolder)
                : UpdatePaths.UserStagingRoot(plan.DataDir);
            staging = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            if (adminOnly) TryHide(root);

            long copied = 0;
            foreach (string file in EnumerateInstallFiles(installDir))
            {
                string rel = Path.GetRelativePath(installDir, file);
                if (Path.GetFileName(rel).StartsWith("unins", StringComparison.OrdinalIgnoreCase) && !rel.Contains(Path.DirectorySeparatorChar))
                    continue; // the uninstaller is not needed to run the helper
                string dest = Path.Combine(staging, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, true);
                copied += new FileInfo(file).Length;
            }

            string stagedInstaller = Path.Combine(staging, "installer", manifest.Installer.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(stagedInstaller)!);
            File.Copy(plan.InstallerPath, stagedInstaller, true);
            if (!FileHash.Matches(stagedInstaller, manifest.Installer.Size, manifest.Installer.Sha256))
                throw new UpdateVerificationException("Die Kopie des Installers ist beschädigt.");

            plan.InstallerPath = stagedInstaller;
            plan.StagingDir = staging;
            string stagedPlan = Path.Combine(staging, UpdatePaths.PlanFileName);
            plan.Save(stagedPlan);

            using var p = ProcessLauncher.StartDirect(Path.Combine(staging, UpdatePaths.AppExeName),
                new[] { Argument, stagedPlan }, staging);
            if (p == null) throw new UpdateException("Die Kopie des Update-Helfers konnte nicht gestartet werden.");
            Log.Info(Src, $"Update-Helfer nach '{staging}' kopiert ({copied / 1048576.0:0.0} MB) und gestartet (PID {p.Id})");
            return ExitSuccess;
        }
        catch (Exception ex)
        {
            string reason = ex is UpdateException ? ex.Message : "Vorbereitung des Updates fehlgeschlagen: " + ex.Message;
            Log.Error(Src, "Vorbereitung fehlgeschlagen: " + reason, ex);
            // The staged copy was not started – remove it (it may hold a full copy of the install dir).
            if (staging != null) TryDeleteDir(staging);
            // Nothing was changed yet – just bring the old version back with an explanation.
            ProcessLauncher.WaitForExit(plan.AppPid, plan.AppStartTime, opt.AppExitTimeout);
            LaunchOld(installDir, reason, opt);
            return ex is UpdateVerificationException ? ExitInvalid : ExitFailedRolledBack;
        }
    }

    // =============================================================================================== install phase

    /// <summary>Install phase. Internal for tests (they pass a temp install dir, a fake installer and a launcher hook).</summary>
    internal static int RunInstallPhase(UpdatePlan plan, HelperOptions opt, IProgress<string>? status)
    {
        Mutex? helperMutex = null;
        bool ownsMutex = false;
        string installDir = UpdatePaths.NormalizeDir(plan.InstallDir);
        InstallBackup? backup = null;
        Process? newApp = null;
        string? failure = null;
        bool elevated = Elevation.IsElevated;
        List<string> markers = HealthMarkerPaths(plan, elevated);

        try
        {
            helperMutex = new Mutex(false, UpdatePaths.HelperMutexName);
            try { ownsMutex = helperMutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex) throw new UpdateException("Ein anderes Update läuft bereits.");

            ValidateDataDir(plan.DataDir);
            if (!File.Exists(Path.Combine(installDir, UpdatePaths.AppExeName)))
                throw new UpdateException($"Installationsordner ungültig: {installDir}");

            // With administrator rights nothing is written to or deleted from the user-writable data dir (backup, setup
            // log, old backups) – a non-admin could redirect those operations with junctions. The admin-only staging root
            // inside the install dir is used instead.
            string adminRoot = Path.Combine(installDir, UpdatePaths.InstallDirStagingFolder);
            if (elevated && (plan.StagingDir == null || !UpdatePaths.IsInside(plan.StagingDir, adminRoot)))
                throw new UpdateException("Der Update-Helfer läuft mit Administratorrechten außerhalb des geschützten Installationsordners.");

            // 1. trust: signature, version, installer hash (again – this is the copy that will run). The installer stays
            // opened without write/delete sharing until setup has finished, so the verified bytes are the executed bytes.
            status?.Report("Signatur wird geprüft …");
            var manifest = plan.VerifyManifest(opt.TrustedKeys, opt.CurrentVersion);
            using var installerLock = FileHash.OpenLockedIfMatches(plan.InstallerPath, manifest.Installer.Size, manifest.Installer.Sha256)
                                      ?? throw new UpdateVerificationException("Der Installer stimmt nicht mit dem signierten Manifest überein.");
            Log.Info(Src, $"Manifest-Signatur und Installer-Prüfsumme gültig ({manifest.Installer.Sha256})");

            // 2. wait for the old app (it restores an active boost before exiting) and its helper processes
            status?.Report("Warte auf das Beenden von 47 ZENKAI BOOSTER …");
            if (!ProcessLauncher.WaitForExit(plan.AppPid, plan.AppStartTime, opt.AppExitTimeout))
            {
                // The old app is still running – nothing has been changed, so do not relaunch it.
                Log.Error(Src, $"Alte Version (PID {plan.AppPid}) wurde nicht beendet – Update abgebrochen");
                return ExitFailedRolledBack;
            }
            WaitForInstallDirProcesses(installDir, opt.OtherProcessesTimeout, kill: false);

            // 3. backup
            status?.Report("Sicherung der aktuellen Version …");
            string rollbackRoot = elevated ? UpdatePaths.AdminRollbackDir(installDir) : UpdatePaths.RollbackDir(plan.DataDir);
            string backupDir = Path.Combine(rollbackRoot, plan.OldVersion);
            backup = InstallBackup.Create(installDir, backupDir);
            Log.Info(Src, $"Sicherung erstellt: {backup.Files.Count} Dateien ({backup.TotalBytes / 1048576.0:0.0} MB) in '{backupDir}'");

            // 4. last check before anything is changed: the version on disk right now (it may have been replaced since the
            // plan was written, e.g. by a manual install) must be older than the one about to be installed.
            string appExe = Path.Combine(installDir, UpdatePaths.AppExeName);
            EnsureInstallIsUpgrade(opt.ReadInstalledVersion(appExe), manifest.Version);

            // 5. install
            DeleteHealthMarkers(markers);
            status?.Report($"Installiere {DisplayVersion(plan.NewVersion)} …");
            RunInstaller(plan, installDir, elevated ? plan.StagingDir! : Path.Combine(plan.DataDir, "logs"), opt);
            installerLock.Dispose();

            // 6. the installer must have put exactly the announced version in place
            if (opt.VerifyInstalledVersion)
            {
                string installed = opt.ReadInstalledVersion(appExe) ?? "";
                if (SemVer.Compare(installed, plan.NewVersion) != 0)
                    throw new UpdateException($"Nach der Installation liegt Version '{installed}' statt {plan.NewVersion} vor.");
            }

            // 7. start the new version and wait for its health marker
            status?.Report("Neue Version wird gestartet …");
            newApp = opt.LaunchApp(Path.Combine(installDir, UpdatePaths.AppExeName), new[] { "--post-update", plan.OldVersion }, installDir);
            if (newApp == null) throw new UpdateException("Die neue Version konnte nicht gestartet werden.");
            WaitForHealth(markers, newApp, opt.HealthTimeout);

            // success
            Log.Info(Src, $"Update auf {plan.NewVersion} erfolgreich – neue Version meldet sich gesund");
            status?.Report("Update abgeschlossen.");
            DeleteHealthMarkers(markers);
            DeleteOlderBackups(rollbackRoot, elevated ? installDir : plan.DataDir, plan.OldVersion);
            // Elevated: the download folder (user-writable) is removed by the new version itself (stale-artifact cleanup).
            if (!elevated)
            {
                string updates = UpdatePaths.UpdatesDir(plan.DataDir);
                if (UpdatePaths.IsPlainDirectoryBelow(updates, plan.DataDir)) TryDeleteDir(Path.Combine(updates, plan.NewVersion));
            }
            return ExitSuccess;
        }
        catch (Exception ex)
        {
            failure = ex is UpdateException ? ex.Message : "Unerwarteter Fehler: " + ex.Message;
            Log.Error(Src, "Update fehlgeschlagen: " + failure, ex);
        }
        finally
        {
            if (failure == null)
            {
                newApp?.Dispose();
                ReleaseMutex(helperMutex, ownsMutex);
                if (opt.ScheduleStagingCleanup) ScheduleStagingCleanup(plan.StagingDir);
            }
        }

        // ---------------------------------------------------------------- failure: roll back
        int code = ExitFailedRolledBack;
        try
        {
            status?.Report("Update fehlgeschlagen – vorherige Version wird wiederhergestellt …");
            if (newApp != null)
            {
                try
                {
                    if (!newApp.HasExited)
                    {
                        Log.Warn(Src, $"Beende neue Version (PID {newApp.Id})");
                        newApp.Kill(entireProcessTree: true);
                        newApp.WaitForExit(10_000);
                    }
                }
                catch (Exception ex) { Log.Warn(Src, "Neue Version konnte nicht beendet werden", ex); }
                finally { newApp.Dispose(); }
            }

            if (backup != null)
            {
                try
                {
                    WaitForInstallDirProcesses(installDir, TimeSpan.FromSeconds(10), kill: true);
                    if (backup.RestoreTo(installDir, out string? restoreError))
                    {
                        Log.Info(Src, $"Vorherige Version {plan.OldVersion} vollständig wiederhergestellt");
                    }
                    else
                    {
                        code = ExitRollbackFailed;
                        failure += " Zusätzlich schlug die Wiederherstellung fehl: " + restoreError;
                        Log.Error(Src, "Wiederherstellung unvollständig: " + restoreError);
                    }
                }
                catch (Exception ex)
                {
                    code = ExitRollbackFailed;
                    failure += " Zusätzlich schlug die Wiederherstellung fehl: " + ex.Message;
                    Log.Error(Src, "Rollback fehlgeschlagen", ex);
                }
            }
            DeleteHealthMarkers(markers);
        }
        catch (Exception ex)
        {
            code = ExitRollbackFailed;
            Log.Error(Src, "Rollback fehlgeschlagen", ex);
        }

        try
        {
            // Always bring a version back up – even after an incomplete rollback the user needs the explanation.
            LaunchOld(installDir, failure!, opt);
        }
        finally
        {
            ReleaseMutex(helperMutex, ownsMutex);
            if (opt.ScheduleStagingCleanup) ScheduleStagingCleanup(plan.StagingDir);
        }
        return code;
    }

    /// <summary>
    /// Refuses to run the installer unless <paramref name="newVersion"/> is strictly newer than the installed version.
    /// An unreadable installed version counts as a refusal (fail closed – nothing has been changed at this point).
    /// </summary>
    /// <exception cref="UpdateVerificationException"></exception>
    internal static void EnsureInstallIsUpgrade(string? installedVersion, string newVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion) || !SemVer.TryParse(installedVersion, out _))
            throw new UpdateVerificationException(
                $"Die installierte Version ist nicht ermittelbar ('{installedVersion}') – Installation von {DisplayVersion(newVersion)} abgebrochen.");
        if (SemVer.Compare(newVersion, installedVersion) <= 0)
            throw new UpdateVerificationException(
                $"Installiert ist bereits {DisplayVersion(installedVersion)} – {DisplayVersion(newVersion)} ist nicht neuer, Installation abgebrochen.");
    }

    /// <summary>Product version of the installed executable without build metadata ("2.1.0-beta.1"), null if unreadable.</summary>
    internal static string? ReadProductVersion(string exe)
    {
        try
        {
            if (!File.Exists(exe)) return null;
            string? product = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
            return string.IsNullOrWhiteSpace(product) ? null : product.Split('+')[0].Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn(Src, $"Version von '{exe}' nicht lesbar: {ex.Message}");
            return null;
        }
    }

    /// <param name="logDir">Where Inno Setup writes its log. Elevated: the admin-only staging folder (the log is then
    /// copied into our own log, because the staging folder is removed afterwards).</param>
    private static void RunInstaller(UpdatePlan plan, string installDir, string logDir, HelperOptions opt)
    {
        Directory.CreateDirectory(logDir);
        string setupLog = Path.Combine(logDir, $"setup-{plan.NewVersion}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        try
        {
            RunInstallerCore(plan, installDir, setupLog, opt);
        }
        finally
        {
            if (plan.StagingDir != null && UpdatePaths.IsInside(setupLog, plan.StagingDir)) ImportSetupLog(setupLog);
        }
    }

    private static void ImportSetupLog(string setupLog)
    {
        const int maxChars = 64 * 1024;
        try
        {
            if (!File.Exists(setupLog)) return;
            string text = File.ReadAllText(setupLog);
            if (text.Length > maxChars) text = "…" + text[^maxChars..];
            Log.Info(Src, "Setup-Protokoll:" + Environment.NewLine + text.TrimEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(Src, "Setup-Protokoll nicht lesbar: " + ex.Message);
        }
    }

    private static void RunInstallerCore(UpdatePlan plan, string installDir, string setupLog, HelperOptions opt)
    {

        // Paths cannot contain '"', so quoting with plain quotes is safe (Inno Setup's own parser strips them).
        string args = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /NOCANCEL /SP- " +
                      $"/DIR=\"{installDir}\" /LOG=\"{setupLog}\"" + (plan.PerUser ? " /CURRENTUSER" : "");
        Log.Info(Src, $"Starte Installer: {Path.GetFileName(plan.InstallerPath)} {args}");

        using var setup = Process.Start(new ProcessStartInfo(plan.InstallerPath, args)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(plan.InstallerPath)!
        }) ?? throw new UpdateException("Der Installer konnte nicht gestartet werden.");

        if (!setup.WaitForExit((int)opt.InstallerTimeout.TotalMilliseconds))
        {
            try { setup.Kill(entireProcessTree: true); } catch (Exception ex) { Log.Warn(Src, "Installer nicht beendbar", ex); }
            throw new UpdateException($"Der Installer reagiert nicht (nach {opt.InstallerTimeout.TotalMinutes:0} min abgebrochen).");
        }
        int exit = setup.ExitCode;
        Log.Info(Src, $"Installer beendet mit Code {exit} (Protokoll: {setupLog})");
        if (exit != 0) throw new UpdateException(DescribeSetupExitCode(exit));
    }

    /// <summary>Inno Setup exit codes (documented in "Setup Exit Codes").</summary>
    private static string DescribeSetupExitCode(int code) => code switch
    {
        1 => "Setup konnte nicht initialisiert werden (Code 1).",
        2 => "Setup wurde vor Beginn der Installation abgebrochen (Code 2).",
        3 => "Schwerer Fehler bei der Vorbereitung der Installation (Code 3).",
        4 => "Schwerer Fehler während der Installation (Code 4).",
        5 => "Die Installation wurde abgebrochen (Code 5).",
        6 => "Setup wurde von außen beendet (Code 6).",
        7 => "Setup konnte die Installation nicht vorbereiten – evtl. läuft die Anwendung noch (Code 7).",
        8 => "Setup benötigt einen Neustart von Windows (Code 8).",
        _ => $"Der Installer meldet einen Fehler (Code {code})."
    };

    private static void WaitForHealth(IReadOnlyList<string> markers, Process newApp, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (markers.Any(File.Exists)) return;
            if (newApp.WaitForExit(250))
            {
                if (markers.Any(File.Exists)) return;
                throw new UpdateException($"Die neue Version wurde direkt nach dem Start beendet (Code {SafeExitCode(newApp)}).");
            }
        }
        throw new UpdateException($"Die neue Version hat sich nicht innerhalb von {timeout.TotalSeconds:0} s gemeldet.");
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.ExitCode.ToString(CultureInfo.InvariantCulture); }
        catch { return "?"; }
    }

    private static List<string> HealthMarkerPaths(UpdatePlan plan, bool elevated)
    {
        var list = new List<string> { UpdatePaths.HealthMarker(plan.DataDir, plan.NewVersion) };
        void Add(string path)
        {
            if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
        }
        // The new app is started as the desktop user. When another administrator approved the UAC prompt, neither the
        // plan's data dir (of the account the old app ran as) nor this helper's own one is where it writes its marker.
        Add(UpdatePaths.HealthMarker(AppPaths.DataDir, plan.NewVersion));
        if (elevated && ProcessLauncher.TryGetShellUserLocalAppData() is { Length: > 0 } shellLocal)
            Add(UpdatePaths.HealthMarker(Path.Combine(shellLocal, Path.GetFileName(AppPaths.DataDir)), plan.NewVersion));
        return list;
    }

    private static void DeleteHealthMarkers(IReadOnlyList<string> markers)
    {
        foreach (string m in markers)
        {
            try { if (File.Exists(m)) File.Delete(m); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn(Src, $"Marker '{m}' nicht löschbar: {ex.Message}"); }
        }
    }

    private static void LaunchOld(string installDir, string reason, HelperOptions opt)
    {
        try
        {
            string exe = Path.Combine(installDir, UpdatePaths.AppExeName);
            if (reason.Length > 300) reason = reason[..300];
            using var p = opt.LaunchApp(exe, new[] { "--update-failed", reason }, installDir);
            Log.Info(Src, p != null ? $"Vorherige Version gestartet (PID {p.Id})" : "Vorherige Version konnte nicht gestartet werden");
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Vorherige Version konnte nicht gestartet werden", ex);
        }
    }

    /// <summary>Waits for processes running from the install dir (watchdog, stage helper); optionally kills leftovers.</summary>
    private static void WaitForInstallDirProcesses(string installDir, TimeSpan timeout, bool kill)
    {
        var sw = Stopwatch.StartNew();
        List<(int Pid, string Path)> running;
        while ((running = ProcessLauncher.FindProcessesRunningFrom(installDir)).Count > 0 && sw.Elapsed < timeout)
            Thread.Sleep(250);
        if (running.Count == 0) return;

        Log.Warn(Src, "Noch aktive Prozesse im Installationsordner: " +
                      string.Join(", ", running.Select(r => $"{Path.GetFileName(r.Path)} ({r.Pid})")));
        if (!kill) return; // the installer closes them via Restart Manager (/CLOSEAPPLICATIONS) or fails cleanly
        foreach (var (pid, path) in running)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
                Log.Warn(Src, $"Prozess {Path.GetFileName(path)} ({pid}) für die Wiederherstellung beendet");
            }
            catch (Exception ex) { Log.Warn(Src, $"Prozess {pid} nicht beendbar: {ex.Message}"); }
        }
    }

    private static IEnumerable<string> EnumerateInstallFiles(string installDir)
    {
        string staging = Path.Combine(installDir, UpdatePaths.InstallDirStagingFolder);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        return Directory.EnumerateFiles(installDir, "*", opts).Where(f => !UpdatePaths.IsInside(f, staging));
    }

    private static void ValidateDataDir(string dataDir)
    {
        if (!Directory.Exists(dataDir) ||
            !string.Equals(Path.GetFileName(UpdatePaths.NormalizeDir(dataDir)), Path.GetFileName(AppPaths.DataDir), StringComparison.OrdinalIgnoreCase))
            throw new UpdateException($"Datenordner im Update-Plan ungültig: {dataDir}");
    }

    /// <summary>Removes every backup in <paramref name="root"/> except <paramref name="keepVersion"/> (the one just replaced).</summary>
    private static void DeleteOlderBackups(string root, string below, string keepVersion)
    {
        if (!Directory.Exists(root)) return;
        if (!UpdatePaths.IsPlainDirectoryBelow(root, below))
        {
            Log.Warn(Src, $"Sicherungsordner '{root}' ist eine Verknüpfung (Junction/Symlink) – ältere Sicherungen werden nicht gelöscht");
            return;
        }
        foreach (string d in Directory.EnumerateDirectories(root))
            if (!string.Equals(Path.GetFileName(d), keepVersion, StringComparison.OrdinalIgnoreCase)) TryDeleteDir(d);
    }

    /// <summary>
    /// The helper cannot delete the folder it runs from; a short-lived hidden cmd.exe removes it a few seconds after this
    /// process has exited. If that fails, the next app start removes stale staging folders.
    /// <para>This child may run elevated: it uses no unqualified program name (cmd.exe resolves bare commands in the
    /// working directory and the user-controlled PATH before the system folder), only cmd built-ins and a fully
    /// qualified PING.EXE, and its working directory is the admin-only system folder.</para>
    /// </summary>
    private static void ScheduleStagingCleanup(string? stagingDir)
    {
        if (string.IsNullOrEmpty(stagingDir) || !Directory.Exists(stagingDir)) return;
        if (!UpdatePaths.SameDir(stagingDir, AppContext.BaseDirectory)) return; // only our own staging copy
        try
        {
            var psi = BuildStagingCleanupStartInfo(stagingDir);
            using var _ = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Aufräumen des Helfer-Ordners nicht geplant: " + ex.Message);
        }
    }

    /// <summary>Start info of the delayed staging cleanup (internal for tests – nothing is started here).</summary>
    internal static ProcessStartInfo BuildStagingCleanupStartInfo(string stagingDir)
    {
        string sysDir = Environment.SystemDirectory;
        string cmd = Path.Combine(sysDir, "cmd.exe");
        string ping = Path.Combine(sysDir, "PING.EXE");
        string dir = UpdatePaths.NormalizeDir(stagingDir);
        // Then the staging root, which rmdir (without /s) only removes when no other staging copy is left in it.
        string root = Path.GetDirectoryName(dir)!;
        // /s: cmd strips exactly the outer pair of quotes, so the quoted program path stays intact. /d: no AutoRun.
        // Paths cannot contain '"', so the plain quotes are safe.
        string line = $"\"{ping}\" -n 6 127.0.0.1 >nul & rmdir /s /q \"{dir}\" & rmdir \"{root}\" 2>nul";
        var psi = new ProcessStartInfo(cmd, $"/d /s /c \"{line}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = sysDir
        };
        // Belt and braces: cmd.exe must never resolve a program from its current directory.
        psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        return psi;
    }

    private static void TryHide(string dir)
    {
        try { File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.Hidden); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(Src, $"Ordner '{dir}' nicht löschbar: {ex.Message}");
        }
    }

    private static void ReleaseMutex(Mutex? m, bool owned)
    {
        if (m == null) return;
        try { if (owned) m.ReleaseMutex(); }
        catch (ApplicationException) { /* already released */ }
        m.Dispose();
    }

    private static string DisplayVersion(string v) => v.StartsWith('v') ? v : "v" + v;

    /// <summary>Tunables and hooks. Production values by default.</summary>
    internal sealed class HelperOptions
    {
        public IReadOnlyList<string> TrustedKeys { get; init; } = ManifestVerifier.TrustedPublicKeys;
        public string CurrentVersion { get; init; } = AppInfo.Version;
        /// <summary>Reads the product version of the installed executable (tests substitute their own).</summary>
        public Func<string, string?> ReadInstalledVersion { get; init; } = ReadProductVersion;
        public TimeSpan AppExitTimeout { get; init; } = TimeSpan.FromMinutes(3);
        public TimeSpan OtherProcessesTimeout { get; init; } = TimeSpan.FromSeconds(60);
        public TimeSpan InstallerTimeout { get; init; } = TimeSpan.FromMinutes(15);
        public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(45);
        public bool VerifyInstalledVersion { get; init; } = true;
        public bool ScheduleStagingCleanup { get; init; } = true;
        public Func<string, IReadOnlyList<string>, string, Process?> LaunchApp { get; init; } = ProcessLauncher.StartUnelevated;
    }
}

/// <summary>
/// Copy of the install directory with a SHA-256 per file. The hashes stay in this (helper) process, so a restore never
/// copies back a file that was modified in the user-writable backup folder in the meantime.
/// </summary>
internal sealed class InstallBackup
{
    private const string Src = "Updater";
    private const int Retries = 5;

    private InstallBackup(string backupDir) => BackupDir = backupDir;

    public string BackupDir { get; }
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long TotalBytes { get; private set; }

    public static InstallBackup Create(string installDir, string backupDir)
    {
        installDir = UpdatePaths.NormalizeDir(installDir);
        string staging = Path.Combine(installDir, UpdatePaths.InstallDirStagingFolder);
        if (Directory.Exists(backupDir)) Directory.Delete(backupDir, true);
        Directory.CreateDirectory(backupDir);

        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        var files = Directory.EnumerateFiles(installDir, "*", opts).Where(f => !UpdatePaths.IsInside(f, staging)).ToList();
        long needed = files.Sum(f => new FileInfo(f).Length);
        EnsureFreeSpace(backupDir, needed);

        var backup = new InstallBackup(backupDir);
        foreach (string dir in Directory.EnumerateDirectories(installDir, "*", opts).Where(d => !UpdatePaths.IsInside(d, staging)))
            backup.Dirs.Add(Path.GetRelativePath(installDir, dir));

        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(installDir, file);
            string dest = Path.Combine(backupDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            string sha = CopyWithHash(file, dest);
            backup.Files[rel] = sha;
            backup.TotalBytes += new FileInfo(dest).Length;
        }

        try
        {
            // Diagnostics only; restore relies on the in-memory hashes and copies only the listed files.
            File.WriteAllText(Path.Combine(backupDir, "_zenkai-backup-index.json"),
                JsonSerializer.Serialize(backup.Files, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* diagnostics only */ }
        return backup;
    }

    /// <summary>Makes <paramref name="installDir"/> identical to the backup. Returns false with a reason if a file could not be restored.</summary>
    public bool RestoreTo(string installDir, out string? error)
    {
        installDir = UpdatePaths.NormalizeDir(installDir);
        string staging = Path.Combine(installDir, UpdatePaths.InstallDirStagingFolder);
        var problems = new List<string>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };

        // 1. remove files the failed installer added
        foreach (string file in Directory.EnumerateFiles(installDir, "*", opts).Where(f => !UpdatePaths.IsInside(f, staging)).ToList())
        {
            string rel = Path.GetRelativePath(installDir, file);
            if (Files.ContainsKey(rel)) continue;
            if (!Retry(() => { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); }))
                problems.Add("nicht löschbar: " + rel);
        }

        // 2. put every original file back (verified against the in-memory hash)
        foreach (var (rel, sha) in Files)
        {
            string target = Path.Combine(installDir, rel);
            string source = Path.Combine(BackupDir, rel);
            try
            {
                if (File.Exists(target) && string.Equals(FileHash.ComputeSha256Hex(target), sha, StringComparison.Ordinal))
                    continue; // unchanged by the failed install
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* locked/unreadable – overwrite */ }

            bool ok = Retry(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string tmp = target + ".rollback-tmp";
                string actual = CopyWithHash(source, tmp);
                if (!string.Equals(actual, sha, StringComparison.Ordinal))
                {
                    File.Delete(tmp);
                    throw new InvalidDataException("Sicherungsdatei wurde verändert");
                }
                if (File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal);
                File.Move(tmp, target, true);
            });
            if (!ok) problems.Add("nicht wiederherstellbar: " + rel);
        }

        // 3. remove directories that did not exist before (deepest first, only when empty)
        foreach (string dir in Directory.EnumerateDirectories(installDir, "*", opts)
                     .Where(d => !UpdatePaths.IsInside(d, staging))
                     .OrderByDescending(d => d.Length).ToList())
        {
            string rel = Path.GetRelativePath(installDir, dir);
            if (Dirs.Contains(rel)) continue;
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* harmless leftover */ }
        }

        error = problems.Count == 0 ? null : string.Join("; ", problems.Take(10)) + (problems.Count > 10 ? $" (+{problems.Count - 10})" : "");
        return problems.Count == 0;
    }

    private static bool Retry(Action action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= Retries)
                {
                    Log.Warn(Src, $"Dateioperation endgültig fehlgeschlagen: {ex.Message}");
                    return false;
                }
                Thread.Sleep(1000); // virus scanner / indexer may hold the file briefly
            }
            catch (Exception ex)
            {
                // Not transient (e.g. the backup copy was modified) – retrying cannot help; RestoreTo must not throw.
                Log.Error(Src, $"Dateioperation fehlgeschlagen: {ex.Message}");
                return false;
            }
        }
    }

    private static string CopyWithHash(string source, string dest)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
        using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            byte[] buffer = new byte[1 << 16];
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, n);
                output.Write(buffer, 0, n);
            }
            output.Flush(flushToDisk: true);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void EnsureFreeSpace(string dir, long needed)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < needed + 64L * 1024 * 1024)
                throw new UpdateException($"Nicht genug Speicherplatz für die Sicherung ({needed / 1048576 + 64} MB nötig).");
        }
        catch (ArgumentException) { /* UNC path – copying reports problems itself */ }
    }
}
