using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using FrameCore.Core;
using FrameCore.UI;

namespace FrameCore.ViewModels;

/// <summary>One row of a compact dashboard list (active optimization, measured improvement). Updated in place.</summary>
public sealed class DashboardItem : ObservableObject
{
    private string _title = "";
    public string Title { get => _title; set => SetField(ref _title, value); }

    private string _detail = "";
    public string Detail { get => _detail; set => SetField(ref _detail, value); }

    private string _value = "";
    /// <summary>Short signed value ("+3,8 %"), empty when there is none.</summary>
    public string Value { get => _value; set => SetField(ref _value, value); }

    private double? _delta;
    /// <summary>Signed number behind <see cref="Value"/> (colour), null when unknown.</summary>
    public double? Delta { get => _delta; set => SetField(ref _delta, value); }

    private string _toolTip = "";
    public string ToolTip { get => _toolTip; set => SetField(ref _toolTip, value); }
}

/// <summary>
/// Derived, plain-language values of the boost dashboard: what the engine is doing right now, a frametime stability score,
/// RAM load, the main bottleneck in one line, the short list of active optimizations and the measured improvements.
/// Everything here is derived from data the view model already has (no new engine calls); refreshed together with the
/// dashboard (≤ 4 Hz in front, 1 Hz in the background, not while hidden).
/// </summary>
public sealed partial class MainViewModel
{
    private static readonly CultureInfo DeDash = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>"Name (+3,8 %): Beschreibung" as produced by the Adaptive Core Engine for kept changes.</summary>
    private static readonly Regex KeptPattern = new(@"^(?<name>.+?)(?: \((?<delta>[+−-]\s?[\d.,]+\s?%)\))?: (?<desc>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);

    public ObservableCollection<DashboardItem> ActiveMeasures { get; } = new();
    public ObservableCollection<DashboardItem> MeasuredImprovements { get; } = new();

    private string _boostHeadline = "Startet …";
    /// <summary>Plain-language status ("Misst …", "Testet: …", "Optimiert – 3 Maßnahmen aktiv").</summary>
    public string BoostHeadline { get => _boostHeadline; private set => SetField(ref _boostHeadline, value); }

    private string _boostSubline = "";
    /// <summary>One sentence below the headline (the engine's current phase or what the state means).</summary>
    public string BoostSubline { get => _boostSubline; private set => SetField(ref _boostSubline, value); }

    private string _boostTone = "Busy";
    /// <summary>"Busy" (measuring/testing), "Ok" (optimized/watching), "Warn" (stutter) – colour of the status dot.</summary>
    public string BoostTone { get => _boostTone; private set => SetField(ref _boostTone, value); }

    private bool _hasActiveMeasures;
    public bool HasActiveMeasures { get => _hasActiveMeasures; private set => SetField(ref _hasActiveMeasures, value); }

    private bool _hasMeasuredImprovements;
    public bool HasMeasuredImprovements { get => _hasMeasuredImprovements; private set => SetField(ref _hasMeasuredImprovements, value); }

    private string _activeMeasureCountText = "0";
    public string ActiveMeasureCountText { get => _activeMeasureCountText; private set => SetField(ref _activeMeasureCountText, value); }

    // ---- stability
    private double _stabilityScore;
    /// <summary>0..100, derived from stutter rate and frame-time jitter (see <see cref="ComputeStabilityScore"/>).</summary>
    public double StabilityScore { get => _stabilityScore; private set => SetField(ref _stabilityScore, value); }

    private string _stabilityScoreText = Dash;
    public string StabilityScoreText { get => _stabilityScoreText; private set => SetField(ref _stabilityScoreText, value); }

    private string _stabilityLabel = "Misst …";
    public string StabilityLabel { get => _stabilityLabel; private set => SetField(ref _stabilityLabel, value); }

    private string _stabilityDetail = "Warte auf Frame-Daten";
    public string StabilityDetail { get => _stabilityDetail; private set => SetField(ref _stabilityDetail, value); }

    private string _stabilityTone = "None";
    /// <summary>"Ok", "Warn", "Bad" or "None" (no data yet).</summary>
    public string StabilityTone { get => _stabilityTone; private set => SetField(ref _stabilityTone, value); }

    // ---- RAM
    private double _ramPercent;
    public double RamPercent { get => _ramPercent; private set => SetField(ref _ramPercent, value); }

    private string _ramPercentText = Dash;
    public string RamPercentText { get => _ramPercentText; private set => SetField(ref _ramPercentText, value); }

    private string _ramText = "";
    /// <summary>"18,4 / 31,8 GB" (tooltip / details).</summary>
    public string RamText { get => _ramText; private set => SetField(ref _ramText, value); }

    // ---- bottleneck (one line)
    private string _mainBottleneckText = BottleneckToTitleConverter.Title(Bottleneck.Unknown);
    public string MainBottleneckText { get => _mainBottleneckText; private set => SetField(ref _mainBottleneckText, value); }

    private string _bottleneckTone = "None";
    /// <summary>"Ok" (GPU-bound / balanced), "Warn" (cap, background), "Accent" (CPU, wrong GPU), "None".</summary>
    public string BottleneckTone { get => _bottleneckTone; private set => SetField(ref _bottleneckTone, value); }

    // ---- ELITE / limiter
    private string _limiterShortText = "Nicht erlaubt";
    public string LimiterShortText { get => _limiterShortText; private set => SetField(ref _limiterShortText, value); }

    private string _limiterToolTip = LimiterNotAllowedHint;
    public string LimiterToolTip { get => _limiterToolTip; private set => SetField(ref _limiterToolTip, value); }

    private bool _limiterActive;
    public bool LimiterActive { get => _limiterActive; private set => SetField(ref _limiterActive, value); }

    private const string LimiterNotAllowedHint =
        "Der Treiber-FPS-Limiter läuft nur mit dem gesonderten Häkchen im Startdialog.";

    /// <summary>"Strg + Umschalt + F12" – shown as a hint while ELITE is active.</summary>
    public string EmergencyHotkeyText => EmergencyGesture.DisplayText;

    /// <summary>Game line of the dashboard header ("nanos world läuft · PID 4711").</summary>
    public string GameStatusLine => GamePid > 0 ? $"nanos world läuft · PID {GamePid.ToString(DeDash)}" : "nanos world";

    // ================================================================== refresh
    /// <summary>Back to the "starting" state (new boost / after the boost).</summary>
    private void ResetDashboard()
    {
        BoostHeadline = IsBusy ? "Startet …" : "Misst …";
        BoostSubline = IsBusy ? "Der Boost wird vorbereitet." : "Basislinie wird gemessen – noch keine Änderung aktiv.";
        BoostTone = "Busy";
        ActiveMeasures.Clear();
        MeasuredImprovements.Clear();
        HasActiveMeasures = HasMeasuredImprovements = false;
        ActiveMeasureCountText = "0";
        StabilityScore = 0;
        StabilityScoreText = Dash;
        StabilityLabel = "Misst …";
        StabilityDetail = "Warte auf Frame-Daten";
        StabilityTone = "None";
        RamPercent = 0;
        RamPercentText = Dash;
        RamText = "";
        MainBottleneckText = BottleneckToTitleConverter.Title(Bottleneck.Unknown);
        BottleneckTone = "None";
        RefreshLimiterText();
        OnPropertyChanged(nameof(GameStatusLine));
        OnPropertyChanged(nameof(EmergencyHotkeyText));
    }

    /// <summary>Recomputes the derived values from the latest snapshot / Adaptive Core status (UI thread).</summary>
    private void RefreshDashboard()
    {
        var a = Adaptive;
        var (headline, subline, tone) = DescribeActivity(a, _cfg.EnableAdaptive, IsBusy, StatusText);
        BoostHeadline = headline;
        BoostSubline = subline;
        BoostTone = tone;

        SyncItems(ActiveMeasures, BuildActiveMeasures(a));
        HasActiveMeasures = ActiveMeasures.Count > 0;
        ActiveMeasureCountText = ActiveMeasures.Count.ToString(DeDash);
        SyncItems(MeasuredImprovements, BuildImprovements(a));
        HasMeasuredImprovements = MeasuredImprovements.Count > 0;

        // stability: the stabilizer's 60 s window when available, else the short live window
        var frames = a?.Stabilizer?.Long is { Fps: > 0 } l ? l : _lastSnapshot?.Frames;
        if (frames is { Fps: > 0, AvgFrameTimeMs: > 0 })
        {
            double score = ComputeStabilityScore(frames.SpikesPerMinute, frames.JitterMs, frames.AvgFrameTimeMs);
            StabilityScore = score;
            StabilityScoreText = score.ToString("0", DeDash);
            (StabilityLabel, StabilityTone) = StabilityRating(score);
            StabilityDetail = $"{frames.SpikesPerMinute.ToString("0.#", DeDash)} Ruckler/min · Jitter {frames.JitterMs.ToString("0.00", DeDash)} ms";
        }
        else
        {
            StabilityScore = 0;
            StabilityScoreText = Dash;
            StabilityLabel = "Misst …";
            StabilityTone = "None";
            StabilityDetail = "Warte auf Frame-Daten";
        }

        // RAM (system pressure counters of the latest sample)
        var p = _lastSnapshot?.Pressure;
        if (p is { TotalRamMb: > 0, AvailableRamMb: { } avail })
        {
            double total = p.TotalRamMb!.Value;
            double used = Math.Clamp(total - avail, 0, total);
            RamPercent = used / total * 100;
            RamPercentText = RamPercent.ToString("0", DeDash);
            RamText = $"{(used / 1024).ToString("0.0", DeDash)} / {(total / 1024).ToString("0.0", DeDash)} GB";
        }
        else
        {
            RamPercent = 0;
            RamPercentText = Dash;
            RamText = "";
        }

        MainBottleneckText = string.IsNullOrWhiteSpace(ReportTitle) ? BottleneckToTitleConverter.Title(Verdict) : ReportTitle;
        BottleneckTone = Verdict switch
        {
            Bottleneck.GpuBound or Bottleneck.Balanced => "Ok",
            Bottleneck.FrameCapped or Bottleneck.BackgroundLoad => "Warn",
            Bottleneck.CpuBound or Bottleneck.CpuGameThreadBound or Bottleneck.WrongGpu => "Accent",
            _ => "None"
        };

        RefreshLimiterText();
    }

    private void RefreshLimiterText()
    {
        bool allowed = StabilizerLimiterAllowed;
        LimiterActive = allowed && StabilizerLimiterText.StartsWith("Aktiv", StringComparison.Ordinal);
        if (!allowed)
        {
            LimiterShortText = "Nicht erlaubt";
            LimiterToolTip = LimiterNotAllowedHint;
        }
        else
        {
            LimiterShortText = string.IsNullOrWhiteSpace(StabilizerLimiterText) ? "Erlaubt" : StabilizerLimiterText;
            // the chip trims long states – the tooltip always carries the full text
            LimiterToolTip = (string.IsNullOrWhiteSpace(StabilizerLimiterText) ? "" : StabilizerLimiterText + "\n\n") +
                             "Erlaubt im Startdialog. Begrenzt die Bildrate über den Grafiktreiber knapp unter die stabil " +
                             "erreichbare Rate – bleibt nur bei messbar ruhigeren Frametimes aktiv.";
        }
    }

    // ================================================================== pure helpers (unit-tested)
    /// <summary>
    /// Plain-language activity: testing beats everything, then "optimized" (kept changes), then measuring (nothing finished
    /// yet), then watching (experiments finished, nothing helped). Tone: Busy / Ok / Warn.
    /// </summary>
    internal static (string Headline, string Subline, string Tone) DescribeActivity(AdaptiveCoreStatus? a, bool adaptiveEnabled,
        bool starting, string statusText)
    {
        if (starting)
            return ("Startet …", string.IsNullOrWhiteSpace(statusText) ? "Der Boost wird vorbereitet." : statusText, "Busy");
        if (a is null)
            return ("Misst …", "Basislinie wird gemessen – noch keine Änderung aktiv.", "Busy");

        string phase = string.IsNullOrWhiteSpace(a.Phase) ? "" : a.Phase.Trim();
        if (!adaptiveEnabled)
            return ("Misst – Optimierung aus", "Adaptive Experimente sind in der Konfiguration deaktiviert – es wird nur gemessen.", "Busy");

        var experiments = a.Experiments ?? Array.Empty<ExperimentRecord>();
        var running = experiments.Where(e => e is { Outcome: ExperimentOutcome.Running })
            .OrderByDescending(e => e.StartedUtc).FirstOrDefault();
        if (running is not null)
        {
            string name = string.IsNullOrWhiteSpace(running.Name) ? "Optimierung" : running.Name.Trim();
            // "Experiment 4: EcoQoS für Hintergrundlast – Messung 9/15 s" repeats the name: keep only the step after it.
            int dash = phase.LastIndexOf(" – ", StringComparison.Ordinal);
            string step = phase.Contains(name, StringComparison.Ordinal) && dash >= 0 ? phase[(dash + 3)..].Trim() : phase;
            return ("Testet: " + name,
                step.Length > 0 ? step + " – behalten wird nur, was messbar hilft." : "A/B/A-Messung läuft – behalten wird nur, was messbar hilft.",
                "Busy");
        }

        int kept = (a.ActiveOptimizations ?? Array.Empty<string>()).Count(s => !string.IsNullOrWhiteSpace(s));
        bool stutter = a.Stabilizer?.Stutter is { Active: true };
        if (kept > 0)
            return ($"Optimiert – {kept} {(kept == 1 ? "Maßnahme" : "Maßnahmen")} aktiv",
                stutter ? "Ruckler erkannt – weitere Maßnahmen werden geprüft." : phase.Length > 0 ? phase : "Alle aktiven Maßnahmen haben messbar geholfen.",
                stutter ? "Warn" : "Ok");

        bool finished = experiments.Any(e => e is { Outcome: not ExperimentOutcome.Running and not ExperimentOutcome.Skipped });
        if (!finished)
            return ("Misst …", phase.Length > 0 ? phase : "Basislinie wird gemessen – noch keine Änderung aktiv.", stutter ? "Warn" : "Busy");

        return ("Überwacht dein Spiel",
            stutter ? "Ruckler erkannt – passende Maßnahmen werden geprüft."
                    : "Bisher hat keine Änderung messbar geholfen – alles bleibt im Originalzustand.",
            stutter ? "Warn" : "Ok");
    }

    /// <summary>
    /// Stability score 0..100: 100 minus a stutter penalty (3 points per spike/min, at most 60) and a jitter penalty
    /// (150 × jitter relative to the mean frame time, at most 40). Non-finite inputs count as no penalty.
    /// </summary>
    internal static double ComputeStabilityScore(double spikesPerMinute, double jitterMs, double avgFrameTimeMs)
    {
        double spm = double.IsFinite(spikesPerMinute) ? Math.Max(0, spikesPerMinute) : 0;
        double rel = double.IsFinite(jitterMs) && double.IsFinite(avgFrameTimeMs) && avgFrameTimeMs > 0
            ? Math.Max(0, jitterMs) / avgFrameTimeMs : 0;
        double score = 100 - Math.Min(60, spm * 3) - Math.Min(40, rel * 150);
        return Math.Round(Math.Clamp(score, 0, 100));
    }

    internal static (string Label, string Tone) StabilityRating(double score) => score switch
    {
        >= 85 => ("Sehr stabil", "Ok"),
        >= 70 => ("Stabil", "Ok"),
        >= 50 => ("Leichte Ruckler", "Warn"),
        _ => ("Unruhig", "Bad")
    };

    /// <summary>Splits an Adaptive Core "Name (+3,8 %): Beschreibung" entry; unparsable text becomes the title.</summary>
    internal static (string Name, string? Delta, string Description) ParseKept(string entry)
    {
        string s = entry?.Trim() ?? "";
        var m = KeptPattern.Match(s);
        if (!m.Success) return (s, null, "");
        string? delta = m.Groups["delta"].Success ? m.Groups["delta"].Value.Trim() : null;
        return (m.Groups["name"].Value.Trim(), delta, m.Groups["desc"].Value.Trim());
    }

    private static IReadOnlyList<DashboardItem> BuildActiveMeasures(AdaptiveCoreStatus? a)
    {
        var list = new List<DashboardItem>();
        if (a is null) return list;
        foreach (var raw in a.ActiveOptimizations ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var (name, delta, desc) = ParseKept(raw);
            list.Add(new DashboardItem
            {
                Title = name, Detail = desc, Value = delta ?? "", Delta = ParseDelta(delta), ToolTip = raw.Trim()
            });
        }
        return list;
    }

    /// <summary>
    /// Measured improvements of the changes that are still active: the stabilizer's effect text where it exists, otherwise
    /// the kept A/B/A experiment with its FPS / 1 % Low before → after. Nothing is listed that was not measured.
    /// </summary>
    internal static IReadOnlyList<DashboardItem> BuildImprovements(AdaptiveCoreStatus? a)
    {
        var list = new List<DashboardItem>();
        if (a is null) return list;
        var stabEffects = new List<(string Name, string Effect)>();
        foreach (var s in a.Stabilizer?.Improvements ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(s)) continue;
            int i = s.IndexOf(": ", StringComparison.Ordinal);
            stabEffects.Add(i > 0 ? (s[..i].Trim(), s[(i + 2)..].Trim()) : (s.Trim(), ""));
        }
        var experiments = a.Experiments ?? Array.Empty<ExperimentRecord>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in a.ActiveOptimizations ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var (name, delta, _) = ParseKept(raw);
            var rec = experiments.Where(e => e is { Outcome: ExperimentOutcome.Kept } && string.Equals(e.Name?.Trim(), name, StringComparison.Ordinal))
                .OrderByDescending(e => e.StartedUtc).FirstOrDefault();
            var stab = stabEffects.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
            string detail = stab.Effect is { Length: > 0 } ? stab.Effect : rec is null ? "" : MetricsLine(rec);
            if (detail.Length == 0 && delta is null) continue;      // nothing measured to show
            used.Add(name);
            double? d = rec?.DeltaPercent is double rd && double.IsFinite(rd) ? rd : ParseDelta(delta);
            list.Add(new DashboardItem
            {
                Title = name,
                Detail = detail,
                Value = d is double dv ? FormatDelta(dv) : "",
                Delta = d,
                ToolTip = rec is { Verdict.Length: > 0 } ? rec.Verdict : detail
            });
        }
        foreach (var (name, effect) in stabEffects)
        {
            if (used.Contains(name) || effect.Length == 0) continue;
            list.Add(new DashboardItem { Title = name, Detail = effect, ToolTip = name + ": " + effect });
        }
        return list;
    }

    private static string MetricsLine(ExperimentRecord e)
    {
        var parts = new List<string>(2);
        if (e.BaselineFps is double bf && e.TrialFps is double tf && double.IsFinite(bf) && double.IsFinite(tf))
            parts.Add($"FPS {bf.ToString("0", DeDash)} → {tf.ToString("0", DeDash)}");
        if (e.BaselineLow1Fps is double bl && e.TrialLow1Fps is double tl && double.IsFinite(bl) && double.IsFinite(tl))
            parts.Add($"1 % Low {bl.ToString("0", DeDash)} → {tl.ToString("0", DeDash)}");
        return string.Join(" · ", parts);
    }

    private static string FormatDelta(double d) => (d >= 0 ? "+" : "−") + Math.Abs(d).ToString("0.0", DeDash) + " %";

    private static double? ParseDelta(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Replace("−", "-").Replace("%", "").Replace(" ", "").Trim();
        return double.TryParse(t, NumberStyles.Float, DeDash, out double v) && double.IsFinite(v) ? v : null;
    }

    /// <summary>Updates the rows in place (containers are reused instead of re-templated every refresh).</summary>
    private static void SyncItems(ObservableCollection<DashboardItem> target, IReadOnlyList<DashboardItem> source)
    {
        for (int i = 0; i < source.Count; i++)
        {
            if (i >= target.Count)
            {
                target.Add(source[i]);
                continue;
            }
            var t = target[i];
            var s = source[i];
            t.Title = s.Title;
            t.Detail = s.Detail;
            t.Value = s.Value;
            t.Delta = s.Delta;
            t.ToolTip = s.ToolTip;
        }
        while (target.Count > source.Count) target.RemoveAt(target.Count - 1);
    }
}
