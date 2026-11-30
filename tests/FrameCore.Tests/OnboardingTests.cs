using System.Reflection;
using System.Text;
using FrameCore.Core;
using FrameCore.ViewModels;

namespace FrameCore.Tests;

/// <summary>First-launch onboarding: reading times (monotonic clock), navigation, completion, persistence semantics for new
/// and existing installations, the published content and the Release gate for the demo/preview mode.</summary>
public class OnboardingTests
{
    /// <summary>Manual monotonic clock in TimeSpan ticks.</summary>
    private sealed class FakeClock
    {
        public long Now;
        public void Advance(double seconds) => Now += TimeSpan.FromSeconds(seconds).Ticks;
        public Func<long> Source => () => Now;
    }

    private static OnboardingViewModel Create(OnboardingMode mode, FakeClock clock, Action? finished = null, Action? closed = null,
        List<string>? opened = null) =>
        new(mode, finished ?? (() => { }), closed, url => opened?.Add(url), clock.Source, TimeSpan.TicksPerSecond);

    // ------------------------------------------------------------------ countdown
    [Fact]
    public void Countdown_counts_only_while_running_and_stays_complete()
    {
        var clock = new FakeClock();
        var c = new OnboardingCountdown(TimeSpan.FromSeconds(10), clock.Source, TimeSpan.TicksPerSecond);
        clock.Advance(30);                       // not started yet: nothing counts
        Assert.Equal(10, c.RemainingSeconds);
        c.Resume();
        clock.Advance(3.2);
        Assert.Equal(7, c.RemainingSeconds);     // 6.8 s → shown as 7
        c.Pause();
        clock.Advance(100);                      // paused (page not shown)
        Assert.Equal(7, c.RemainingSeconds);
        c.Resume();
        clock.Advance(6.7);
        Assert.False(c.IsComplete);
        Assert.Equal(1, c.RemainingSeconds);
        clock.Advance(0.2);
        Assert.True(c.IsComplete);
        Assert.Equal(0, c.RemainingSeconds);
        Assert.Equal(1, c.Fraction);
        c.Pause();
        c.Resume();
        Assert.True(c.IsComplete);               // once reached it stays reached
    }

    [Fact]
    public void Countdown_ignores_a_clock_that_goes_backwards()
    {
        var clock = new FakeClock { Now = 1_000_000_000 };
        var c = new OnboardingCountdown(TimeSpan.FromSeconds(10), clock.Source, TimeSpan.TicksPerSecond);
        c.Resume();
        clock.Now -= TimeSpan.FromHours(1).Ticks;
        Assert.Equal(TimeSpan.Zero, c.Elapsed);
        Assert.False(c.IsComplete);
    }

    [Fact]
    public void Default_countdown_uses_the_stopwatch()
    {
        var c = new OnboardingCountdown(TimeSpan.FromSeconds(10));
        c.Resume();
        Assert.InRange(c.RemainingSeconds, 9, 10);
    }

    // ------------------------------------------------------------------ navigation
    [Fact]
    public void First_run_enforces_10_and_20_seconds_before_continuing()
    {
        var clock = new FakeClock();
        int finished = 0;
        var vm = Create(OnboardingMode.FirstRun, clock, () => finished++);

        Assert.Equal(0, vm.Page);
        Assert.False(vm.CanGoNext);
        Assert.False(vm.NextCommand.CanExecute(null));
        Assert.Equal(10, vm.RemainingSeconds);

        clock.Advance(9.9);
        vm.Tick();
        vm.NextCommand.Execute(null);            // the reading time is enforced in the command as well
        Assert.Equal(0, vm.Page);

        clock.Advance(0.1);
        vm.Tick();
        Assert.True(vm.NextCommand.CanExecute(null));
        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Page);
        Assert.Equal(1, vm.LastDirection);
        Assert.False(vm.CanGoNext);
        Assert.Equal(20, vm.RemainingSeconds);

