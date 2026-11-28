using System.Globalization;
using System.Runtime.InteropServices;

namespace ZenkaiBooster.Adaptive;

/// <summary>Contents of the "NT Kernel Logger" owner marker (format version 2).</summary>
/// <param name="Pid">Process that started the logger.</param>
/// <param name="ProcessStart">Its creation time (FILETIME) – guards against pid reuse.</param>
/// <param name="BootUtcTicks">Boot time (UTC ticks) of the boot the marker was written in.</param>
/// <param name="LoggerThreadId">Logger thread id of the session we started (0 = not yet known).</param>
/// <param name="LoggerThreadCreation">Creation time (FILETIME) of that logger thread (0 = not known).</param>
internal readonly record struct KernelLoggerMarker(int Pid, long ProcessStart, long BootUtcTicks, ulong LoggerThreadId,
    long LoggerThreadCreation);

internal enum KernelLoggerStaleAction
{
    /// <summary>Leave everything as it is (owner alive, or the running logger could not be queried – retry later).</summary>
    Keep,

    /// <summary>The marker proves nothing about the running logger: delete only the marker, never stop the logger.</summary>
    DeleteMarker,

    /// <summary>The running logger is provably the one a dead instance of this app started: stop it, delete the marker.</summary>
    StopAndDelete
}

/// <summary>
/// Proof of ownership for the global "NT Kernel Logger" fallback session. The marker in the data dir is user-writable
/// and may survive a reboot, so its owner pid alone is no proof: the running logger is only stopped when its logger
/// thread (id + creation time, read via ControlTrace/EVENT_TRACE_CONTROL_QUERY and GetThreadTimes) is exactly the one
/// recorded right after this app started the session, in the current boot. Anything else – an old boot, a foreign
/// session, an unreadable thread time, a marker of an older format – only removes the marker. Pure decision logic plus
/// two documented queries; never throws.
/// </summary>
internal static class KernelLoggerOwnership
{
    private const string FormatTag = "2";

    /// <summary>Boot markers further apart than this belong to different boots (clock adjustments stay well below).</summary>
    private static readonly TimeSpan BootTolerance = TimeSpan.FromMinutes(2);

    public static DateTime CurrentBootUtc() =>
        DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public static string Format(KernelLoggerMarker m) => string.Join(' ',
        FormatTag,
        m.Pid.ToString(CultureInfo.InvariantCulture),
        m.ProcessStart.ToString(CultureInfo.InvariantCulture),
        m.BootUtcTicks.ToString(CultureInfo.InvariantCulture),
        m.LoggerThreadId.ToString(CultureInfo.InvariantCulture),
        m.LoggerThreadCreation.ToString(CultureInfo.InvariantCulture));

    public static bool TryParse(string? text, out KernelLoggerMarker marker)
    {
        marker = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[] p = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length != 6 || p[0] != FormatTag) return false;
        if (!int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
            !long.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out long start) ||
            !long.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out long boot) ||
            !ulong.TryParse(p[4], NumberStyles.None, CultureInfo.InvariantCulture, out ulong tid) ||
            !long.TryParse(p[5], NumberStyles.None, CultureInfo.InvariantCulture, out long tcreate))
            return false;
        marker = new KernelLoggerMarker(pid, start, boot, tid, tcreate);
        return true;
    }

    /// <summary>
    /// Decides what to do with a marker. <paramref name="running"/>: logger thread of the currently running
    /// "NT Kernel Logger" (ThreadCreation 0 = not readable); null = no such session; <paramref name="queryFailed"/> = the
    /// session could not be queried at all.
    /// </summary>
    public static KernelLoggerStaleAction Decide(bool parsed, KernelLoggerMarker marker, bool ownerAlive, DateTime currentBootUtc,
        bool queryFailed, (ulong ThreadId, long ThreadCreation)? running)
    {
        if (!parsed) return KernelLoggerStaleAction.DeleteMarker; // unknown/old format: no proof → never stop anything
        if (marker.BootUtcTicks <= 0) return KernelLoggerStaleAction.DeleteMarker;
        var markerBoot = new DateTime(marker.BootUtcTicks, DateTimeKind.Utc);
        if ((markerBoot - currentBootUtc).Duration() > BootTolerance)
            return KernelLoggerStaleAction.DeleteMarker; // written in an earlier boot – ETW sessions do not survive a reboot
        if (ownerAlive) return KernelLoggerStaleAction.Keep;
        if (queryFailed) return KernelLoggerStaleAction.Keep;
        if (running is not { } r) return KernelLoggerStaleAction.DeleteMarker; // nothing running any more
        if (marker.LoggerThreadId == 0 || marker.LoggerThreadCreation == 0) return KernelLoggerStaleAction.DeleteMarker;
        if (r.ThreadId != marker.LoggerThreadId || r.ThreadCreation == 0 || r.ThreadCreation != marker.LoggerThreadCreation)
            return KernelLoggerStaleAction.DeleteMarker; // another program's session (or not provably ours)
        return KernelLoggerStaleAction.StopAndDelete;
    }

    /// <summary>
    /// Queries the running "NT Kernel Logger". Returns false when the query itself failed (e.g. access denied);
    /// <paramref name="running"/> is null when no such session exists.
    /// </summary>
    public static bool TryQueryKernelLogger(string sessionName, out (ulong ThreadId, long ThreadCreation)? running)
    {
        running = null;
        const int propsSize = 120;            // sizeof(EVENT_TRACE_PROPERTIES) on x64
        const int nameChars = 1024;
        int total = propsSize + 2 * nameChars * sizeof(char);
        IntPtr buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(total);
            unsafe { new Span<byte>((void*)buffer, total).Clear(); }
            Marshal.WriteInt32(buffer, 0, total);                                 // Wnode.BufferSize
            Marshal.WriteInt32(buffer, 44, WNODE_FLAG_TRACED_GUID);               // Wnode.Flags
            Marshal.WriteInt32(buffer, 112, propsSize + nameChars * sizeof(char)); // LogFileNameOffset
            Marshal.WriteInt32(buffer, 116, propsSize);                           // LoggerNameOffset

            int err = ControlTraceW(0, sessionName, buffer, EVENT_TRACE_CONTROL_QUERY);
            if (err == ERROR_WMI_INSTANCE_NOT_FOUND) return true;
            if (err != 0 && err != ERROR_MORE_DATA) return false;

            ulong threadId = unchecked((ulong)Marshal.ReadInt64(buffer, 104)); // LoggerThreadId
            running = (threadId, ThreadCreationTime(threadId));
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Creation time (FILETIME) of a thread, 0 when it cannot be read.</summary>
    private static long ThreadCreationTime(ulong threadId)
    {
        if (threadId == 0 || threadId > uint.MaxValue) return 0;
        IntPtr h = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, false, (uint)threadId);
        if (h == IntPtr.Zero) return 0;
        try
        {
            return GetThreadTimes(h, out long creation, out _, out _, out _) ? creation : 0;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private const int WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_CONTROL_QUERY = 0;
    private const int ERROR_MORE_DATA = 234;
    private const int ERROR_WMI_INSTANCE_NOT_FOUND = 4201;
    private const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ControlTraceW(ulong traceHandle, string instanceName, IntPtr properties, uint controlCode);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr OpenThread(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint threadId);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
