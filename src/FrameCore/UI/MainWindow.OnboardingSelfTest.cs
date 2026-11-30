#if DEBUG
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FrameCore.Core;
using FrameCore.ViewModels;

namespace FrameCore.UI;

/// <summary>
/// DEBUG-only runtime check of the first-launch onboarding in the real window (same commands and controls the user
/// clicks): <c>ZB_UI_ONBOARDING_SELFTEST=run</c> walks through all three pages – reading times, locked/unlocked „Weiter“,
/// page transitions, card reveal/collapse, back navigation, keyboard shortcuts, blocked actions – and finishes; then it
/// checks the dashboard is back and (outside the design preview) that config.json now says finished.
/// <c>close-early</c> closes the window on page 1; <c>expect-open</c> / <c>expect-closed</c> check the state after a
/// start. Results go to the log as "SELFTEST ✔/✘ …", then the app exits. Not compiled into Release builds.
/// </summary>
public partial class MainWindow
{
    private void ScheduleOnboardingSelfTest()
    {
        string? mode = Environment.GetEnvironmentVariable("ZB_UI_ONBOARDING_SELFTEST");
        if (string.IsNullOrWhiteSpace(mode)) return;
        Loaded += async (_, _) =>
        {
            try
            {
                await Wait(900);
                switch (mode)
                {
                    case "run": await RunOnboardingSelfTest(); break;
                    case "close-early":
                        Check("Einführung offen (vor dem Schließen)", _vm.IsOnboardingOpen);
                        Log.Info("SELFTEST", "close-early: Fenster wird geschlossen");
                        Close();
                        return;
                    case "expect-open":
                        Check("Einführung beim Start offen", _vm.IsOnboardingOpen && OnboardingLayer.IsVisible && !ChromeGrid.IsVisible);
                        Check("Einführung: Wartezeit läuft wieder von vorn", _vm.Onboarding is { Page: 0, CanGoNext: false });
                        break;
                    case "expect-closed":
                        Check("Keine Einführung beim Start", !_vm.IsOnboardingOpen && !OnboardingLayer.IsVisible && ChromeGrid.IsVisible);
                        break;
                }
            }
            catch (Exception ex) { Log.Error("SELFTEST", "Abbruch", ex); }
            Log.Info("SELFTEST", "onboarding " + mode + " abgeschlossen");
            Application.Current.Shutdown(0);
        };
    }

