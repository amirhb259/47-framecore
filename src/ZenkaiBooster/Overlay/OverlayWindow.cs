using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Overlay;

/// <summary>
/// The external in-game overlay: a separate top-most, layered, non-activating tool window. It is drawn by the Desktop
/// Window Manager on top of the game – no DLL injection, no graphics hooks, no access to the game's memory.
/// In normal operation it is fully click-through (WS_EX_TRANSPARENT) and never takes focus; only in edit mode it accepts
/// mouse and keyboard input so it can be dragged and nudged.
/// </summary>
public sealed class OverlayWindow : Window
{
    private readonly OverlayView _view = new();
    private IntPtr _hwnd;
    private bool _editMode;
    private bool _dragging;
    private Point _dragStartCursor;
    private (int X, int Y) _dragStartWindow;

    /// <summary>Raised after the user moved the overlay (drag or arrow keys) – physical pixel rectangle.</summary>
    public event Action<PxRect>? PositionCommitted;
    /// <summary>Raised while dragging, before the window moves – the controller applies snapping (may adjust the position).</summary>
    public Func<int, int, int, int, (int X, int Y)>? SnapDuringDrag;
    /// <summary>Raised when the user leaves edit mode from the overlay itself (Enter / Esc).</summary>
    public event Action? EditFinished;

    public OverlayWindow()
    {
        Title = "47 ZENKAI Overlay";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Left = -32000;   // stays off-screen until the controller places it
        Top = -32000;
        Content = _view;
        SourceInitialized += (_, _) => OnSourceInitialized();
        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        LostMouseCapture += (_, _) => EndDrag(commit: true);
        KeyDown += OnKeyDown;
    }

    public IntPtr Handle => _hwnd;
    public OverlayView View => _view;
    public bool IsEditMode => _editMode;

    private void OnSourceInitialized()
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyExStyle();
    }

    /// <summary>Click-through + no activation normally; interactive (but still a tool window) in edit mode.</summary>
    private void ApplyExStyle()
    {
        if (_hwnd == IntPtr.Zero) return;
        try
        {
            long ex = OverlayNative.GetExStyle(_hwnd) | OverlayNative.WS_EX_LAYERED | OverlayNative.WS_EX_TOOLWINDOW;
            ex &= ~OverlayNative.WS_EX_APPWINDOW;
            if (_editMode) ex &= ~(OverlayNative.WS_EX_TRANSPARENT | OverlayNative.WS_EX_NOACTIVATE);
            else ex |= OverlayNative.WS_EX_TRANSPARENT | OverlayNative.WS_EX_NOACTIVATE;
            if (!OverlayNative.SetExStyle(_hwnd, ex))
                Log.Warn("Overlay", $"Fensterstil konnte nicht gesetzt werden (Win32 {Marshal.GetLastWin32Error()}).");
            OverlayNative.SetWindowPos(_hwnd, OverlayNative.HWND_TOPMOST, 0, 0, 0, 0,
                OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE | OverlayNative.SWP_NOACTIVATE | OverlayNative.SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            Log.Warn("Overlay", "Fensterstil konnte nicht gesetzt werden.", ex);
        }
    }

    public void SetEditMode(bool edit)
    {
        if (_editMode == edit) return;
        _editMode = edit;
        IsHitTestVisible = edit;
        Focusable = edit;
        _view.EditMode = edit;
        ApplyExStyle();
        if (edit)
        {
            // Keyboard nudging needs focus; this only happens after the user explicitly entered edit mode.
            Activate();
            Keyboard.Focus(this);
        }
        else if (_dragging) EndDrag(commit: true);
    }

    /// <summary>Current window rectangle in physical pixels.</summary>
    public PxRect CurrentRect()
    {
        if (_hwnd != IntPtr.Zero && OverlayNative.GetWindowRect(_hwnd, out var r)) return OverlayNative.ToPx(r);
        return default;
    }

    /// <summary>Moves the window (physical pixels) and re-asserts top-most without activating it.</summary>
    public void MoveTo(int x, int y)
    {
        if (_hwnd == IntPtr.Zero) return;
        OverlayNative.SetWindowPos(_hwnd, OverlayNative.HWND_TOPMOST, x, y, 0, 0,
            OverlayNative.SWP_NOSIZE | OverlayNative.SWP_NOACTIVATE | OverlayNative.SWP_NOOWNERZORDER);
    }

    /// <summary>
    /// Puts the overlay back on top of the top-most band. Games in (borderless) full screen are often top-most themselves
    /// and move in front of us whenever they are activated – this is called on every foreground change and refresh.
    /// </summary>
    public void BringToTop()
    {
        if (_hwnd == IntPtr.Zero) return;
        OverlayNative.SetWindowPos(_hwnd, OverlayNative.HWND_TOPMOST, 0, 0, 0, 0,
            OverlayNative.SWP_NOMOVE | OverlayNative.SWP_NOSIZE | OverlayNative.SWP_NOACTIVATE | OverlayNative.SWP_NOOWNERZORDER);
    }

    // ------------------------------------------------------------------ edit mode input
    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_editMode || _view.Settings.Locked) return;
        var r = CurrentRect();
        _dragStartWindow = (r.Left, r.Top);
        _dragStartCursor = CursorPx();
        _dragging = CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var c = CursorPx();
        int x = _dragStartWindow.X + (int)Math.Round(c.X - _dragStartCursor.X);
        int y = _dragStartWindow.Y + (int)Math.Round(c.Y - _dragStartCursor.Y);
        var r = CurrentRect();
        if (SnapDuringDrag is { } snap) (x, y) = snap(x, y, r.Width, r.Height);
        MoveTo(x, y);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        EndDrag(commit: true);
        e.Handled = true;
    }

    private void EndDrag(bool commit)
    {
        if (!_dragging) return;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (commit) PositionCommitted?.Invoke(CurrentRect());
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!_editMode) return;
        if (e.Key is Key.Enter or Key.Escape)
        {
            EditFinished?.Invoke();
            e.Handled = true;
            return;
        }
        if (_view.Settings.Locked) return;
        int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
        int dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
        int dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
        if (dx == 0 && dy == 0) return;
        var r = CurrentRect();
        MoveTo(r.Left + dx, r.Top + dy);
        PositionCommitted?.Invoke(CurrentRect());
        e.Handled = true;
    }

    private static Point CursorPx() => GetCursorPos(out POINT p) ? new Point(p.X, p.Y) : default;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT p);
}
