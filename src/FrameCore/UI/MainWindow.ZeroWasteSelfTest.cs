#if DEBUG
using System.ComponentModel;
using System.Windows;
using FrameCore.Core;

namespace FrameCore.UI;

/// <summary>
/// DEBUG-only runtime check of the minimized/tray mode in the real window, driven by the design preview's simulated
/// session (<c>ZB_UI_PREVIEW=boost</c> – its data arrives exactly like a real session's: off the UI thread into the pending
/// snapshot). <c>ZB_UI_ZEROWASTE_SELFTEST=run</c>: while minimized and while hidden in the tray no UI timer, no binding
/// update and no decoration clock may run, while the measurement feed keeps going; on restore the newest values must be on
/// screen at once and exactly one UI timer must run. Results as "SELFTEST ✔/✘" in the log, then the app exits.
/// </summary>
public partial class MainWindow
{
    private void ScheduleZeroWasteSelfTest()
    {
        if (Environment.GetEnvironmentVariable("ZB_UI_ZEROWASTE_SELFTEST") != "run") return;
        Loaded += async (_, _) =>
        {
            try { await RunZeroWasteSelfTest(); }
            catch (Exception ex) { Log.Error("SELFTEST", "Abbruch", ex); }
            Log.Info("SELFTEST", "zero-waste abgeschlossen");
            Application.Current.Shutdown(0);
        };
    }

    private async Task RunZeroWasteSelfTest()
    {
        int changes = 0;
        PropertyChangedEventHandler count = (_, _) => changes++;
        _vm.PropertyChanged += count;
        try
        {
            await Wait(1500);
            Check("Startbildschirm geschlossen", StartupSplash.ActiveSplashes == 0, StartupSplash.ActiveSplashes.ToString());
            Check("Sichtbar: UI-Timer läuft", _vm.IsPresentationTimerRunning);
            changes = 0;
            await Wait(2000);
            Check("Sichtbar: Anzeige wird aktualisiert", changes > 10, $"{changes} Änderungen in 2 s");
            int baseline = changes;
            _vm.Overlay.DesktopPreview = true;   // overlay shown without a game window (desktop preview)
            await Wait(400);

            foreach (var (name, hide, show) in new (string, Action, Action)[]
                     {
                         ("Minimiert", () => WindowState = WindowState.Minimized, () => { if (!IsVisible) Show(); WindowState = WindowState.Normal; Activate(); }),
                         ("Infobereich", Hide, () => { Show(); Activate(); }),
                     })
            {
                hide();
                await Wait(600);
                int versionBefore = _vm.MetricsVersion;
                string fpsBefore = _vm.FpsText;
                changes = 0;
                await Wait(3000);
                Check($"{name}: kein UI-Timer", !_vm.IsPresentationTimerRunning);
                Check($"{name}: keine Binding-Updates", changes == 0, $"{changes} Änderungen in 3 s");
                Check($"{name}: Deko-Animationen gestoppt", !Aurora.IsRunning && !Particles.IsRunning && !AmbientClock.IsTicking);
                Check($"{name}: Messung läuft weiter", _vm.MetricsVersion - versionBefore >= 8, $"{_vm.MetricsVersion - versionBefore} neue Messwerte");
                Check($"{name}: Anzeige eingefroren", _vm.FpsText == fpsBefore);
                Check($"{name}: Overlay läuft unabhängig weiter", _vm.Overlay.IsOverlayVisible);

                show();
                // synchronous with the state change: the newest snapshot is on screen without waiting for a tick
                var latest = _vm.LatestMetrics;
                string expected = latest?.Frames is { } f ? f.Fps.ToString("F0", new System.Globalization.CultureInfo("de-DE")) : "";
                Check($"{name} → wiederhergestellt: aktuelle Werte sofort", _vm.FpsText == expected, $"{_vm.FpsText} / {expected}");
                Check($"{name} → wiederhergestellt: UI-Timer läuft", _vm.IsPresentationTimerRunning);
                changes = 0;
                await Wait(2000);
                Check($"{name} → wiederhergestellt: normale Rate (keine doppelten Timer, kein Stau)", changes >= baseline / 2 && changes <= baseline * 3 / 2, $"{changes} Änderungen in 2 s (vorher {baseline})");
            }
        }
        finally { _vm.PropertyChanged -= count; }
    }
}
#endif
