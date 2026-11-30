using System.IO;
using ZenkaiBooster.Core;
using ZenkaiBooster.ViewModels;
using Xunit;

namespace ZenkaiBooster.Tests;

/// <summary>Derived dashboard values (MainViewModel.Dashboard.cs) and the unified-boost main window contract.</summary>
public class DashboardTests
{
    [Fact]
    public void Stability_score_is_100_without_stutter_and_jitter()
    {
        Assert.Equal(100, MainViewModel.ComputeStabilityScore(0, 0, 7));
    }

    [Fact]
    public void Stability_score_penalties_are_capped_and_clamped()
    {
        // 9.4 spikes/min → −28.2; jitter 0.91 / 6.84 ms → −20.0 → 52
        Assert.Equal(52, MainViewModel.ComputeStabilityScore(9.4, 0.91, 6.84));
        // both penalties at their caps (60 + 40) → 0, never negative
        Assert.Equal(0, MainViewModel.ComputeStabilityScore(500, 50, 5));
        // invalid inputs do not produce NaN
        Assert.Equal(100, MainViewModel.ComputeStabilityScore(double.NaN, double.PositiveInfinity, 0));
    }

    [Theory]
    [InlineData(100, "Sehr stabil", "Ok")]
    [InlineData(85, "Sehr stabil", "Ok")]
    [InlineData(70, "Stabil", "Ok")]
    [InlineData(50, "Leichte Ruckler", "Warn")]
    [InlineData(49, "Unruhig", "Bad")]
    public void Stability_rating_labels(double score, string label, string tone)
    {
        Assert.Equal((label, tone), MainViewModel.StabilityRating(score));
    }

    [Fact]
    public void Kept_entries_of_the_engine_are_split_into_name_delta_and_description()
    {
        var (name, delta, desc) = MainViewModel.ParseKept("Energieplan Höchstleistung (+3,8 %): Höchstleistung + 100 % Prozessorzustand");
        Assert.Equal("Energieplan Höchstleistung", name);
        Assert.Equal("+3,8 %", delta);
        Assert.Equal("Höchstleistung + 100 % Prozessorzustand", desc);

        (name, delta, desc) = MainViewModel.ParseKept("Spielpriorität „Höher als normal“ (−0,4 %): Prozesspriorität");
        Assert.Equal("Spielpriorität „Höher als normal“", name);
        Assert.Equal("−0,4 %", delta);

        (name, delta, desc) = MainViewModel.ParseKept("GPU-Scheduling-Priorität „Hoch“: ohne Messwert");
        Assert.Equal("GPU-Scheduling-Priorität „Hoch“", name);
        Assert.Null(delta);
        Assert.Equal("ohne Messwert", desc);

        (name, delta, desc) = MainViewModel.ParseKept("Freitext ohne Trenner");
        Assert.Equal("Freitext ohne Trenner", name);
        Assert.Null(delta);
        Assert.Equal("", desc);
    }

    private static ExperimentRecord Exp(string name, ExperimentOutcome outcome, double? delta = null, int minutesAgo = 1) =>
        new(name, name, "", DateTime.UtcNow.AddMinutes(-minutesAgo), outcome, 100, 104, 80, 83, delta, "Behalten.");

    [Fact]
    public void Activity_is_plain_language_in_every_phase()
    {
        Assert.Equal("Startet …", MainViewModel.DescribeActivity(null, true, starting: true, "").Headline);
        Assert.Equal("Misst …", MainViewModel.DescribeActivity(null, true, false, "").Headline);

        var testing = new AdaptiveCoreStatus("Experiment 2: EcoQoS – Messung 9/15 s", null,
            new[] { Exp("EcoQoS", ExperimentOutcome.Running) }, Array.Empty<string>());
        var t = MainViewModel.DescribeActivity(testing, true, false, "");
        Assert.Equal("Testet: EcoQoS", t.Headline);
        Assert.StartsWith("Messung 9/15 s", t.Subline);

        var optimized = new AdaptiveCoreStatus("Überwachung", null, new[] { Exp("Energieplan", ExperimentOutcome.Kept, 3.8) },
            new[] { "Energieplan (+3,8 %): Höchstleistung", "Konkurrenten (+1,0 %): EcoQoS" });
        Assert.Equal("Optimiert – 2 Maßnahmen aktiv", MainViewModel.DescribeActivity(optimized, true, false, "").Headline);

        var one = optimized with { ActiveOptimizations = new[] { "Energieplan (+3,8 %): Höchstleistung" } };
        Assert.Equal("Optimiert – 1 Maßnahme aktiv", MainViewModel.DescribeActivity(one, true, false, "").Headline);

        var watching = new AdaptiveCoreStatus("Überwachung", null, new[] { Exp("Priorität", ExperimentOutcome.Reverted) }, Array.Empty<string>());
        Assert.Equal("Überwacht dein Spiel", MainViewModel.DescribeActivity(watching, true, false, "").Headline);

        Assert.StartsWith("Misst", MainViewModel.DescribeActivity(watching, adaptiveEnabled: false, false, "").Headline);
    }

    [Fact]
    public void Improvements_list_only_measured_changes_that_are_still_active()
    {
        var status = new AdaptiveCoreStatus("Überwachung", null,
            new[]
            {
                Exp("Energieplan", ExperimentOutcome.Kept, 3.8, 5),
                Exp("Priorität", ExperimentOutcome.Kept, 1.0, 9),        // kept earlier, no longer active → not listed
                Exp("QoS", ExperimentOutcome.Reverted, -0.5, 3)
            },
            new[] { "Energieplan (+3,8 %): Höchstleistung" });
        var items = MainViewModel.BuildImprovements(status);
        var item = Assert.Single(items);
        Assert.Equal("Energieplan", item.Title);
        Assert.Equal("+3,8 %", item.Value);
        Assert.Equal("FPS 100 → 104 · 1 % Low 80 → 83", item.Detail);
        Assert.Empty(MainViewModel.BuildImprovements(null));
    }

    [Fact]
    public void Main_window_no_longer_binds_removed_or_read_only_engine_switches()
    {
        string xaml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "ZenkaiBooster", "UI", "MainWindow.xaml"));
        Assert.DoesNotContain("EliteCommand", xaml);
        Assert.DoesNotContain("EliteButtonText", xaml);
        Assert.DoesNotContain("StabilizerLimiterEnabled", xaml);
        // StabilizerEnabled is read-only now: a TwoWay binding would throw when the window is built
        Assert.DoesNotContain("StabilizerEnabled, Mode=TwoWay", xaml);
        Assert.Contains("{Binding StartCommand}", xaml);
        Assert.Contains("{Binding StopCommand}", xaml);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ZenkaiBooster.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
