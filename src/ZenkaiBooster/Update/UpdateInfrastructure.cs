using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Update;

/// <summary>File-system locations of the updater (all below <c>%LOCALAPPDATA%\47ZenkaiBooster</c> unless noted).</summary>
internal static class UpdatePaths
{
    public const string ManifestAssetName = "update-manifest.json";
    public const string SignatureAssetName = "update-manifest.json.sig";
    public const string PlanFileName = "update-plan.json";
    public const string AppExeName = "47ZenkaiBooster.exe";
    /// <summary>Staging folder inside a per-machine install dir (inherits the admin-only ACL of Program Files).</summary>
    public const string InstallDirStagingFolder = ".update-helper";
    public const string HelperMutexName = @"Local\47ZenkaiBooster.UpdateHelper";

    public static string UpdatesDir(string dataDir) => Path.Combine(dataDir, "updates");
    public static string RollbackDir(string dataDir) => Path.Combine(dataDir, "rollback");
    public static string UserStagingRoot(string dataDir) => Path.Combine(dataDir, "update-helper");
    public static string CachePath(string dataDir) => Path.Combine(dataDir, "update-cache.json");
    public static string HealthMarker(string dataDir, string version) => Path.Combine(dataDir, $"health-{version}.ok");

    /// <summary>
    /// Rollback copies made by an elevated helper: inside the admin-only staging root of the install dir, never below the
    /// user-writable data dir (an elevated process must not write/delete where a non-admin can plant junctions).
    /// </summary>
    public static string AdminRollbackDir(string installDir) => Path.Combine(installDir, InstallDirStagingFolder, RollbackFolder);
    public const string RollbackFolder = "rollback";

    /// <summary>Install directory of the running copy, without trailing separator.</summary>
    public static string CurrentInstallDir => NormalizeDir(AppContext.BaseDirectory);

