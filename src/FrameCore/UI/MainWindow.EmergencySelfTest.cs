#if DEBUG
using System.Runtime.InteropServices;
using System.Windows;
using FrameCore.Core;
using FrameCore.ViewModels;

namespace FrameCore.UI;

/// <summary>
/// DEBUG-only runtime check of the global emergency stop with real key presses (keybd_event → RegisterHotKey → WM_HOTKEY),
/// against the design preview's simulated boost (<c>ZB_UI_PREVIEW=boost</c>, <c>ZB_UI_EMERGENCY_SELFTEST=run</c>):
/// the key works with the window minimized and hidden in the notification area, three rapid presses stop exactly once,
/// the boost ends (Restoring → idle), the key is released afterwards and the automatic boost stays suspended. The restore
/// itself is the regular STOP path (RestoreCoordinator, covered by the unit tests). Results as "SELFTEST ✔/✘" in the log.
/// </summary>
public partial class MainWindow
{
    private void ScheduleEmergencySelfTest()
    {
        if (Environment.GetEnvironmentVariable("ZB_UI_EMERGENCY_SELFTEST") != "run") return;
        Loaded += async (_, _) =>
        {
            try { await RunEmergencySelfTest(); }
            catch (Exception ex) { Log.Error("SELFTEST", "Abbruch", ex); }
            Log.Info("SELFTEST", "emergency abgeschlossen");
            Application.Current.Shutdown(0);
        };
    }

    private async Task RunEmergencySelfTest()
    {
        int notices = 0;
        _vm.BackgroundNotice += (_, _) => notices++;
        foreach (var (name, hide, show) in new (string, Action, Action)[]
                 {
                     ("Minimiert", () => WindowState = WindowState.Minimized, () => { if (!IsVisible) Show(); WindowState = WindowState.Normal; Activate(); }),
                     ("Infobereich", Hide, () => { Show(); Activate(); }),
                 })
        {
            if (_vm.State != AppState.Boosting) _vm.ApplyDesignPreview(ready: false, boost: true);
            await Wait(1200);
            Check($"{name}: Boost läuft, Notabschaltung registriert", _vm.State == AppState.Boosting && _vm.EmergencyHotkeyRegistered);
            hide();
            await Wait(500);
            int before = notices;
            for (int i = 0; i < 3; i++) PressEmergencyKey();   // rapid repeated presses
            await Wait(1500);
            Check($"{name}: Boost beendet (Wiederherstellung → bereit)", _vm.State == AppState.Ready, _vm.State.ToString());
            Check($"{name}: genau eine Auslösung trotz 3 Tastendrücken", notices - before == 1, $"{notices - before}");
            Check($"{name}: Tastenkürzel nach dem Boost freigegeben", !_vm.EmergencyHotkeyRegistered);
            Check($"{name}: automatischer Boost bleibt aus", _vm.EmergencyAutoBoostSuspended);
            for (int i = 0; i < 2; i++) PressEmergencyKey();  // no boost: nothing happens
            await Wait(500);
            Check($"{name}: ohne Boost keine Auslösung", notices - before == 1);
            show();
            await Wait(400);
        }
    }

    private void PressEmergencyKey()
    {
        var g = _vm.EmergencyGesture;
        var mods = new List<byte>();
        if (g.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control)) mods.Add(0x11);
        if (g.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift)) mods.Add(0x10);
        if (g.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Alt)) mods.Add(0x12);
        byte vk = (byte)g.VirtualKey;
        foreach (byte m in mods) keybd_event(m, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
        foreach (byte m in Enumerable.Reverse(mods)) keybd_event(m, 0, 2, UIntPtr.Zero);
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
}
#endif
