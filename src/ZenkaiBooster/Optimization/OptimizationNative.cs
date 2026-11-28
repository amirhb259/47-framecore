using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;
using System.IO;

namespace ZenkaiBooster.Optimization;

/// <summary>Kernel object handle (process, thread, toolhelp snapshot) closed with CloseHandle.</summary>
internal sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeKernelHandle() : base(true) { }
    protected override bool ReleaseHandle() => OptimizationNative.CloseHandle(handle);
}

/// <summary>Service control manager / service handle closed with CloseServiceHandle.</summary>
internal sealed class SafeServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeServiceHandle() : base(true) { }
    protected override bool ReleaseHandle() => OptimizationNative.CloseServiceHandle(handle);
}

/// <summary>P/Invoke declarations and small helpers shared by the Optimization module.</summary>
internal static class OptimizationNative
{
    // ---------------------------------------------------------------- error codes
    public const int ERROR_SUCCESS = 0;
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_INVALID_PARAMETER = 87;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;
    public const int ERROR_NO_MORE_ITEMS = 259;
    public const int ERROR_MORE_DATA = 234;
    public const int ERROR_NO_MORE_FILES = 18;
    public const int ERROR_DEPENDENT_SERVICES_RUNNING = 1051;
    public const int ERROR_SERVICE_REQUEST_TIMEOUT = 1053;
    public const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
    public const int ERROR_SERVICE_DISABLED = 1058;
    public const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
    public const int ERROR_SERVICE_CANNOT_ACCEPT_CTRL = 1061;
    public const int ERROR_SERVICE_NOT_ACTIVE = 1062;
    public const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072;

    // ---------------------------------------------------------------- process / thread access rights
    public const uint PROCESS_SET_INFORMATION = 0x0200;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint PROCESS_SET_LIMITED_INFORMATION = 0x2000;
    public const uint THREAD_SET_INFORMATION = 0x0020;

    // ---------------------------------------------------------------- priority classes
    public const uint IDLE_PRIORITY_CLASS = 0x00000040;
    public const uint BELOW_NORMAL_PRIORITY_CLASS = 0x00004000;
    public const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    public const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x00008000;
    public const uint HIGH_PRIORITY_CLASS = 0x00000080;
    public const uint REALTIME_PRIORITY_CLASS = 0x00000100;

    // ---------------------------------------------------------------- power throttling (QoS)
    public const int ProcessPowerThrottling = 4;          // PROCESS_INFORMATION_CLASS
    public const int ThreadPowerThrottling = 3;           // THREAD_INFORMATION_CLASS
    public const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    public const uint THREAD_POWER_THROTTLING_CURRENT_VERSION = 1;
    public const uint POWER_THROTTLING_EXECUTION_SPEED = 0x1; // PROCESS_/THREAD_POWER_THROTTLING_EXECUTION_SPEED
    public const uint PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct THREAD_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    // ---------------------------------------------------------------- memory priority (SetProcessInformation)
    public const int ProcessMemoryPriority = 0;           // PROCESS_INFORMATION_CLASS
    public const uint MEMORY_PRIORITY_VERY_LOW = 1;
    public const uint MEMORY_PRIORITY_LOW = 2;
    public const uint MEMORY_PRIORITY_MEDIUM = 3;
    public const uint MEMORY_PRIORITY_BELOW_NORMAL = 4;
    public const uint MEMORY_PRIORITY_NORMAL = 5;

    /// <summary>Memory priority a measured background contender is lowered to (from Normal).</summary>
    public const uint ContenderMemoryPriority = MEMORY_PRIORITY_LOW;

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_PRIORITY_INFORMATION
    {
        public uint MemoryPriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_MEMORY_COUNTERS
    {
        public uint cb;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
    }

    // ---------------------------------------------------------------- toolhelp
    public const uint TH32CS_SNAPTHREAD = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    public struct THREADENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ThreadID;
        public uint th32OwnerProcessID;
        public int tpBasePri;
        public int tpDeltaPri;
        public uint dwFlags;
    }

