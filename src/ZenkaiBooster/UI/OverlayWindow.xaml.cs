using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.UI;

/// <summary>
/// Small always-on-top, click-through, non-activating metrics overlay (top-left corner of the primary work area).
/// It never takes focus or input, so it cannot interfere with the game's input handling.
/// </summary>
public partial class OverlayWindow : Window
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private int _updates;
    private IntPtr _hwnd;

    public OverlayWindow()
    {
        InitializeComponent();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + 14;
        Top = wa.Top + 14;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            if (_hwnd == IntPtr.Zero) return;

            long ex = OverlayNative.GetExStyle(_hwnd);
            ex |= OverlayNative.WS_EX_TRANSPARENT | OverlayNative.WS_EX_LAYERED |
                  OverlayNative.WS_EX_TOOLWINDOW | OverlayNative.WS_EX_NOACTIVATE;
            if (!OverlayNative.SetExStyle(_hwnd, ex, out int err))
            {
                Log.Warn("UI", $"Overlay: SetWindowLongPtr fehlgeschlagen (Win32 {err}).");
                return;
            }
            // Apply the new extended style and keep the window top-most without activating it.
            if (!OverlayNative.SetWindowPos(_hwnd, OverlayNative.HWND_TOPMOST, 0, 0, 0, 0,
                    OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE | OverlayNative.SWP_NOACTIVATE |
                    OverlayNative.SWP_FRAMECHANGED))
            {
                Log.Warn("UI", $"Overlay: SetWindowPos fehlgeschlagen (Win32 {Marshal.GetLastWin32Error()}).");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("UI", "Overlay: Fensterstil konnte nicht gesetzt werden.", ex);
        }
    }

    /// <summary>Refreshes the overlay from a metrics snapshot. Must be called on the UI thread.</summary>
    public void Update(MetricsSnapshot s)
    {
        if (s is null) return;
        try
        {
            var f = s.Frames;
            FpsText.Text = f is null ? "—" : f.Fps.ToString("F0", De);
            LowText.Text = f is null ? "—" : f.OnePercentLowFps.ToString("F0", De) + " FPS";
            FrameTimeText.Text = f is null ? "—" : f.AvgFrameTimeMs.ToString("F2", De) + " ms";

            var c = s.Cpu;
            CpuText.Text = c is null ? "—" : c.TotalPercent.ToString("F0", De) + " %";

            var g = s.Gpu;
            GpuText.Text = g?.UtilizationPercent is double u ? u.ToString("F0", De) + " %" : "—";
            TempText.Text = g?.TemperatureC is double t ? t.ToString("F0", De) + " °C" : "—";

            FpsText.Foreground = f is null ? Palette.MuteBrush
                : s.Verdict == Bottleneck.WrongGpu ? Palette.RedHotBrush : Palette.TextBrush;
            LiveDot.Fill = f is null ? Palette.WarnBrush : Palette.OkBrush;

            // Some borderless games re-order top-most windows; re-assert our z-order every few seconds.
            if (++_updates % 20 == 0 && _hwnd != IntPtr.Zero)
            {
                OverlayNative.SetWindowPos(_hwnd, OverlayNative.HWND_TOPMOST, 0, 0, 0, 0,
                    OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE | OverlayNative.SWP_NOACTIVATE);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("UI", "Overlay-Update fehlgeschlagen.", ex);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SourceInitialized -= OnSourceInitialized;
        base.OnClosing(e);
    }

    private static class OverlayNative
    {
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_TRANSPARENT = 0x00000020;
        public const long WS_EX_TOOLWINDOW = 0x00000080;
        public const long WS_EX_LAYERED = 0x00080000;
        public const long WS_EX_NOACTIVATE = 0x08000000;

        public static readonly IntPtr HWND_TOPMOST = new(-1);
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        public static long GetExStyle(IntPtr hwnd) =>
            IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64() : GetWindowLong32(hwnd, GWL_EXSTYLE);

        /// <summary>SetWindowLong(Ptr) returns the previous value, which may legitimately be 0 – so clear and check the last error.</summary>
        public static bool SetExStyle(IntPtr hwnd, long style, out int error)
        {
            Marshal.SetLastSystemError(0);
            long prev = IntPtr.Size == 8
                ? SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(style)).ToInt64()
                : SetWindowLong32(hwnd, GWL_EXSTYLE, unchecked((int)style));
            error = Marshal.GetLastWin32Error();
            return prev != 0 || error == 0;
        }
    }
}
