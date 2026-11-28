using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ZenkaiBooster.Core;

/// <summary>
/// Junction/symlink guard for file operations of an elevated process inside the user-writable data dir
/// (<see cref="AppPaths.DataDir"/>, below %LOCALAPPDATA%). A medium-integrity process can replace a folder there by a
/// mount point (e.g. to <c>\RPC Control</c>) and plant object-manager symlinks, which would turn an elevated create,
/// overwrite, rename or delete into one on an arbitrary path.
/// <para>
/// <see cref="Pin"/> opens every directory from the data dir down to the target folder without following reparse points,
/// rejects any that is a reparse point, checks that each one's final path is exactly its parent's final path plus its
/// name, and keeps the handles open without <c>FILE_SHARE_DELETE</c> while the caller works – so none of them can be
/// renamed, deleted and replaced in the meantime. Files are then opened through <see cref="OpenWrite"/>, which does not
/// follow a reparse point in the last component, refuses hard-linked files (checked before anything is truncated) and
/// re-checks the final path of the opened handle before a single byte is written.
/// </para>
/// <para>
/// Only active when the process is elevated (a non-elevated process gains nothing by being redirected) and only for paths
/// at or below the data dir; otherwise <see cref="Pin"/> returns an inactive pin and <see cref="OpenWrite"/> behaves like a
/// plain <see cref="FileStream"/>. A failed check means the operation is refused (fail closed). Never throws from
/// <see cref="Pin"/>.
/// </para>
/// </summary>
public static class DataDirGuard
{
    private static readonly Lazy<bool> ElevatedProcess = new(QueryElevated);

    /// <summary>Test hook: forces the guard on (true) or off (false) regardless of elevation. Null = automatic.</summary>
    internal static bool? ForceActive { get; set; }

    /// <summary>
    /// Pins <paramref name="dir"/> (creating missing folders below the data dir on the way). Returns null when the guard is
    /// active and the folder chain is not plain (the caller must then skip the file operation). Dispose the result when done.
    /// </summary>
    public static DirectoryPin? Pin(string dir) => Pin(dir, AppPaths.DataDir, log: true);

    /// <summary>
    /// Same as <see cref="Pin(string)"/> with an explicit data dir (tests) and optional logging (the file logger itself
    /// passes false – it must not log from inside its own write path).
    /// </summary>
    internal static DirectoryPin? Pin(string dir, string dataDir, bool log)
    {
        void Report(string message)
        {
            System.Diagnostics.Debug.WriteLine("DataDirGuard: " + message);
            if (log) Log.Warn("Datenordner", message);
        }

        string full, root;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
        }
        catch (Exception ex)
        {
            Report($"Ungültiger Pfad '{dir}': {ex.Message}");
            return null;
        }

        bool active = ForceActive ?? ElevatedProcess.Value;
        if (!active || !IsAtOrBelow(full, root))
        {
            try { Directory.CreateDirectory(full); } catch { /* the following file operation reports it */ }
            return new DirectoryPin(full, null, Array.Empty<SafeFileHandle>());
        }