    // ---------------------------------------------------------------- services
    public const uint SC_MANAGER_CONNECT = 0x0001;
    public const uint SERVICE_QUERY_CONFIG = 0x0001;
    public const uint SERVICE_QUERY_STATUS = 0x0004;
    public const uint SERVICE_AUTO_START = 0x00000002;   // dwStartType (also delayed auto start)
    public const uint SERVICE_DEMAND_START = 0x00000003; // dwStartType
    public const uint SERVICE_DISABLED = 0x00000004;     // dwStartType
    public const uint SERVICE_START = 0x0010;
    public const uint SERVICE_STOP = 0x0020;
    public const uint SERVICE_CONTROL_STOP = 0x00000001;
    public const uint SERVICE_ACCEPT_STOP = 0x00000001;
    public const int SC_STATUS_PROCESS_INFO = 0;

    public const uint SERVICE_STOPPED = 1;
    public const uint SERVICE_START_PENDING = 2;
    public const uint SERVICE_STOP_PENDING = 3;
    public const uint SERVICE_RUNNING = 4;
    public const uint SERVICE_CONTINUE_PENDING = 5;
    public const uint SERVICE_PAUSE_PENDING = 6;
    public const uint SERVICE_PAUSED = 7;

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    // ---------------------------------------------------------------- power
    public const uint ACCESS_SCHEME = 16; // POWER_DATA_ACCESSOR

