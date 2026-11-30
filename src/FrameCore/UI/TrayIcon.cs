using System.Runtime.InteropServices;
using System.Windows.Interop;
using FrameCore.Core;

namespace FrameCore.UI;

/// <summary>
/// Notification-area icon (Shell_NotifyIconW) for "Minimierter Start im System-Tray". Left click / double click opens the
/// window, right click shows "Öffnen" / "Beenden". Uses a message-only HWND, no WinForms dependency. UI thread only.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 47;
    private const int WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    private const uint NIM_ADD = 0, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const uint MF_STRING = 0, MF_SEPARATOR = 0x800, TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 2;
    private const int CmdOpen = 1, CmdExit = 2;

    private readonly HwndSource _source;
    private readonly Action _open;
    private readonly Action _exit;
    private IntPtr _icon;
    private bool _added;

    public TrayIcon(string tooltip, Action open, Action exit)
    {
        _open = open;
        _exit = exit;
        var p = new HwndSourceParameters("47FrameCoreTray") { ParentWindow = new IntPtr(-3), WindowStyle = 0 }; // HWND_MESSAGE
        _source = new HwndSource(p);
        _source.AddHook(WndProc);

        string? exe = Environment.ProcessPath;
        if (exe != null) ExtractIconEx(exe, 0, IntPtr.Zero, out _icon, 1);
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_APP_TRAY;
        data.hIcon = _icon;
        data.szTip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        _added = Shell_NotifyIconW(NIM_ADD, ref data);
        data.uVersion = 4;
        if (_added) Shell_NotifyIconW(NIM_SETVERSION, ref data);
        if (!_added) Log.Warn("Tray", "Symbol im Infobereich konnte nicht angelegt werden.");
    }

    public bool IsVisible => _added;

    /// <summary>Windows notification from the tray icon (e.g. after an emergency stop while the window is hidden).</summary>
    public void ShowNotification(string title, string text, bool warning)
    {
        if (!_added) return;
        var data = NewData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = text.Length > 255 ? text[..255] : text;
        data.dwInfoFlags = warning ? NIIF_WARNING : NIIF_INFO;
        if (!Shell_NotifyIconW(NIM_MODIFY, ref data)) Log.Debug("Tray", "Benachrichtigung nicht angezeigt.");
    }

    private const uint NIM_MODIFY = 0x1;
    private const uint NIF_INFO = 0x10;
    private const uint NIIF_INFO = 0x1;
    private const uint NIIF_WARNING = 0x2;

    private NOTIFYICONDATAW NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _source.Handle,
        uID = 1,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_APP_TRAY) return IntPtr.Zero;
        int evt = (int)((long)lParam & 0xFFFF); // NOTIFYICON_VERSION_4: event in LOWORD(lParam)
        switch (evt)
        {
            case WM_LBUTTONUP:
            case WM_LBUTTONDBLCLK:
                _open();
                handled = true;
                break;
            case WM_RBUTTONUP:
            case WM_CONTEXTMENU:
                ShowMenu();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        try
        {
            AppendMenuW(menu, MF_STRING, CmdOpen, "Öffnen");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, CmdExit, "Beenden");
            GetCursorPos(out POINT pt);
            SetForegroundWindow(_source.Handle); // required so the menu closes when clicking elsewhere
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, _source.Handle, IntPtr.Zero);
            if (cmd == CmdOpen) _open();
            else if (cmd == CmdExit) _exit();
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = NewData();
            Shell_NotifyIconW(NIM_DELETE, ref data);
            _added = false;
        }
        if (_icon != IntPtr.Zero) { DestroyIcon(_icon); _icon = IntPtr.Zero; }
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr large, out IntPtr small, uint count);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, int id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
}

/// <summary>"Automatischer Start mit Windows": HKCU Run value (current user only, no admin rights needed).</summary>
public static class WindowsAutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "47FrameCore";
    public const string TrayArgument = "--tray";

    /// <summary>Writes or removes the Run value. Returns false (logged) when the registry refuses.</summary>
    public static bool Set(bool enabled, bool minimized) => Set(enabled, minimized, ValueName);

    internal static bool Set(bool enabled, bool minimized, string valueName)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (!enabled)
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
                return true;
            }
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            key.SetValue(valueName, $"\"{exe}\"" + (minimized ? " " + TrayArgument : ""));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Settings", "Autostart-Eintrag konnte nicht geändert werden.", ex);
            return false;
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
        catch { return false; }
    }
}