        var handles = new List<SafeFileHandle>();
        try
        {
            string? parent = Path.GetDirectoryName(root);
            if (string.IsNullOrEmpty(parent)) { Report($"Datenordner ohne übergeordneten Ordner: '{root}'"); return null; }

            // %LOCALAPPDATA% itself is the trust anchor (system-managed, may legitimately be redirected): resolve it once.
            string? expected;
            using (var anchor = OpenDirectory(parent, followReparse: true, pin: false))
            {
                if (anchor.IsInvalid) { Report($"'{parent}' nicht lesbar (Fehler {Marshal.GetLastWin32Error()})"); return null; }
                expected = FinalPath(anchor);
            }
            if (expected == null) { Report($"Endgültiger Pfad von '{parent}' nicht ermittelbar"); return null; }

            var components = new List<string> { Path.GetFileName(root) };
            if (full.Length > root.Length)
                components.AddRange(full[(root.Length + 1)..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));

            string current = parent;
            foreach (string name in components)
            {
                current = Path.Combine(current, name);
                expected = Path.Combine(expected, name);

                // The parent is pinned and verified, so a folder created here lands in the verified parent.
                if (!Directory.Exists(current) && !File.Exists(current))
                {
                    try { Directory.CreateDirectory(current); }
                    catch (Exception ex) { Report($"Ordner '{current}' nicht anlegbar: {ex.Message}"); return null; }
                }

                var h = OpenDirectory(current, followReparse: false, pin: true);
                if (h.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    h.Dispose();
                    Report($"Ordner '{current}' nicht sicher zu öffnen (Fehler {err})");
                    return null;
                }
                handles.Add(h);

                if (!TryGetAttributes(h, out uint attrs) || (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0 ||
                    (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    Report($"'{current}' ist kein gewöhnlicher Ordner (Junction/Verknüpfung?) – Dateizugriff verweigert");
                    return null;
                }

                string? final = FinalPath(h);
                if (final == null || !string.Equals(final, expected, StringComparison.OrdinalIgnoreCase))
                {
                    Report($"'{current}' zeigt auf '{final ?? "?"}' statt auf '{expected}' – Dateizugriff verweigert");
                    return null;
                }
            }

            var pin = new DirectoryPin(full, expected, handles.ToArray());
            handles.Clear(); // ownership moved to the pin
            return pin;
        }
        catch (Exception ex)
        {
            Report($"Prüfung von '{full}' fehlgeschlagen: {ex.Message}");
            return null;
        }
        finally
        {
            foreach (var h in handles) h.Dispose();
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> (a file directly inside the pinned folder) for writing. <paramref name="mode"/>:
    /// <see cref="FileMode.Create"/> (truncate after the checks), <see cref="FileMode.CreateNew"/>,
    /// <see cref="FileMode.OpenOrCreate"/> or <see cref="FileMode.Append"/>. Throws <see cref="IOException"/> when the
    /// opened file is not a plain, single-linked file in the pinned folder.
    /// </summary>
    public static FileStream OpenWrite(DirectoryPin pin, string path, FileMode mode, FileShare share, bool writeThrough = false)
    {
        ArgumentNullException.ThrowIfNull(pin);
        string full = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(full), pin.Directory, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"'{full}' liegt nicht direkt im gesicherten Ordner '{pin.Directory}'.");

        if (!pin.IsGuarded)
        {
            var options = writeThrough ? FileOptions.WriteThrough : FileOptions.None;
            return new FileStream(full, mode, FileAccess.Write, share, 4096, options);
        }

        uint disposition = mode switch
        {
            FileMode.CreateNew => CREATE_NEW,
            FileMode.Create or FileMode.OpenOrCreate or FileMode.Append => OPEN_ALWAYS, // never truncate before the checks
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        uint access = (mode == FileMode.Append ? FILE_APPEND_DATA : GENERIC_WRITE) | FILE_READ_ATTRIBUTES | SYNCHRONIZE;
        uint flags = FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT | (writeThrough ? FILE_FLAG_WRITE_THROUGH : 0);

        var handle = CreateFileW(full, access, ToNativeShare(share), IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"'{full}' konnte nicht geöffnet werden (Fehler {err}).", HResultFromWin32(err));
        }

        try
        {
            VerifyFile(handle, pin, full);
            var fs = new FileStream(handle, FileAccess.Write, 4096, isAsync: false);
            try
            {
                if (mode == FileMode.Create) fs.SetLength(0);
                else if (mode == FileMode.Append) fs.Seek(0, SeekOrigin.End);
                return fs;
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Raw handle variant for append-only writers (<c>FILE_APPEND_DATA</c>): opens or creates the file, then applies the
    /// same checks as <see cref="OpenWrite"/>. Returns an invalid handle (and the Win32 error) on failure.
    /// </summary>
    internal static SafeFileHandle OpenAppendHandle(DirectoryPin pin, string path, out int error)
    {
        error = 0;
        string full = Path.GetFullPath(path);
        uint flags = FILE_ATTRIBUTE_NORMAL | (pin.IsGuarded ? FILE_FLAG_OPEN_REPARSE_POINT : 0);
        var handle = CreateFileW(full, FILE_APPEND_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_ALWAYS, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            return handle;
        }
        if (!pin.IsGuarded) return handle;
        try
        {
            if (!string.Equals(Path.GetDirectoryName(full), pin.Directory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("not in pinned folder");
            VerifyFile(handle, pin, full);
            return handle;
        }
        catch (Exception ex)
        {
            handle.Dispose();
            error = ERROR_ACCESS_DENIED;
            System.Diagnostics.Debug.WriteLine($"DataDirGuard: {ex.Message}");
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
        }
    }

    // ------------------------------------------------------------------ internals

    private static void VerifyFile(SafeFileHandle handle, DirectoryPin pin, string full)
    {
        if (!TryGetAttributes(handle, out uint attrs))
            throw new IOException($"Attribute von '{full}' nicht lesbar.");
        if ((attrs & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0)
            throw new IOException($"'{full}' ist keine gewöhnliche Datei (Verknüpfung/Ordner) – Zugriff verweigert.");
        if (!GetFileInformationByHandle(handle, out var info) || info.nNumberOfLinks != 1)
            throw new IOException($"'{full}' hat mehrere Hardlinks oder ist nicht prüfbar – Zugriff verweigert.");
        string? final = FinalPath(handle);
        string expected = Path.Combine(pin.FinalDirectory!, Path.GetFileName(full));
        if (final == null || !string.Equals(final, expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"'{full}' zeigt auf '{final ?? "?"}' – Zugriff verweigert.");
    }

    private static bool IsAtOrBelow(string path, string root) =>
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static SafeFileHandle OpenDirectory(string path, bool followReparse, bool pin) =>
        // Pinning: the share mode is only enforced against handles that hold data/delete access, hence
        // FILE_LIST_DIRECTORY; omitting FILE_SHARE_DELETE then blocks renaming/deleting the folder while it is pinned
        // (files inside can still be created, renamed and deleted). The anchor is only resolved, not pinned.
        CreateFileW(path, (pin ? FILE_LIST_DIRECTORY : 0) | FILE_READ_ATTRIBUTES | SYNCHRONIZE,
            pin ? FILE_SHARE_READ | FILE_SHARE_WRITE : FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero,
            OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | (followReparse ? 0 : FILE_FLAG_OPEN_REPARSE_POINT), IntPtr.Zero);

    private static unsafe bool TryGetAttributes(SafeFileHandle h, out uint attributes)
    {
        FILE_ATTRIBUTE_TAG_INFO info;
        bool ok = GetFileInformationByHandleEx(h, FileAttributeTagInfo, &info, (uint)sizeof(FILE_ATTRIBUTE_TAG_INFO));
        attributes = ok ? info.FileAttributes : 0;
        return ok;
    }

    /// <summary>Final DOS path of an open handle without the <c>\\?\</c> prefix (UNC kept as <c>\\server\share</c>).</summary>
    internal static string? FinalPath(SafeFileHandle h)
    {
        var buffer = new char[1024];
        for (int attempt = 0; attempt < 2; attempt++)
        {
            uint len = GetFinalPathNameByHandleW(h, buffer, (uint)buffer.Length, FILE_NAME_NORMALIZED);
            if (len == 0) return null;
            if (len >= buffer.Length) { buffer = new char[len + 1]; continue; }
            string s = new(buffer, 0, (int)len);
            if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + s[8..];
            if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) return Path.TrimEndingDirectorySeparator(s[4..]);
            return Path.TrimEndingDirectorySeparator(s);
        }
        return null;
    }

    private static uint ToNativeShare(FileShare share)
    {
        uint s = 0;
        if ((share & FileShare.Read) != 0) s |= FILE_SHARE_READ;
        if ((share & FileShare.Write) != 0) s |= FILE_SHARE_WRITE;
        if ((share & FileShare.Delete) != 0) s |= FILE_SHARE_DELETE;
        return s;
    }

    private static int HResultFromWin32(int err) => err <= 0 ? err : unchecked((int)(0x80070000u | (uint)(err & 0xFFFF)));

    private static bool QueryElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return true; // unknown → keep the guard on (fail closed)
        }
    }

    // ------------------------------------------------------------------ native

    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_APPEND_DATA = 0x0004;
    private const uint FILE_LIST_DIRECTORY = 0x0001;
    private const uint FILE_READ_ATTRIBUTES = 0x0080;
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint FILE_SHARE_DELETE = 0x4;
    private const uint CREATE_NEW = 1;
    private const uint OPEN_EXISTING = 3;
    private const uint OPEN_ALWAYS = 4;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_NAME_NORMALIZED = 0x0;
    private const int FileAttributeTagInfo = 9;
    private const int ERROR_ACCESS_DENIED = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ATTRIBUTE_TAG_INFO
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle hFile, int fileInformationClass,
        void* lpFileInformation, uint dwBufferSize);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath,
        uint dwFlags);
}

/// <summary>
/// A folder chain held open by <see cref="DataDirGuard.Pin(string)"/>. While it is alive the pinned folders cannot be
/// renamed or deleted. <see cref="IsGuarded"/> is false when the guard does not apply (not elevated / outside the data dir).
/// </summary>
public sealed class DirectoryPin : IDisposable
{
    private SafeFileHandle[] _handles;

    internal DirectoryPin(string directory, string? finalDirectory, SafeFileHandle[] handles)
    {
        Directory = directory;
        FinalDirectory = finalDirectory;
        _handles = handles;
    }

    /// <summary>Full path of the pinned folder.</summary>
    public string Directory { get; }

    /// <summary>Resolved final path of the pinned folder (null when not guarded).</summary>
    internal string? FinalDirectory { get; }

    /// <summary>True when the folder chain was verified and is held open.</summary>
    public bool IsGuarded => FinalDirectory != null;

    public void Dispose()
    {
        var handles = Interlocked.Exchange(ref _handles, Array.Empty<SafeFileHandle>());
        foreach (var h in handles)
        {
            try { h.Dispose(); } catch { /* ignore */ }
        }
    }
}