    // ================================================================= kernel32
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern SafeKernelHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern SafeKernelHandle OpenThread(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetPriorityClass(SafeKernelHandle hProcess);

    /// <summary>FILETIME values as 64-bit integers (100-ns units); kernel/user = CPU time used so far.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessTimes(SafeKernelHandle hProcess, out long creationTime, out long exitTime,
        out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetPriorityClass(SafeKernelHandle hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessInformation(SafeKernelHandle hProcess, int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessInformation(SafeKernelHandle hProcess, int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetProcessInformation")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessMemoryPriorityInformation(SafeKernelHandle hProcess, int processInformationClass,
        ref MEMORY_PRIORITY_INFORMATION processInformation, uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetProcessInformation")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessMemoryPriorityInformation(SafeKernelHandle hProcess, int processInformationClass,
        ref MEMORY_PRIORITY_INFORMATION processInformation, uint processInformationSize);

    /// <summary>I/O counters of a process (handle needs PROCESS_QUERY_LIMITED_INFORMATION).</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessIoCounters(SafeKernelHandle hProcess, out IO_COUNTERS ioCounters);

    /// <summary>psapi GetProcessMemoryInfo (kernel32 K32 export; PROCESS_QUERY_LIMITED_INFORMATION suffices).</summary>
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "K32GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessMemoryInfo(SafeKernelHandle hProcess, out PROCESS_MEMORY_COUNTERS counters, uint cb);

    /// <summary>psapi EnumProcesses (kernel32 K32 export). <paramref name="bytesReturned"/> is in bytes.</summary>
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "K32EnumProcesses")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumProcesses([Out] uint[] processIds, uint cb, out uint bytesReturned);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>Pid owning the current foreground window, 0 if none / not determinable.</summary>
    public static int GetForegroundProcessId()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;
            return GetWindowThreadProcessId(hwnd, out uint pid) == 0 ? 0 : unchecked((int)pid);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Current memory priority (MEMORY_PRIORITY_* 1..5) of a process; false with Win32 error when it cannot be read
    /// (GetProcessInformation / ProcessMemoryPriority, Windows 8+).
    /// </summary>
    public static bool TryGetMemoryPriority(SafeKernelHandle hProcess, out uint priority, out int error)
    {
        priority = 0;
        error = 0;
        var info = new MEMORY_PRIORITY_INFORMATION();
        try
        {
            if (!GetProcessMemoryPriorityInformation(hProcess, ProcessMemoryPriority, ref info,
                    (uint)Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>()))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }
        }
        catch (EntryPointNotFoundException)
        {
            error = ERROR_INVALID_PARAMETER;
            return false;
        }
        priority = info.MemoryPriority;
        return true;
    }

    public static bool SetMemoryPriority(SafeKernelHandle hProcess, uint priority)
    {
        var info = new MEMORY_PRIORITY_INFORMATION { MemoryPriority = priority };
        try
        {
            return SetProcessMemoryPriorityInformation(hProcess, ProcessMemoryPriority, ref info,
                (uint)Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>());
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetThreadInformation(SafeKernelHandle hThread, int threadInformationClass,
        ref THREAD_POWER_THROTTLING_STATE threadInformation, uint threadInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern SafeKernelHandle CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Thread32First(SafeKernelHandle hSnapshot, ref THREADENTRY32 lpte);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Thread32Next(SafeKernelHandle hSnapshot, ref THREADENTRY32 lpte);

    /// <summary>Buffer receives variable-size SYSTEM_CPU_SET_INFORMATION records (pass null to query the size).</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetSystemCpuSetInformation([Out] byte[]? information, uint bufferLength,
        out uint returnedLength, IntPtr process, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessDefaultCpuSets(SafeKernelHandle process, [Out] uint[]? cpuSetIds,
        uint cpuSetIdCount, out uint requiredIdCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessDefaultCpuSets(SafeKernelHandle process, uint[]? cpuSetIds, uint cpuSetIdCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageName(SafeKernelHandle hProcess, uint dwFlags,
        [Out] char[] lpExeName, ref uint lpdwSize);

    // ================================================================= powrprof (functions return a Win32 error code)
    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint acValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint dcValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, uint acValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, uint dcValueIndex);

    /// <summary>Scheme friendly name: subgroup/setting = NULL. Buffer = null queries the size in bytes.</summary>
    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, [Out] byte[]? buffer, ref uint bufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    public static extern uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags, uint index, [Out] byte[]? buffer, ref uint bufferSize);

    // ================================================================= advapi32 (service control)
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenSCManagerW")]
    public static extern SafeServiceHandle OpenSCManager(string? machineName, string? databaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenServiceW")]
    public static extern SafeServiceHandle OpenService(SafeServiceHandle hSCManager, string serviceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceStatusEx(SafeServiceHandle hService, int infoLevel,
        out SERVICE_STATUS_PROCESS buffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ControlService(SafeServiceHandle hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "StartServiceW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool StartService(SafeServiceHandle hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseServiceHandle(IntPtr hSCObject);

    /// <summary>Buffer receives a QUERY_SERVICE_CONFIGW (IntPtr.Zero + 0 queries the required size).</summary>
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryServiceConfigW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceConfig(SafeServiceHandle hService, IntPtr lpServiceConfig, uint cbBufSize,
        out uint pcbBytesNeeded);

    /// <summary>dwStartType of a service (handle needs SERVICE_QUERY_CONFIG); null with Win32 error on failure.</summary>
    public static uint? GetServiceStartType(SafeServiceHandle svc, out int error)
    {
        error = 0;
        if (!QueryServiceConfig(svc, IntPtr.Zero, 0, out uint needed))
        {
            error = Marshal.GetLastWin32Error();
            if (error != ERROR_INSUFFICIENT_BUFFER || needed == 0) return null;
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint size = Math.Max(needed, 64u);
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (QueryServiceConfig(svc, buf, size, out uint again))
                {
                    error = 0;
                    // QUERY_SERVICE_CONFIGW: DWORD dwServiceType; DWORD dwStartType; …
                    return unchecked((uint)Marshal.ReadInt32(buf, 4));
                }
                error = Marshal.GetLastWin32Error();
                if (error != ERROR_INSUFFICIENT_BUFFER || again == 0) return null;
                needed = again;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        return null;
    }

    // ================================================================= helpers
    public static string ErrorText(int error)
    {
        try { return $"{error} ({new Win32Exception(error).Message})"; }
        catch { return error.ToString(CultureInfo.InvariantCulture); }
    }

    public static int Rank(uint priorityClass) => priorityClass switch
    {
        IDLE_PRIORITY_CLASS => 0,
        BELOW_NORMAL_PRIORITY_CLASS => 1,
        NORMAL_PRIORITY_CLASS => 2,
        ABOVE_NORMAL_PRIORITY_CLASS => 3,
        HIGH_PRIORITY_CLASS => 4,
        REALTIME_PRIORITY_CLASS => 5,
        _ => -1
    };

    public static string PriorityName(uint priorityClass) => priorityClass switch
    {
        IDLE_PRIORITY_CLASS => "Niedrig",
        BELOW_NORMAL_PRIORITY_CLASS => "Niedriger als normal",
        NORMAL_PRIORITY_CLASS => "Normal",
        ABOVE_NORMAL_PRIORITY_CLASS => "Höher als normal",
        HIGH_PRIORITY_CLASS => "Hoch",
        REALTIME_PRIORITY_CLASS => "Echtzeit",
        _ => "0x" + priorityClass.ToString("X", CultureInfo.InvariantCulture)
    };

    public static bool SetProcessThrottling(SafeKernelHandle hProcess, uint controlMask, uint stateMask)
    {
        var s = new PROCESS_POWER_THROTTLING_STATE
        {
            Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = controlMask,
            StateMask = stateMask
        };
        return SetProcessInformation(hProcess, ProcessPowerThrottling, ref s, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
    }

    /// <summary>
    /// Current PROCESS_POWER_THROTTLING_STATE of a process (GetProcessInformation, supported on Windows 11; handle needs
    /// PROCESS_QUERY_LIMITED_INFORMATION). False with Win32 error when the state cannot be read.
    /// </summary>
    public static bool TryGetProcessThrottling(SafeKernelHandle hProcess, out uint controlMask, out uint stateMask, out int error)
    {
        controlMask = 0;
        stateMask = 0;
        error = 0;
        var s = new PROCESS_POWER_THROTTLING_STATE { Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION };
        try
        {
            if (!GetProcessInformation(hProcess, ProcessPowerThrottling, ref s, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }
        }
        catch (EntryPointNotFoundException)
        {
            error = ERROR_INVALID_PARAMETER;
            return false;
        }
        controlMask = s.ControlMask;
        stateMask = s.StateMask & s.ControlMask;
        return true;
    }

    /// <summary>
    /// Write-ahead journaling that never lets a change through without a durable entry: returns null (logged) when
    /// <see cref="IChangeJournal.Record"/> throws (e.g. JournalWriteException) – the caller must then NOT apply the change.
    /// </summary>
    public static JournalEntry? TryRecord(IChangeJournal journal, string src, string kind, string description,
        IDictionary<string, string> data)
    {
        try
        {
            return journal.Record(kind, description, data);
        }
        catch (Exception ex)
        {
            Log.Error(src, $"Journal nicht schreibbar – Änderung wird NICHT vorgenommen: {description}", ex);
            return null;
        }
    }

    /// <summary>journal.Remove that never throws (logged).</summary>
    public static void TryRemove(IChangeJournal journal, string src, string entryId)
    {
        try { journal.Remove(entryId); }
        catch (Exception ex) { Log.Warn(src, $"Journal-Eintrag {entryId} konnte nicht entfernt werden", ex); }
    }

    public static bool SetThreadThrottling(SafeKernelHandle hThread, uint controlMask, uint stateMask)
    {
        var s = new THREAD_POWER_THROTTLING_STATE
        {
            Version = THREAD_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = controlMask,
            StateMask = stateMask
        };
        return SetThreadInformation(hThread, ThreadPowerThrottling, ref s, (uint)Marshal.SizeOf<THREAD_POWER_THROTTLING_STATE>());
    }

    /// <summary>Thread ids of a process via a Toolhelp32 snapshot. Null (with Win32 error) if the snapshot fails.</summary>
    public static List<int>? GetThreadIds(int pid, out int error)
    {
        error = 0;
        var result = new List<int>();
        using SafeKernelHandle snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }

        uint size = (uint)Marshal.SizeOf<THREADENTRY32>();
        var te = new THREADENTRY32 { dwSize = size };
        if (!Thread32First(snap, ref te))
        {
            error = Marshal.GetLastWin32Error();
            return error == ERROR_NO_MORE_FILES ? result : null;
        }

        do
        {
            // Entries shorter than the owner-pid field are skipped (documented dwSize contract).
            if (te.dwSize >= 16 && te.th32OwnerProcessID == (uint)pid)
                result.Add(unchecked((int)te.th32ThreadID));
            te.dwSize = size;
        } while (Thread32Next(snap, ref te));

        return result;
    }

    /// <summary>
    /// Owner pid of every thread in the system (one Toolhelp32 snapshot) for the given thread ids; unknown ids are left out.
    /// Null (with Win32 error) if the snapshot fails.
    /// </summary>
    public static Dictionary<int, int>? GetThreadOwners(IReadOnlySet<int> threadIds, out int error)
    {
        error = 0;
        var result = new Dictionary<int, int>(threadIds.Count);
        if (threadIds.Count == 0) return result;
        using SafeKernelHandle snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }

        uint size = (uint)Marshal.SizeOf<THREADENTRY32>();
        var te = new THREADENTRY32 { dwSize = size };
        if (!Thread32First(snap, ref te))
        {
            error = Marshal.GetLastWin32Error();
            return error == ERROR_NO_MORE_FILES ? result : null;
        }
        do
        {
            if (te.dwSize >= 16)
            {
                int tid = unchecked((int)te.th32ThreadID);
                if (threadIds.Contains(tid)) result[tid] = unchecked((int)te.th32OwnerProcessID);
            }
            te.dwSize = size;
        } while (Thread32Next(snap, ref te));
        return result;
    }

    /// <summary>Terminal-services session of a process, null if it cannot be determined.</summary>
    public static uint? GetSessionId(int pid)
    {
        if (pid < 0) return null;
        return ProcessIdToSessionId((uint)pid, out uint session) ? session : null;
    }

    public static uint? CurrentSessionId => GetSessionId(Environment.ProcessId);

    /// <summary>
    /// Live check behind every process-related restore (journal replay guard): null when <paramref name="pid"/> is a
    /// process this app could have changed (see <see cref="RestoreGuards.CheckProcessTarget"/>), else the reason.
    /// </summary>
    public static string? CheckRestoreTarget(int pid) =>
        RestoreGuards.CheckProcessTarget(pid, Environment.ProcessId, GetSessionId(pid), CurrentSessionId, GetImagePath(pid));

    /// <summary>Full Win32 image path of a process (PROCESS_QUERY_LIMITED_INFORMATION), null if not permitted.</summary>
    public static string? GetImagePath(int pid)
    {
        using SafeKernelHandle h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        var buf = new char[32768];
        uint len = (uint)buf.Length;
        return QueryFullProcessImageName(h, 0, buf, ref len) && len > 0 ? new string(buf, 0, (int)len) : null;
    }

    // ---------------------------------------------------------------- journal data parsing
    public static bool TryGetInt(JournalEntry e, string key, out int value) =>
        int.TryParse(e.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    public static bool TryGetLong(JournalEntry e, string key, out long value) =>
        long.TryParse(e.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    public static bool TryGetUInt(JournalEntry e, string key, out uint value) =>
        uint.TryParse(e.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    public static string Inv(long v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Inv(uint v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Inv(int v) => v.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Starts programs WITHOUT our (elevated) token: the launch is executed by the interactive desktop shell (explorer.exe)
/// through IShellWindows → desktop IShellView → IShellFolderViewDual.Application (IShellDispatch2).ShellExecute – the
/// documented "launch un-elevated from an elevated process" pattern. Also validates OneDrive image paths.
/// </summary>
internal static class UnelevatedShell
{
    private const string Src = "Background";

    private static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IID_IShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid FOLDERID_LocalAppData = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");

    private const int CSIDL_DESKTOP = 0;
    private const int SWC_DESKTOP = 8;
    private const int SWFO_NEEDDISPATCH = 1;
    private const uint SVGIO_BACKGROUND = 0;
    private const uint TOKEN_IMPERSONATE = 0x0004;
    private const uint TOKEN_QUERY = 0x0008;

    // ---------------------------------------------------------------- COM interfaces (vtable order from exdisp.idl / shobjidl.idl)
    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object Item([In] object index);
        [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
        void Register([MarshalAs(UnmanagedType.IDispatch)] object pid, int hwnd, int swClass, out int plCookie);
        void RegisterPending(int lThreadId, [In] ref object pvarloc, [In] ref object pvarlocRoot, int swClass, out int plCookie);
        void Revoke(int lCookie);
        void OnNavigate(int lCookie, [In] ref object pvarLoc);
        void OnActivated(int lCookie, [MarshalAs(UnmanagedType.VariantBool)] bool fActive);
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW([In] ref object pvarLoc, [In] ref object pvarLocRoot, int swClass, out int phwnd, int swfwOptions);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IComServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppvObject);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
        [PreserveSig] int ContextSensitiveHelp(int fEnterMode);
        [PreserveSig] int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);
        [PreserveSig] int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);
        [PreserveSig] int RemoveMenusSB(IntPtr hmenuShared);
        [PreserveSig] int SetStatusTextSB(IntPtr pszStatusText);
        [PreserveSig] int EnableModelessSB(int fEnable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);
        [PreserveSig] int BrowseObject(IntPtr pidl, uint wFlags);
        [PreserveSig] int GetViewStateStream(uint grfMode, out IntPtr ppStrm);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr phwnd);
        [PreserveSig] int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView ppshv);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
        [PreserveSig] int ContextSensitiveHelp(int fEnterMode);
        [PreserveSig] int TranslateAccelerator(IntPtr pmsg);
        [PreserveSig] int EnableModeless(int fEnable);
        [PreserveSig] int UIActivate(uint uState);
        [PreserveSig] int Refresh();
        [PreserveSig] int CreateViewWindow(IntPtr psvPrevious, IntPtr pfs, IntPtr psb, IntPtr prcView, out IntPtr phWnd);
        [PreserveSig] int DestroyViewWindow();
        [PreserveSig] int GetCurrentInfo(IntPtr pfs);
        [PreserveSig] int AddPropertySheetPages(uint dwReserved, IntPtr pfn, IntPtr lparam);
        [PreserveSig] int SaveViewState();
        [PreserveSig] int SelectItem(IntPtr pidlItem, uint uFlags);
        [PreserveSig] int GetItemObject(uint uItem, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    // ---------------------------------------------------------------- user32 / advapi32 / shell32
    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeKernelHandle processHandle, uint desiredAccess, out SafeKernelHandle tokenHandle);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, SafeKernelHandle hToken, out IntPtr ppszPath);

    /// <summary>True when an interactive desktop shell (the process owning the shell window) is running.</summary>
    public static bool ShellAvailable => GetShellWindow() != IntPtr.Zero;

    /// <summary>
    /// Runs <paramref name="file"/> through the desktop shell, i.e. with the shell's (un-elevated) token and environment.
    /// The launch is asynchronous. Returns false (with a reason) when no shell is available or the request failed –
    /// in that case nothing was started. Never falls back to an elevated launch.
    /// </summary>
    public static bool ShellExecute(string file, string arguments, string? directory, out string? error)
    {
        error = null;
        if (!ShellAvailable)
        {
            error = "keine Desktop-Shell (explorer.exe) aktiv";
            return false;
        }

        object? windows = null, desktop = null, browserObj = null, view = null, viewDisp = null, app = null;
        try
        {
            Type? t = Type.GetTypeFromCLSID(CLSID_ShellWindows, throwOnError: false);
            if (t is null) { error = "ShellWindows nicht registriert"; return false; }
            windows = Activator.CreateInstance(t);
            if (windows is not IShellWindows shellWindows) { error = "IShellWindows nicht verfügbar"; return false; }

            object loc = CSIDL_DESKTOP;
            object root = null!;
            desktop = shellWindows.FindWindowSW(ref loc, ref root, SWC_DESKTOP, out _, SWFO_NEEDDISPATCH);
            if (desktop is not IComServiceProvider sp) { error = "Desktop-Fenster der Shell nicht gefunden"; return false; }

            Guid sid = SID_STopLevelBrowser, iidBrowser = IID_IShellBrowser;
            int hr = sp.QueryService(ref sid, ref iidBrowser, out browserObj);
            if (hr < 0 || browserObj is not IShellBrowser browser) { error = $"IShellBrowser nicht verfügbar (0x{hr:X8})"; return false; }

            hr = browser.QueryActiveShellView(out IShellView shellView);
            view = shellView;
            if (hr < 0 || shellView is null) { error = $"Shell-Ansicht nicht verfügbar (0x{hr:X8})"; return false; }

            Guid iidDispatch = IID_IDispatch;
            hr = shellView.GetItemObject(SVGIO_BACKGROUND, ref iidDispatch, out viewDisp);
            if (hr < 0 || viewDisp is null) { error = $"Shell-Ansichtsobjekt nicht verfügbar (0x{hr:X8})"; return false; }

            // IShellFolderViewDual.Application → IShellDispatch2 (late bound via IDispatch).
            dynamic folderView = viewDisp;
            app = (object)folderView.Application;
            if (app is null) { error = "Shell-Anwendungsobjekt nicht verfügbar"; return false; }
            dynamic shellDispatch = app;
            shellDispatch.ShellExecute(file, arguments ?? "", directory ?? "", "open", 0 /* SW_HIDE */);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            foreach (object? o in new[] { app, viewDisp, view, browserObj, desktop, windows })
            {
                if (o is not null && Marshal.IsComObject(o))
                {
                    try { Marshal.ReleaseComObject(o); } catch { /* ignore */ }
                }
            }
        }
    }

    /// <summary>LocalAppData of the user owning the desktop shell (may differ from ours with over-the-shoulder elevation).</summary>
    private static string? GetShellUserLocalAppData()
    {
        try
        {
            IntPtr hwnd = GetShellWindow();
            if (hwnd == IntPtr.Zero) return null;
            if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid == 0) return null;
            using SafeKernelHandle proc = OptimizationNative.OpenProcess(OptimizationNative.PROCESS_QUERY_LIMITED_INFORMATION, false, (int)pid);
            if (proc.IsInvalid) return null;
            if (!OpenProcessToken(proc, TOKEN_QUERY | TOKEN_IMPERSONATE, out SafeKernelHandle token)) return null;
            using (token)
            {
                Guid id = FOLDERID_LocalAppData;
                int hr = SHGetKnownFolderPath(ref id, 0, token, out IntPtr p);
                try { return hr >= 0 && p != IntPtr.Zero ? Marshal.PtrToStringUni(p) : null; }
                finally { if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p); }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"AppData des Shell-Benutzers nicht ermittelbar: {ex.Message}");
            return null;
        }
    }

    // ---------------------------------------------------------------- Authenticode (wintrust.dll)
    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    /// <summary>
    /// True when <paramref name="path"/> carries a valid Authenticode signature (WinVerifyTrust, no network revocation
    /// lookup) whose signer is Microsoft Corporation. Any failure → false.
    /// </summary>
    public static bool IsMicrosoftSigned(string path)
    {
        IntPtr pFile = IntPtr.Zero;
        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = path
            };
            pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = pFile,
                dwStateAction = WTD_STATEACTION_VERIFY,
                dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            int hr = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            if (hr != 0)
            {
                Log.Warn(Src, $"Signatur von „{path}“ ungültig (WinVerifyTrust 0x{hr:X8})");
                return false;
            }

#pragma warning disable SYSLIB0057 // CreateFromSignedFile: reads the (already verified) Authenticode signer certificate
            using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(
                System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            string org = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
            bool microsoft = cert.Subject.Contains("O=Microsoft Corporation", StringComparison.OrdinalIgnoreCase);
            if (!microsoft) Log.Warn(Src, $"„{path}“ ist nicht von Microsoft signiert (Signierer: {org})");
            return microsoft;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"Signatur von „{path}“ nicht prüfbar", ex);
            return false;
        }
        finally
        {
            if (pFile != IntPtr.Zero)
            {
                Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
                Marshal.FreeHGlobal(pFile);
            }
        }
    }

    /// <summary>
    /// True only for the genuine OneDrive install locations: &lt;LocalAppData&gt;\Microsoft\OneDrive\OneDrive.exe (ours or the
    /// shell user's) or %ProgramFiles%[ (x86)]\Microsoft OneDrive\OneDrive.exe, and only when the file is Authenticode-signed
    /// by Microsoft Corporation (when it exists).
    /// </summary>
    public static bool IsTrustedOneDrivePath(string? path)
    {
        if (!IsOneDriveInstallLocation(path)) return false;
        string full = Path.GetFullPath(path!.Trim());
        return !File.Exists(full) || IsMicrosoftSigned(full);
    }

    private static bool IsOneDriveInstallLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path.Trim());
            if (!string.Equals(Path.GetFileName(full), "OneDrive.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string? dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir)) return false;

            var allowed = new List<string>();
            void Add(string? baseDir, string sub)
            {
                if (string.IsNullOrWhiteSpace(baseDir)) return;
                try { allowed.Add(Path.GetFullPath(Path.Combine(baseDir, sub))); }
                catch { /* ignore malformed */ }
            }
            Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\OneDrive");
            Add(GetShellUserLocalAppData(), @"Microsoft\OneDrive");
            Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive");
            Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive");

            string normDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return allowed.Any(a => string.Equals(a.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                normDir, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }
}
