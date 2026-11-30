using System.Text;
using FrameCore.UI;

namespace FrameCore.Tests;

/// <summary>Minimized/tray mode and start screen: structural guarantees that do not need a window (the runtime behavior
/// is checked in the real window by ZB_UI_ZEROWASTE_SELFTEST, see docs/ENTWICKLUNG.md).</summary>
public class ZeroWasteAndSplashTests
{
    private static string Source(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoPaths.Root, "src", "FrameCore" }.Concat(parts).ToArray()), Encoding.UTF8);

    [Fact]
    public void The_presentation_timer_is_only_started_through_the_visibility_check()
    {
        // every start of the dashboard timer goes through UpdatePresentationTimer (boost running AND dashboard visible)
        foreach (var file in Directory.GetFiles(Path.Combine(RepoPaths.Root, "src", "FrameCore", "ViewModels"), "*.cs"))
        {
            var lines = File.ReadAllLines(file, Encoding.UTF8).Where(l => l.Contains("_uiTimer.Start()")).ToList();
            if (Path.GetFileName(file) == "MainViewModel.cs")
                Assert.Equal(new[] { "if (run) _uiTimer.Start();" }, lines.Select(l => l.Trim()));
            else
                Assert.Empty(lines);
        }
        string vm = Source("ViewModels", "MainViewModel.cs");
        Assert.Contains("State == AppState.Boosting && _viewActivity != ViewActivity.Hidden", vm);
    }

    [Fact]
    public void The_in_game_overlay_reads_measurements_directly_not_through_the_dashboard()
    {
        // the overlay must keep working while the dashboard is frozen: it pulls the newest snapshot itself
        string vm = Source("ViewModels", "MainViewModel.cs");
        Assert.Contains("() => Volatile.Read(ref _pendingSnapshot) ?? _lastSnapshot", vm);
    }

    [Fact]
    public void Splash_has_no_artificial_delay_and_reports_real_milestones()
    {
        string splash = Source("UI", "StartupSplash.cs");
        string app = Source("App.xaml.cs");
        Assert.DoesNotContain("Thread.Sleep", splash);
        Assert.DoesNotContain("Task.Delay", splash);
        // the only timer in the splash is the Debug screenshot hook
        int timers = splash.Split("new DispatcherTimer").Length - 1;
        Assert.Equal(1, timers);
        Assert.Contains("#if DEBUG", splash[..splash.IndexOf("new DispatcherTimer", StringComparison.Ordinal)]);
        // milestones 1..5 are reported where the work actually happened, completion on the first rendered frame
        for (int step = 1; step <= 4; step++) Assert.Contains($", {step});", app);
        Assert.Contains("splash.Complete(", app);
        Assert.Contains("window.ContentRendered += onRendered;", app);
        Assert.Contains("splash?.Abort();", app);
    }

    [Fact]
    public void Splash_methods_are_safe_before_and_after_the_window_exists()
    {
        // Show returns immediately; reporting, completing and aborting never block or throw, in any order
        var splash = StartupSplash.Show(5, "v0.0.0-test");
        splash.Report("eins", 1);
        splash.Report("zu viel", 99);
        splash.Complete("fertig");
        splash.Abort();
        splash.Abort();
    }

    [Fact]
    public async Task Splash_always_closes_whatever_the_order_of_milestones()
    {
        // Regression: a milestone arriving after "complete" replaced the bar animation and the splash stayed open
        // (invisible, still animating). Every order and timing must end with no splash window left.
        var orders = new Action<StartupSplash>[]
        {
            s => { s.Report("a", 1); s.Report("b", 4); s.Complete("fertig"); },
            s => { s.Complete("fertig"); s.Report("spät", 4); },
            s => { s.Report("b", 4); s.Complete("fertig"); s.Report("noch später", 5); s.Report("x", 2); },
            s => { s.Abort(); s.Report("nach Abbruch", 3); s.Complete("fertig"); },
            s => { s.Report("a", 1); s.Abort(); },
        };
        foreach (var order in orders)
        {
            for (int delay = 0; delay <= 400; delay += 200)
            {
                var splash = StartupSplash.Show(5, "v0.0.0-test");
                if (delay > 0) await Task.Delay(delay);   // before / while / after the window appears
                order(splash);
            }
        }
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (StartupSplash.ActiveSplashes > 0 && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(0, StartupSplash.ActiveSplashes);
    }
}
