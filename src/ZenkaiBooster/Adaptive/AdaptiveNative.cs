using System.Runtime.InteropServices;

namespace ZenkaiBooster.Adaptive;

/// <summary>P/Invoke declarations used by the Adaptive Core Engine (documented Win32 APIs only).</summary>
internal static class AdaptiveNative
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>psapi K32EnumDeviceDrivers – load addresses of all kernel modules (zero when the caller lacks the right).</summary>
    [DllImport("kernel32.dll", EntryPoint = "K32EnumDeviceDrivers", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumDeviceDrivers([Out] IntPtr[]? imageBases, uint cb, out uint needed);

    [DllImport("kernel32.dll", EntryPoint = "K32GetDeviceDriverBaseNameW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint GetDeviceDriverBaseName(IntPtr imageBase, [Out] char[] baseName, uint size);

    /// <summary>Pid owning the current foreground window, 0 if none / not determinable.</summary>
    public static int ForegroundProcessId()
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
}