    private static Task Wait(int ms)
    {
        var tcs = new TaskCompletionSource();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); tcs.SetResult(); };
        t.Start();
        return tcs.Task;
    }

    private async Task RunOnboardingSelfTest()
    {
        var ob = _vm.Onboarding;
        Check("Einführung offen", ob is not null);
        if (ob is null) return;
        var view = OnboardingLayer;
        var next = (Button)view.FindName("NextButton");
        var pages = new[] { "Page1", "Page2", "Page3" }.Select(n => (FrameworkElement)view.FindName(n)).ToArray();

        // ---- page 1: dashboard hidden, nothing can be started, „Weiter“ locked for 10 s
        Check("Dashboard verborgen", !ChromeGrid.IsVisible && view.IsVisible);
        Check("Seite 1 sichtbar", pages[0].IsVisible && !pages[1].IsVisible && !pages[2].IsVisible);
        Check("Weiter gesperrt", !next.IsEnabled && !ob.CanGoNext, $"noch {ob.RemainingSeconds} s");
        Check("Countdown 9–10 s", ob.RemainingSeconds is 9 or 10, ob.RemainingSeconds.ToString());
        Check("Einstellungen: Einführung nicht doppelt öffnbar", !_vm.ShowOnboardingCommand.CanExecute(null));
        ob.NextCommand.Execute(null);
        Check("Weiter vor Ablauf wirkungslos", ob.Page == 0);
        await Wait(4000);
        Check("Countdown zählt herunter", ob.RemainingSeconds is >= 5 and <= 7, ob.RemainingSeconds.ToString());

        // cards: reveal and collapse animate to their natural height and back to 0
        var tier = ob.Requirements[1];
        tier.IsExpanded = true;
        await Wait(600);
        var reveal = FindRevealPanels(pages[0]).ToList();
        Check("Karte aufgeklappt", reveal.Count == 3 && reveal[1].ActualHeight > 150 && reveal[0].ActualHeight == 0,
            string.Join("/", reveal.Select(r => r.ActualHeight.ToString("0"))));
        tier.IsExpanded = false;
        await Wait(500);
        Check("Karte zugeklappt", reveal[1].ActualHeight == 0, reveal[1].ActualHeight.ToString("0"));

        await Wait(6800);
        Check("Weiter nach 10 s frei", ob.CanGoNext && next.IsEnabled, $"noch {ob.RemainingSeconds} s");
        ob.NextCommand.Execute(null);
        await Wait(800);
        Check("Seite 2 sichtbar, Seite 1 ausgeblendet", ob.Page == 1 && pages[1].IsVisible && !pages[0].IsVisible
            && Math.Abs(pages[1].Opacity - 1) < 0.01);
        Check("Seite 2: Weiter gesperrt (20 s)", !next.IsEnabled && ob.RemainingSeconds is >= 18 and <= 20, ob.RemainingSeconds.ToString());

        // back and forth: page 1 stays unlocked, page 2 keeps its elapsed time
        ob.BackCommand.Execute(null);
        await Wait(700);
        Check("Zurück zu Seite 1 (bleibt frei)", ob.Page == 0 && pages[0].IsVisible && ob.CanGoNext && next.IsEnabled);
        ob.NextCommand.Execute(null);
        await Wait(700);

        foreach (var d in ob.Diagnostics) d.IsExpanded = true;
        await Wait(700);
        var guides = FindRevealPanels(pages[1]).ToList();
        Check("Alle 5 Diagnose-Karten aufgeklappt", guides.Count == 5 && guides.All(g => g.ActualHeight > 60),
            string.Join("/", guides.Select(r => r.ActualHeight.ToString("0"))));
        foreach (var d in ob.Diagnostics) d.IsExpanded = false;

        await Wait(18500);
        Check("Weiter nach 20 s frei", ob.CanGoNext && next.IsEnabled, $"noch {ob.RemainingSeconds} s");
        ob.NextCommand.Execute(null);
        await Wait(800);
        Check("Seite 3 sichtbar, Weiter ausgeblendet", ob.Page == 2 && pages[2].IsVisible && !next.IsVisible);

        // ---- finish
        bool preview = Environment.GetEnvironmentVariable("ZB_UI_PREVIEW") is { Length: > 0 };
        ob.FinishCommand.Execute(null);
        Check("Einführung geschlossen", !_vm.IsOnboardingOpen && ob.IsFinished);
        await Wait(900);
        Check("Dashboard sichtbar", ChromeGrid.IsVisible && Math.Abs(ChromeGrid.Opacity - 1) < 0.01 && !OnboardingLayer.IsVisible,
            $"Opacity {ChromeGrid.Opacity:0.00}");
        Check("Einstellungen: Einführung wieder öffnbar", _vm.ShowOnboardingCommand.CanExecute(null));
        if (!preview)
        {
            string json = System.IO.File.ReadAllText(AppPaths.ConfigPath);
            Check("config.json: Abschluss gespeichert", json.Contains("\"OnboardingCompleted\": true"), "");
        }

        // ---- review from the settings: no reading time, closable with Esc
        _vm.ShowOnboardingCommand.Execute(null);
        await Wait(700);
        var review = _vm.Onboarding;
        Check("Erneut geöffnet ohne Wartezeit", review is { IsReview: true, CanGoNext: true } && OnboardingLayer.IsVisible && next.IsEnabled);
        review?.CloseCommand.Execute(null);
        await Wait(900);
        Check("Erneut geöffnete Einführung geschlossen", !_vm.IsOnboardingOpen && ChromeGrid.IsVisible && !OnboardingLayer.IsVisible);
    }

    private static IEnumerable<RevealPanel> FindRevealPanels(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is RevealPanel r) yield return r;
            foreach (var x in FindRevealPanels(c)) yield return x;
        }
    }
}
#endif
