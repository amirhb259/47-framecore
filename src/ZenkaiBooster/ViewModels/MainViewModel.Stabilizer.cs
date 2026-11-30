using System.Collections.ObjectModel;
using System.Globalization;
using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;
using ZenkaiBooster.Monitoring;

namespace ZenkaiBooster.ViewModels;

/// <summary>SMART FPS STABILIZER card: switches, live state, stutter cause, stability metrics, measured improvements.</summary>
public sealed partial class MainViewModel
{
    private static readonly CultureInfo DeStab = CultureInfo.GetCultureInfo("de-DE");

    private string _stabStateText = "Startet mit dem Boost";
    private string _stabCauseTitle = "";
    private string _stabCauseDetail = "";
    private string _stabMetricsText = "—";
    private string _stabLimiterText = "";
    private string _stabLatencyText = "";
    private string _stabLatencyDetail = "";
    private double _stabConfidence;
    private bool _stabStutterActive;
    private bool _stabHasCause;

    public ObservableCollection<string> StabilizerImprovements { get; } = new();

    /// <summary>The stabilizer is part of every boost (unified engine); false only via the expert config key.</summary>
    public bool StabilizerEnabled => _cfg.EnableSmartStabilizer;

    /// <summary>True while the current boost runs with the driver-limiter opt-in of the start dialog.</summary>
    public bool StabilizerLimiterAllowed => _allowLimiter && State == AppState.Boosting;

    public string StabilizerStateText { get => _stabStateText; private set => SetField(ref _stabStateText, value); }
    public string StabilizerCauseTitle { get => _stabCauseTitle; private set => SetField(ref _stabCauseTitle, value); }
    public string StabilizerCauseDetail { get => _stabCauseDetail; private set => SetField(ref _stabCauseDetail, value); }
    public string StabilizerMetricsText { get => _stabMetricsText; private set => SetField(ref _stabMetricsText, value); }
    public string StabilizerLimiterText { get => _stabLimiterText; private set => SetField(ref _stabLimiterText, value); }
    public string StabilizerLatencyText { get => _stabLatencyText; private set => SetField(ref _stabLatencyText, value); }
    public string StabilizerLatencyDetail { get => _stabLatencyDetail; private set => SetField(ref _stabLatencyDetail, value); }
    /// <summary>Confidence of the named cause, 0..1 (bar in the card).</summary>
    public double StabilizerConfidence { get => _stabConfidence; private set => SetField(ref _stabConfidence, value); }
    public bool StabilizerStutterActive { get => _stabStutterActive; private set => SetField(ref _stabStutterActive, value); }
    public bool StabilizerHasCause { get => _stabHasCause; private set => SetField(ref _stabHasCause, value); }
    public bool StabilizerHasImprovements => StabilizerImprovements.Count > 0;

    /// <summary>Applies the engine's stabilizer snapshot (UI thread, ≤ 1 Hz). Null = no session / switched off.</summary>
    private void ApplyStabilizer(StabilizerStatus? s)
    {
        if (s is null)
        {
            StabilizerStateText = _cfg.EnableSmartStabilizer ? "Startet mit dem Boost" : "Aus";
            StabilizerCauseTitle = StabilizerCauseDetail = StabilizerLatencyText = StabilizerLatencyDetail = "";
            StabilizerMetricsText = "—";
            StabilizerLimiterText = "Nur mit Zustimmung im Startdialog";
            StabilizerConfidence = 0;
            StabilizerStutterActive = StabilizerHasCause = false;
            if (StabilizerImprovements.Count > 0) { StabilizerImprovements.Clear(); OnPropertyChanged(nameof(StabilizerHasImprovements)); }
            return;
        }

        StabilizerStateText = s.State;
        var st = s.Stutter;
        StabilizerStutterActive = st is { Active: true };
        StabilizerHasCause = st is { Active: true } && st.Cause != StutterCause.None;
        StabilizerCauseTitle = StabilizerHasCause ? "Ursache: " + st!.Title : "";
        StabilizerCauseDetail = StabilizerHasCause ? st!.Evidence + (st.Advice.Length > 0 ? "\n\n" + st.Advice : "") : "";
        StabilizerConfidence = StabilizerHasCause ? st!.Confidence : 0;

        var l = s.Long;
        if (l is { Fps: > 0 })
        {
            string low01 = l.TailReliable ? l.PointOnePercentLowFps.ToString("0", DeStab) : "—";
            string p999 = l.TailReliable ? l.P999FrameTimeMs.ToString("0.0", DeStab) : "—";
            StabilizerMetricsText =
                $"{l.SpikesPerMinute.ToString("0.#", DeStab)} Ruckler/min · Jitter {l.JitterMs.ToString("0.00", DeStab)} ms · " +
                $"P95/P99/P99,9 {l.P95FrameTimeMs.ToString("0.0", DeStab)}/{l.P99FrameTimeMs.ToString("0.0", DeStab)}/{p999} ms · " +
                $"0,1 % Low {low01} ({l.SampleCount.ToString("N0", DeStab)} Frames, 60 s)";
        }
        else StabilizerMetricsText = "Warte auf Frame-Daten …";

        StabilizerLimiterText = s.LimiterText;
        if (s.Latency is { } lat)
        {
            StabilizerLatencyText = lat.PresentMode + (lat.Issues.Count > 0 ? $" · {lat.Issues.Count} Latenz-Hinweis(e)" : " · keine Latenzprobleme erkannt");
            StabilizerLatencyDetail = lat.Issues.Count > 0 ? string.Join("\n\n", lat.Issues) : "Keine systembedingten Latenzprobleme gemessen.";
        }
        else { StabilizerLatencyText = ""; StabilizerLatencyDetail = ""; }

        if (!StabilizerImprovements.SequenceEqual(s.Improvements))
        {
            StabilizerImprovements.Clear();
            foreach (var i in s.Improvements) StabilizerImprovements.Add(i);
            OnPropertyChanged(nameof(StabilizerHasImprovements));
        }
    }
}