    /// <summary>
    /// True when <paramref name="dir"/> is an existing directory at or below <paramref name="root"/> and neither it nor any
    /// directory between it and <paramref name="root"/> (inclusive) is a reparse point (junction/symlink). Guards recursive
    /// deletes: <see cref="Directory.Delete(string, bool)"/> never follows a link that is the deleted directory itself, but
    /// it would happily empty the target of a junction that sits in a parent component.
    /// </summary>
    public static bool IsPlainDirectoryBelow(string dir, string root)
    {
        try
        {
            string stop = NormalizeDir(root);
            string? current = NormalizeDir(dir);
            if (!IsInside(current, stop)) return false;
            while (current != null)
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.Directory) == 0 || (attrs & FileAttributes.ReparsePoint) != 0) return false;
                if (string.Equals(current, stop, StringComparison.OrdinalIgnoreCase)) return true;
                current = Path.GetDirectoryName(current);
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static string NormalizeDir(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static bool SameDir(string a, string b) =>
        string.Equals(NormalizeDir(a), NormalizeDir(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> is <paramref name="dir"/> itself or below it.</summary>
    public static bool IsInside(string path, string dir)
    {
        string p = Path.GetFullPath(path);
        string d = NormalizeDir(dir) + Path.DirectorySeparatorChar;
        return p.StartsWith(d, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.TrimEndingDirectorySeparator(p), NormalizeDir(dir), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>SHA-256 helpers for downloaded and backed-up files.</summary>
internal static class FileHash
{
    public static string ComputeSha256Hex(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>True when the file exists, has exactly <paramref name="size"/> bytes and the expected SHA-256.</summary>
    public static bool Matches(string path, long size, string sha256Hex)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length != size) return false;
            return string.Equals(ComputeSha256Hex(path), sha256Hex, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn("Update", $"Prüfsumme von '{path}' nicht berechenbar", ex);
            return false;
        }
    }

    /// <summary>
    /// Opens the file without write/delete sharing and verifies size + SHA-256 from that very handle. While the returned
    /// stream stays open the file can be neither modified, replaced, renamed nor deleted, so the bytes that were verified
    /// are exactly the bytes a subsequent <c>CreateProcess</c> on the same path executes (no check-then-use race).
    /// Returns null when the file is missing, different or unreadable.
    /// </summary>
    public static FileStream? OpenLockedIfMatches(string path, long size, string sha256Hex)
    {
        FileStream? fs = null;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            if (fs.Length != size)
            {
                fs.Dispose();
                return null;
            }
            string actual = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            if (!string.Equals(actual, sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                fs.Dispose();
                return null;
            }
            return fs;
        }
        catch (Exception ex)
        {
            fs?.Dispose();
            Log.Warn("Update", $"'{path}' konnte nicht gesperrt und geprüft werden", ex);
            return null;
        }
    }
}

/// <summary>
/// Finds out how the running copy was installed by looking for the Inno Setup uninstall registration
/// (<c>…\Uninstall\&lt;AppId&gt;_is1</c>) whose <c>InstallLocation</c> is our directory: HKCU = per-user,
/// HKLM = per-machine, none = portable. Read-only registry access.
/// </summary>
internal static class InstallLocator
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static InstallKind Detect(string installDir)
    {
        try
        {
            if (!File.Exists(Path.Combine(installDir, UpdatePaths.AppExeName))) return InstallKind.Portable;
            if (IsRegisteredIn(RegistryHive.CurrentUser, RegistryView.Default, installDir)) return InstallKind.PerUser;
            if (IsRegisteredIn(RegistryHive.LocalMachine, RegistryView.Registry64, installDir) ||
                IsRegisteredIn(RegistryHive.LocalMachine, RegistryView.Registry32, installDir)) return InstallKind.PerMachine;
        }
        catch (Exception ex)
        {
            Log.Warn("Update", "Installationsart nicht ermittelbar – behandle als portable Version", ex);
        }
        return InstallKind.Portable;
    }

    private static bool IsRegisteredIn(RegistryHive hive, RegistryView view, string installDir)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var uninstall = baseKey.OpenSubKey(UninstallKey);
        if (uninstall == null) return false;
        foreach (string name in uninstall.GetSubKeyNames())
        {
            if (!name.EndsWith("_is1", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var app = uninstall.OpenSubKey(name);
                string? location = app?.GetValue("InstallLocation") as string ?? app?.GetValue("Inno Setup: App Path") as string;
                if (!string.IsNullOrWhiteSpace(location) && UpdatePaths.SameDir(location, installDir)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
            {
                // unreadable foreign entry – ignore
            }
        }
        return false;
    }

    /// <summary>True when a file can be created in <paramref name="dir"/> by this process.</summary>
    public static bool IsWritable(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Starts processes – optionally without administrator rights from an elevated process.</summary>
internal static class ProcessLauncher
{
    private const string Src = "Update";

    /// <summary>Builds a Windows command line (CommandLineToArgvW quoting rules).</summary>
    public static string BuildArguments(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;
        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') { sb.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; continue; }
            sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    /// <summary>Starts <paramref name="exe"/> with the privileges of this process (no window of its own for console tools).</summary>
    public static Process? StartDirect(string exe, IReadOnlyList<string> args, string workingDir)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDir
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi);
    }

    /// <summary>
    /// Starts <paramref name="exe"/> as the interactive desktop user without elevation. In an elevated process the
    /// token of the shell (explorer.exe) is duplicated and used with CreateProcessWithTokenW (documented approach; needs
    /// SeImpersonatePrivilege, which elevated administrators hold). Falls back to a normal start (inheriting elevation)
    /// when no shell is available. Returns null when the process could not be started at all.
    /// </summary>
    public static Process? StartUnelevated(string exe, IReadOnlyList<string> args, string workingDir) =>
        StartUnelevated(exe, args, workingDir, allowElevatedFallback: true);

    /// <summary>
    /// Like <see cref="StartUnelevated(string, IReadOnlyList{string}, string)"/>; with
    /// <paramref name="allowElevatedFallback"/> = false an elevated caller never starts the process with its own (admin)
    /// token – it returns null instead.
    /// </summary>
    public static Process? StartUnelevated(string exe, IReadOnlyList<string> args, string workingDir, bool allowElevatedFallback)
    {
        if (!Elevation.IsElevated) return StartDirect(exe, args, workingDir);

        try
        {
            var p = StartWithShellToken(exe, args, workingDir);
            if (p != null) return p;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Start ohne Administratorrechte über das Shell-Token fehlgeschlagen", ex);
        }
        if (!allowElevatedFallback)
        {
            Log.Warn(Src, $"'{Path.GetFileName(exe)}' wird nicht mit Administratorrechten gestartet (nicht zulässig)");
            return null;
        }
        Log.Warn(Src, $"Starte '{Path.GetFileName(exe)}' ersatzweise mit den Rechten des Update-Helfers");
        return StartDirect(exe, args, workingDir);
    }

    /// <summary>
    /// %LOCALAPPDATA% of the interactive desktop user (owner of the shell). Differs from this process's own folder when
    /// an administrator other than the desktop user approved the UAC prompt; the un-elevated new version then writes its
    /// health marker there. Null when it cannot be determined.
    /// </summary>
    public static string? TryGetShellUserLocalAppData()
    {
        try
        {
            IntPtr shell = Native.GetShellWindow();
            if (shell == IntPtr.Zero) return null;
            Native.GetWindowThreadProcessId(shell, out uint shellPid);
            if (shellPid == 0) return null;
            using var shellProcess = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, shellPid);
            if (shellProcess.IsInvalid) return null;
            if (!Native.OpenProcessToken(shellProcess, Native.TOKEN_QUERY | Native.TOKEN_IMPERSONATE, out var token))
            {
                token.Dispose();
                return null;
            }
            using (token)
            {
                int hr = Native.SHGetKnownFolderPath(Native.FOLDERID_LocalAppData, 0, token, out IntPtr path);
                try
                {
                    return hr == 0 && path != IntPtr.Zero ? Marshal.PtrToStringUni(path) : null;
                }
                finally
                {
                    if (path != IntPtr.Zero) Marshal.FreeCoTaskMem(path);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Datenordner des Desktop-Benutzers nicht ermittelbar: " + ex.Message);
            return null;
        }
    }

    private static Process? StartWithShellToken(string exe, IReadOnlyList<string> args, string workingDir)
    {
        IntPtr shell = Native.GetShellWindow();
        if (shell == IntPtr.Zero) { Log.Warn(Src, "Keine Desktop-Shell gefunden"); return null; }
        Native.GetWindowThreadProcessId(shell, out uint shellPid);
        if (shellPid == 0) return null;

        using var shellProcess = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, shellPid);
        if (shellProcess.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcess(Shell)");
        if (!Native.OpenProcessToken(shellProcess, Native.TOKEN_DUPLICATE, out var shellToken))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken(Shell)");
        using (shellToken)
        {
            if (!Native.DuplicateTokenEx(shellToken, Native.PRIMARY_TOKEN_ACCESS, IntPtr.Zero, Native.SecurityImpersonation,
                    Native.TokenPrimary, out var primary))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx");
            using (primary)
            {
                IntPtr env = IntPtr.Zero;
                bool haveEnv = Native.CreateEnvironmentBlock(out env, primary, false);
                try
                {
                    var si = new Native.STARTUPINFOW { cb = Marshal.SizeOf<Native.STARTUPINFOW>() };
                    var cmd = new StringBuilder(Quote(exe));
                    if (args.Count > 0) cmd.Append(' ').Append(BuildArguments(args));
                    uint flags = haveEnv ? Native.CREATE_UNICODE_ENVIRONMENT : 0;
                    if (!Native.CreateProcessWithTokenW(primary, 0, exe, cmd, flags, haveEnv ? env : IntPtr.Zero, workingDir,
                            ref si, out var pi))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessWithTokenW");
                    try
                    {
                        Log.Info(Src, $"'{Path.GetFileName(exe)}' ohne Administratorrechte gestartet (PID {pi.dwProcessId})");
                        try { return Process.GetProcessById(pi.dwProcessId); }
                        catch (ArgumentException) { return null; } // exited immediately
                    }
                    finally
                    {
                        Native.CloseHandle(pi.hThread);
                        Native.CloseHandle(pi.hProcess);
                    }
                }
                finally
                {
                    if (haveEnv && env != IntPtr.Zero) Native.DestroyEnvironmentBlock(env);
                }
            }
        }
    }

    /// <summary>Processes (other than this one) whose executable lies inside <paramref name="dir"/>.</summary>
    public static List<(int Pid, string Path)> FindProcessesRunningFrom(string dir)
    {
        var result = new List<(int, string)>();
        string prefix = UpdatePaths.NormalizeDir(dir) + Path.DirectorySeparatorChar;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id == Environment.ProcessId || p.Id <= 4) continue;
                string? image = QueryImagePath(p.Id);
                if (image != null && image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) result.Add((p.Id, image));
            }
        }
        return result;
    }

    public static string? QueryImagePath(int pid)
    {
        using var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h.IsInvalid) return null;
        var sb = new StringBuilder(1024);
        int size = sb.Capacity;
        return Native.QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
    }

    /// <summary>Waits until pid (identified by creation time, 0 = unknown) has exited. True when gone.</summary>
    public static bool WaitForExit(int pid, long startTime, TimeSpan timeout)
    {
        if (pid <= 0) return true;
        using var h = Native.OpenProcess(Native.SYNCHRONIZE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h.IsInvalid) return true; // already gone (or never existed)
        if (startTime != 0 && ProcessIdentity.GetStartTime(pid) != startTime) return true; // pid recycled
        uint ms = timeout == Timeout.InfiniteTimeSpan ? Native.INFINITE : (uint)Math.Clamp(timeout.TotalMilliseconds, 0, uint.MaxValue - 1);
        return Native.WaitForSingleObject(h, ms) == Native.WAIT_OBJECT_0;
    }

    private static class Native
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint SYNCHRONIZE = 0x00100000;
        public const uint TOKEN_DUPLICATE = 0x0002;
        public const uint TOKEN_IMPERSONATE = 0x0004;
        public const uint TOKEN_QUERY = 0x0008;
        public static readonly Guid FOLDERID_LocalAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        // TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID
        public const uint PRIMARY_TOKEN_ACCESS = 0x0008 | 0x0001 | 0x0002 | 0x0080 | 0x0100;
        public const int SecurityImpersonation = 2;
        public const int TokenPrimary = 1;
        public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        public const uint INFINITE = 0xFFFFFFFF;
        public const uint WAIT_OBJECT_0 = 0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW
        {
            public int cb;
            public IntPtr lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetShellWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle h, uint ms);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, uint flags, StringBuilder name, ref int size);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool DuplicateTokenEx(SafeAccessTokenHandle existing, uint access, IntPtr attributes,
            int impersonationLevel, int tokenType, out SafeAccessTokenHandle newToken);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logonFlags, string? applicationName,
            StringBuilder commandLine, uint creationFlags, IntPtr environment, string? currentDirectory,
            ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION processInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        public static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

        [DllImport("userenv.dll", SetLastError = true)]
        public static extern bool DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("shell32.dll")]
        public static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags,
            SafeAccessTokenHandle token, out IntPtr path);
    }
}