        clock.Advance(19.95);
        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Page);
        clock.Advance(0.05);
        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.Page);
        Assert.True(vm.IsLastPage);
        Assert.False(vm.NextCommand.CanExecute(null));
        Assert.True(vm.FinishCommand.CanExecute(null));
        Assert.Equal(0, finished);

        vm.FinishCommand.Execute(null);
        vm.FinishCommand.Execute(null);
        Assert.Equal(1, finished);               // exactly once
        Assert.True(vm.IsFinished);
        Assert.False(vm.BackCommand.CanExecute(null));
    }

    [Fact]
    public void Only_time_on_the_page_counts_and_going_back_keeps_earlier_pages_unlocked()
    {
        var clock = new FakeClock();
        var vm = Create(OnboardingMode.FirstRun, clock);
        clock.Advance(10);
        vm.NextCommand.Execute(null);            // page 2
        clock.Advance(5);
        vm.BackCommand.Execute(null);            // page 1 (already unlocked)
        Assert.Equal(0, vm.Page);
        Assert.Equal(-1, vm.LastDirection);
        Assert.True(vm.CanGoNext);
        clock.Advance(60);                       // time on page 1 does not count for page 2
        vm.NextCommand.Execute(null);
        Assert.Equal(1, vm.Page);
        Assert.Equal(15, vm.RemainingSeconds);
    }

    [Fact]
    public void Finishing_is_only_possible_on_the_last_page_and_first_run_cannot_be_closed()
    {
        var clock = new FakeClock();
        int finished = 0, closed = 0;
        var vm = Create(OnboardingMode.FirstRun, clock, () => finished++, () => closed++);
        vm.FinishCommand.Execute(null);
        vm.CloseCommand.Execute(null);
        Assert.False(vm.FinishCommand.CanExecute(null));
        Assert.False(vm.CloseCommand.CanExecute(null));
        Assert.Equal(0, finished);
        Assert.Equal(0, closed);
        Assert.False(vm.IsFinished);
    }

    [Fact]
    public void Review_has_no_reading_times_and_can_be_closed_without_finishing()
    {
        var clock = new FakeClock();
        int finished = 0, closed = 0;
        var vm = Create(OnboardingMode.Review, clock, () => finished++, () => closed++);
        Assert.True(vm.IsReview);
        Assert.True(vm.CanGoNext);
        vm.NextCommand.Execute(null);
        vm.NextCommand.Execute(null);
        Assert.Equal(2, vm.Page);
        vm.CloseCommand.Execute(null);
        Assert.Equal(1, closed);
        Assert.Equal(0, finished);
        Assert.False(vm.FinishCommand.CanExecute(null));
    }

    [Fact]
    public void Occt_page_opens_only_the_official_download_page_on_request()
    {
        var opened = new List<string>();
        var vm = Create(OnboardingMode.FirstRun, new FakeClock(), opened: opened);
        Assert.Empty(opened);                    // nothing is opened, installed or started by itself
        vm.OpenOcctCommand.Execute(null);
        Assert.Equal(new[] { "https://www.ocbase.com/download-personal" }, opened);
    }

    [Fact]
    public void Unlock_raises_change_notifications_once()
    {
        var clock = new FakeClock();
        var vm = Create(OnboardingMode.FirstRun, clock);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.Tick();
        Assert.Empty(raised);                    // nothing changed – no redraw
        clock.Advance(1);
        vm.Tick();
        Assert.Contains(nameof(OnboardingViewModel.RemainingSeconds), raised);
        Assert.DoesNotContain(nameof(OnboardingViewModel.CanGoNext), raised);
        raised.Clear();
        clock.Advance(9);
        vm.Tick();
        Assert.Contains(nameof(OnboardingViewModel.CanGoNext), raised);
        Assert.Contains(nameof(OnboardingViewModel.IsCountingDown), raised);
    }

    // ------------------------------------------------------------------ content
    [Fact]
    public void Requirements_match_the_published_zenkai_table()
    {
        var vm = Create(OnboardingMode.FirstRun, new FakeClock());
        string[][] expected =
        {
            new[] { "Minimum", "30 FPS", "Windows 10 (x64)", "Intel Core i5-6600K / AMD Ryzen 5 1600", "16 GB",
                "NVIDIA GeForce GTX 1060 6 GB / AMD Radeon RX 580 8 GB", "50 GB SSD", "DirectX / Shader Model 5.0" },
            new[] { "Empfohlen", "60 FPS", "Windows 10 / 11 (x64)", "Intel Core i7-10700K / AMD Ryzen 7 5800X", "16 GB",
                "NVIDIA GeForce RTX 3070 / AMD Radeon RX 6800 XT", "50 GB NVMe SSD", "DirectX / Shader Model 5.0" },
            new[] { "Oberklasse", "144+ FPS", "Windows 11 (x64)", "Intel Core i9-14900K / AMD Ryzen 9 7950X", "32 GB",
                "NVIDIA GeForce RTX 5070 / AMD Radeon RX 9070 XT", "50 GB NVMe SSD", "DirectX / Shader Model 5.0" },
        };
        Assert.Equal(3, vm.Requirements.Count);
        for (int i = 0; i < 3; i++)
        {
            var tier = vm.Requirements[i];
            Assert.Equal(expected[i][0], tier.Title);
            Assert.Equal(expected[i][1], tier.Fps);
            Assert.Equal(new[] { "Betriebssystem", "CPU", "RAM", "GPU", "Speicherplatz", "Grafikfunktionen" }, tier.Rows.Select(r => r.Label));
            Assert.Equal(expected[i][2..], tier.Rows.Select(r => r.Value));
            Assert.False(tier.IsExpanded);       // collapsed by default
            // the display only breaks lines – same characters as published
            Assert.All(tier.Rows, r => Assert.Equal(r.Value, r.DisplayValue.Replace("\n", " ").Replace("/  ", "/ ")));
        }
    }

    [Fact]
    public void Diagnostics_have_five_collapsed_cards_with_the_recommended_durations()
    {
        var vm = Create(OnboardingMode.FirstRun, new FakeClock());
        Assert.Equal(new[] { "VRAM-Test", "GPU-Test", "RAM-Test", "CPU-Test", "Stromversorgung" }, vm.Diagnostics.Select(d => d.Title));
        Assert.Equal(new[] { "30 Min.", "30 Min.", "60 Min.", "30 Min.", "" }, vm.Diagnostics.Select(d => d.Duration));
        Assert.All(vm.Diagnostics, d => Assert.False(d.IsExpanded));
        Assert.All(vm.Diagnostics.Take(4), d => Assert.True(d.HasSteps && d.Watch.Count > 0));
        var power = vm.Diagnostics[4];
        Assert.False(power.HasSteps);            // the power test is explained, not prescribed
        Assert.Contains("nicht", power.Warning);
        Assert.Contains("Fachbetrieb", power.Warning);
        // OCCT labels that exist in OCCT 17.2 (English UI)
        string all = string.Join("\n", vm.Diagnostics.SelectMany(d => d.Steps.Select(s => s.Text)));
        foreach (string label in new[] { "„VRAM“", "„3D Adaptive“", "„Memory“", "„CPU“", "„Duration“", "„Fixed“", "„Variable“",
                     "„Graphic card“", "„Instruction set“", "„Thread settings“", "„Mode“", "„Normal“", "„Legacy“" })
            Assert.Contains(label, all);
        Assert.Equal(7, vm.GeneralTestHints.Count);
    }

    [Fact]
    public void Page_texts_in_the_view_are_the_requested_ones()
    {
        string xaml = File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "FrameCore", "UI", "OnboardingView.xaml"), Encoding.UTF8);
        foreach (string text in new[]
                 {
                     "Ist dein System bereit für Zenkai?",
                     "Hier findest du die von Zenkai veröffentlichten Systemanforderungen. Eine geeignete Hardware-Konfiguration ist die Grundlage für ein möglichst flüssiges und stabiles Spielerlebnis.",
                     "Systemanforderungen laut Zenkai",
                     "keine garantierten Leistungswerte von 47 FRAMECORE",
                     "Ein stabiles System ist die Grundlage für bessere Performance.",
                     "47 FRAMECORE optimiert dein System, kann jedoch keine defekte Hardware reparieren. Bei wiederkehrenden Problemen empfehlen wir eine gezielte Stabilitätsprüfung.",
                     "Was tun, wenn weiterhin Probleme auftreten?",
                     "Hardwarefehler und Instabilität",
                     "Windows und Treiber",
                     "Bereit für FRAMECORE",
                     "Eine Neuinstallation erfolgt freiwillig und auf eigene Verantwortung. Hardwaredefekte werden dadurch nicht behoben.",
                     "47 FRAMECORE STARTEN",
                     "OpenOcctCommand",
                 })
            Assert.Contains(text, xaml);
    }

    // ------------------------------------------------------------------ persistence
    [Fact]
    public void Only_a_brand_new_config_makes_the_onboarding_due()
    {
        var first = BoosterConfig.CreateForFirstRun();
        Assert.True(first.Settings.IsOnboardingPending);
        Assert.False(new BoosterConfig().Settings.IsOnboardingPending); // unreadable config → defaults: never forced

        // written at the first start and read back (app closed before finishing): still due
        var reloaded = BoosterConfig.FromJson(first.ToJson())!;
        Assert.True(reloaded.Settings.IsOnboardingPending);
        Assert.Contains("\"OnboardingCompleted\": false", first.ToJson());
        Assert.DoesNotContain("IsOnboardingPending", first.ToJson());

        // finished: persisted, never shown again
        reloaded.Settings.OnboardingCompleted = true;
        Assert.False(BoosterConfig.FromJson(reloaded.ToJson())!.Settings.IsOnboardingPending);
    }

    [Fact]
    public void Configs_of_existing_installations_are_not_sent_through_the_onboarding()
    {
        // config.json of 2.5.x (no onboarding property) – an update must not force the onboarding
        const string legacy = """{ "Settings": { "Theme": "midnight", "StartWithWindows": true } }""";
        var cfg = BoosterConfig.FromJson(legacy)!;
        Assert.Null(cfg.Settings.OnboardingCompleted);
        Assert.False(cfg.Settings.IsOnboardingPending);
        Assert.False(BoosterConfig.FromJson("""{ "EnableOverlay": true }""")!.Settings.IsOnboardingPending);
        Assert.False(BoosterConfig.FromJson("""{ "Settings": null }""")!.Settings.IsOnboardingPending);
        // the value survives a save of the existing config unchanged (null stays null)
        Assert.Null(BoosterConfig.FromJson(cfg.ToJson())!.Settings.OnboardingCompleted);
    }

    // ------------------------------------------------------------------ release gate
    [SkippableFact]
    public void Release_build_has_no_demo_mode_and_no_preview_entry_points()
    {
#if DEBUG
        Skip.If(true, "Debug-Build: Demo-Modus und Design-Vorschau sind dort absichtlich enthalten – geprüft wird der Release-Build (CI).");
#else
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Environment.SetEnvironmentVariable("ZB_DEMO", "1");
        try { Assert.False(DemoMode.IsActive); }
        finally { Environment.SetEnvironmentVariable("ZB_DEMO", null); }
        Assert.Null(typeof(MainViewModel).GetMethod("OpenOnboardingPreview", all));
        Assert.Null(typeof(MainViewModel).GetMethod("ApplyDesignPreview", all));
        Assert.Null(typeof(OnboardingViewModel).GetMethod("JumpToPageForPreview", all));
        Assert.Null(typeof(FrameCore.UI.MainWindow).GetMethod("ApplyDesignPreviewFromEnvironment", all));
        Assert.Null(typeof(FrameCore.UI.MainWindow).GetMethod("ScheduleOnboardingSelfTest", all));
        Assert.Null(typeof(FrameCore.UI.MainWindow).GetMethod("ScheduleZeroWasteSelfTest", all));
        Assert.Null(typeof(MainViewModel).GetProperty("LatestMetrics", all));
        Assert.Null(typeof(FrameCore.UI.StartupSplash).GetMethod("ScheduleSnapshot", all)); // splash screenshot hold
        // no simulated hardware or performance data in the Release binary
        Assert.Null(typeof(DemoMode).GetProperty("HardwareLines", all));
        Assert.Null(typeof(DemoMode).GetField("GpuName", all));
#endif
    }
}
