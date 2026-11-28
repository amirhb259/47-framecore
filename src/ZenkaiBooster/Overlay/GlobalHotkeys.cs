using System.Runtime.InteropServices;
using System.Windows.Interop;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Overlay;

/// <summary>
/// System-wide shortcuts via RegisterHotKey (documented Win32 API – no keyboard hook, nothing is injected into the game).
/// Messages arrive on a private message-only window owned by the UI thread.
/// </summary>
public sealed class GlobalHotkeys : IDisposable
{
    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _handlers = new();
    private int _nextId = 0x4700;
    private bool _disposed;

    public GlobalHotkeys()
    {
        var p = new HwndSourceParameters("47ZenkaiBooster.Hotkeys") { ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */, Width = 0, Height = 0 };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    /// <summary>Registers a shortcut. Returns false (with a German reason) if Windows refuses it, e.g. already in use.</summary>
    public bool TryRegister(HotkeyGesture gesture, Action handler, out string? error)
    {
        error = null;
        if (_disposed) { error = "Tastenkürzel sind nicht verfügbar."; return false; }
        if (!gesture.IsValid) { error = "Ungültige Tastenkombination."; return false; }
        int id = _nextId++;
        if (!OverlayNative.RegisterHotKey(_source.Handle, id, gesture.NativeModifiers, gesture.VirtualKey))
        {
            int err = Marshal.GetLastWin32Error();
            error = err == 1409 // ERROR_HOTKEY_ALREADY_REGISTERED
                ? $"{gesture.DisplayText} wird bereits von einem anderen Programm verwendet."
                : $"{gesture.DisplayText} konnte nicht registriert werden (Win32 {err}).";
            Log.Warn("Overlay", error);
            return false;
        }
        _handlers[id] = handler;
        return true;
    }

    public void UnregisterAll()
    {
        foreach (int id in _handlers.Keys) OverlayNative.UnregisterHotKey(_source.Handle, id);
        _handlers.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == OverlayNative.WM_HOTKEY && _handlers.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            try { action(); }
            catch (Exception ex) { Log.Warn("Overlay", "Tastenkürzel-Aktion fehlgeschlagen.", ex); }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { UnregisterAll(); } catch { /* window may already be gone */ }
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