/// <summary>
/// Hand-over from the app to the update helper (<c>update-plan.json</c>). The manifest and its signature travel with the
/// plan so the (possibly elevated) helper re-verifies everything itself and trusts nothing else in this file blindly.
/// </summary>
internal sealed class UpdatePlan
{
    public int FormatVersion { get; set; } = 1;
    public string OldVersion { get; set; } = "";
    public string NewVersion { get; set; } = "";
    public string InstallDir { get; set; } = "";
    public bool PerUser { get; set; }
    public string InstallerPath { get; set; } = "";
    public string ManifestBase64 { get; set; } = "";
    public string SignatureBase64 { get; set; } = "";
    public string ReleaseUrl { get; set; } = "";
    public int AppPid { get; set; }
    public long AppStartTime { get; set; }
    /// <summary>Data dir of the user who runs the app (the helper may run under another admin account).</summary>
    public string DataDir { get; set; } = "";
    /// <summary>Set by the stage phase: folder the helper copy runs from.</summary>
    public string? StagingDir { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, JsonOpts));
        File.Move(tmp, path, true);
    }

    /// <exception cref="UpdateException">Missing, oversized or malformed plan.</exception>
    public static UpdatePlan Load(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) throw new UpdateException($"Update-Plan nicht gefunden: {path}");
            if (fi.Length > 1024 * 1024) throw new UpdateException("Update-Plan ist zu groß.");
            var plan = JsonSerializer.Deserialize<UpdatePlan>(File.ReadAllBytes(path), JsonOpts)
                       ?? throw new UpdateException("Update-Plan ist leer.");
            if (plan.FormatVersion != 1) throw new UpdateException($"Unbekanntes Update-Plan-Format {plan.FormatVersion}.");
            if (string.IsNullOrWhiteSpace(plan.InstallDir) || string.IsNullOrWhiteSpace(plan.InstallerPath) ||
                string.IsNullOrWhiteSpace(plan.ManifestBase64) || string.IsNullOrWhiteSpace(plan.SignatureBase64) ||
                string.IsNullOrWhiteSpace(plan.DataDir) || !SemVer.TryParse(plan.OldVersion, out _) ||
                !SemVer.TryParse(plan.NewVersion, out _))
                throw new UpdateException("Update-Plan ist unvollständig.");
            if (!Path.IsPathFullyQualified(plan.InstallDir) || !Path.IsPathFullyQualified(plan.InstallerPath) ||
                !Path.IsPathFullyQualified(plan.DataDir))
                throw new UpdateException("Update-Plan enthält relative Pfade.");
            return plan;
        }
        catch (UpdateException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            throw new UpdateException("Update-Plan nicht lesbar: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Verifies the embedded manifest signature against the trusted keys, that it describes <see cref="NewVersion"/>,
    /// that this version is strictly newer than <paramref name="currentVersion"/> (no downgrade/replay) and that the
    /// installer entry is exactly this project's release asset (<see cref="UpdatePolicy"/>). Returns the parsed manifest.
    /// </summary>
    /// <exception cref="UpdateVerificationException"></exception>
    public UpdateManifest VerifyManifest(IReadOnlyList<string> trustedKeys, string currentVersion)
    {
        byte[] manifestBytes;
        try { manifestBytes = Convert.FromBase64String(ManifestBase64); }
        catch (FormatException ex) { throw new UpdateVerificationException("Update-Manifest im Plan ist beschädigt.", ex); }

        if (!ManifestVerifier.TryVerifyAny(manifestBytes, SignatureBase64, trustedKeys, out _))
            throw new UpdateVerificationException("Die Signatur des Update-Manifests ist ungültig.");

        UpdateManifest manifest;
        try { manifest = UpdateManifest.Parse(manifestBytes); }
        catch (FormatException ex) { throw new UpdateVerificationException(ex.Message, ex); }

        if (SemVer.Compare(manifest.Version, NewVersion) != 0)
            throw new UpdateVerificationException("Update-Plan und signiertes Manifest nennen verschiedene Versionen.");
        UpdatePolicy.EnsureStrictlyNewer(manifest.Version, currentVersion);
        UpdatePolicy.EnsureExpectedInstaller(manifest);
        return manifest;
    }
}
