// =====================================================================================
//  Identifies the user of the interactive desktop (owner of the shell process, normally explorer.exe).
//  Needed because an elevated instance may run under a different account (over-the-shoulder UAC):
//  its HKCU then belongs to the administrator, not to the user who plays the game.
//  Chain: GetShellWindow → GetWindowThreadProcessId → OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)
//         → OpenProcessToken(TOKEN_QUERY) → GetTokenInformation(TokenUser) → ConvertSidToStringSid.
// =====================================================================================
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal static class InteractiveUser
{
    private const string Src = "GPU";

    /// <summary>String SID of the interactive desktop user, or null when it cannot be determined (no shell, access denied).</summary>
    public static string? GetShellUserSid()
    {
        try
        {
            IntPtr hwnd = Native.GetShellWindow();
            if (hwnd == IntPtr.Zero) { Log.Debug(Src, "Keine Shell gefunden – Desktop-Benutzer unbekannt"); return null; }
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;

            using var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process.IsInvalid)
            {
                Log.Debug(Src, $"Shell-Prozess {pid} nicht zu öffnen (Win32 {Marshal.GetLastWin32Error()})");
                return null;
            }
            if (!Native.OpenProcessToken(process, Native.TOKEN_QUERY, out var token) || token.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                token?.Dispose();
                Log.Debug(Src, $"Token des Shell-Prozesses {pid} nicht lesbar (Win32 {err})");
                return null;
            }
            using (token)
            {
                Native.GetTokenInformation(token, Native.TokenUser, IntPtr.Zero, 0, out int needed);
                if (needed <= 0) return null;
                IntPtr buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!Native.GetTokenInformation(token, Native.TokenUser, buffer, needed, out _))
                    {
                        Log.Debug(Src, $"TokenUser der Shell nicht lesbar (Win32 {Marshal.GetLastWin32Error()})");
                        return null;
                    }
                    // TOKEN_USER { SID_AND_ATTRIBUTES User { PSID Sid; DWORD Attributes; } }
                    IntPtr pSid = Marshal.ReadIntPtr(buffer);
                    if (pSid == IntPtr.Zero) return null;
                    if (!Native.ConvertSidToStringSid(pSid, out IntPtr pStr) || pStr == IntPtr.Zero) return null;
                    try { return Marshal.PtrToStringUni(pStr); }
                    finally { Native.LocalFree(pStr); }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Desktop-Benutzer konnte nicht ermittelt werden: {ex.Message}");
            return null;
        }
    }

    /// <summary>String SID of this process' token user, or null.</summary>
    public static string? GetCurrentUserSid()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value;
        }
        catch (Exception ex)
        {
            Log.Debug(Src, $"Eigene Benutzer-SID nicht lesbar: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// SID of the interactive user when it differs from this process' user (e.g. elevated with another
    /// administrator's credentials); null when HKCU already is the interactive user's hive or the user is unknown.
    /// </summary>
    public static string? GetForeignInteractiveSid()
    {
        string? shell = GetShellUserSid();
        if (string.IsNullOrEmpty(shell)) return null;
        string? own = GetCurrentUserSid();
        if (own != null && string.Equals(shell, own, StringComparison.OrdinalIgnoreCase)) return null;
        return shell;
    }

    private static class Native
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenUser = 1;

        [DllImport("user32.dll")]
        public static extern IntPtr GetShellWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(SafeProcessHandle processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(SafeAccessTokenHandle tokenHandle, int tokenInformationClass,
            IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "ConvertSidToStringSidW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConvertSidToStringSid(IntPtr pSid, out IntPtr stringSid);

        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr hMem);
    }
}
