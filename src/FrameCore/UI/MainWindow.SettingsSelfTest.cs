#if DEBUG
using System.Windows.Input;
using System.Windows.Threading;
using FrameCore.Core;
using FrameCore.ViewModels;

namespace FrameCore.UI;

/// <summary>
/// DEBUG-only runtime check of the settings logic through the same public view-model surface the UI binds to:
/// <c>ZB_UI_SETTINGS_SELFTEST=apply</c> changes settings (dependencies, shortcut recording with conflicts, persistence);
/// <c>ZB_UI_SETTINGS_SELFTEST=verify</c> (next start) checks that config.json restored them. Results go to the log as
/// "SELFTEST ✔/✘ …". Not compiled into Release builds.
/// </summary>
public partial class MainWindow
{
    private void ScheduleSettingsSelfTest()
    {
        string? mode = Environment.GetEnvironmentVariable("ZB_UI_SETTINGS_SELFTEST");
        if (string.IsNullOrWhiteSpace(mode)) return;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try { if (mode == "verify") VerifySettings(); else ApplySettingsSelfTest(); }
            catch (Exception ex) { Log.Error("SELFTEST", "Abbruch", ex); }
        };
        Loaded += (_, _) => t.Start();
    }

    private static void Check(string name, bool ok, string detail = "") =>
        Log.Info("SELFTEST", $"{(ok ? "✔" : "✘")} {name}{(detail.Length > 0 ? " – " + detail : "")}");

    private void ApplySettingsSelfTest()
    {
        var vm = _vm;
        // dependencies
        vm.AutoDetectGame = false;
        vm.AutoBoostOnGameStart = true;
        Check("Auto-Boost ohne Spielerkennung bleibt aus", !vm.AutoBoostOnGameStart);
        vm.CheckForUpdates = false;
        vm.AutoInstallUpdates = true;
        Check("Auto-Installation ohne Updatesuche bleibt aus", !vm.AutoInstallUpdates);
        vm.CheckForUpdates = true;
        vm.AutoInstallUpdates = true;
        vm.CheckForUpdates = false;
        Check("Updatesuche aus schaltet Auto-Installation ab", !vm.AutoInstallUpdates);

        // Elite shortcut: overlay conflict, AltGr refusal, then a valid key
        vm.CaptureEmergencyHotkeyCommand.Execute(null);
        vm.HandleSettingsCaptureKey(ModifierKeys.Control | ModifierKeys.Shift, Key.F10);
        Check("Notabschaltung-Kürzel: Overlay-Konflikt abgelehnt", vm.IsCapturingEmergencyHotkey && vm.EmergencyHotkeyHint.Contains("Overlay"), vm.EmergencyHotkeyHint);
        vm.HandleSettingsCaptureKey(ModifierKeys.Control | ModifierKeys.Alt, Key.X);
        Check("Notabschaltung-Kürzel: Strg + Alt abgelehnt", vm.IsCapturingEmergencyHotkey && vm.EmergencyHotkeyHint.Contains("AltGr"), vm.EmergencyHotkeyHint);
        vm.HandleSettingsCaptureKey(ModifierKeys.Control | ModifierKeys.Shift, Key.F9);
        Check("Notabschaltung-Kürzel gespeichert", !vm.IsCapturingEmergencyHotkey && vm.EmergencyHotkeyCaptureText == "Strg + Umschalt + F9", vm.EmergencyHotkeyCaptureText);

        // overlay shortcut may not take the Elite key
        vm.OverlayEditor.CaptureHotkeyCommand.Execute("toggle");
        vm.HandleSettingsCaptureKey(ModifierKeys.Control | ModifierKeys.Shift, Key.F9);
        Check("Overlay-Kürzel: Elite-Kombination abgelehnt", vm.OverlayEditor.CaptureHint.Contains("Notabschaltung"), vm.OverlayEditor.CaptureHint);
        vm.HandleSettingsCaptureKey(ModifierKeys.None, Key.Escape);
        Check("Esc bricht die Aufnahme ab", !vm.IsSettingsCapturing);

        // values that must survive a restart
        vm.Notifications = false;
        vm.ExitAfterGameEnd = true;
        vm.SelectThemeCommand.Execute("purple");
        vm.SettingsTab = MainViewModel.TabUpdates;
        Check("Theme angewendet", ThemeManager.Current.Id == "purple");
        Log.Info("SELFTEST", "apply abgeschlossen");
    }

    private void VerifySettings()
    {
        var vm = _vm;
        Check("Wiederhergestellt: Spielerkennung aus", !vm.AutoDetectGame);
        Check("Wiederhergestellt: Auto-Boost aus", !vm.AutoBoostOnGameStart);
        Check("Wiederhergestellt: Updatesuche aus", !vm.CheckForUpdates);
        Check("Wiederhergestellt: Benachrichtigungen aus", !vm.Notifications);
        Check("Wiederhergestellt: Nach Spielende schließen", vm.ExitAfterGameEnd);
        Check("Wiederhergestellt: Elite-Kürzel", vm.EmergencyHotkeyCaptureText == "Strg + Umschalt + F9", vm.EmergencyHotkeyCaptureText);
        Check("Wiederhergestellt: Theme", ThemeManager.Current.Id == "purple", ThemeManager.Current.Id);
        Log.Info("SELFTEST", "verify abgeschlossen");
    }
}
#endif
