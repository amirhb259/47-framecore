using ZenkaiBooster.Core;

namespace ZenkaiBooster.ViewModels;

/// <summary>Dashboard view of the multi-signal bottleneck report (only measured values; missing sensors are named).</summary>
public sealed partial class MainViewModel
{
    private string _reportTitle = "";
    /// <summary>Title of the primary limit from the report; empty → the classic verdict title is shown.</summary>
    public string ReportTitle { get => _reportTitle; private set => SetField(ref _reportTitle, value); }

    private string _reportAdvice = "";
    public string ReportAdvice { get => _reportAdvice; private set => SetField(ref _reportAdvice, value); }

    private string _reportSecondaryText = "";
    /// <summary>"Zusätzlich: RAM-Druck (…), Frametime-Spitzen …" – other active limits with their evidence.</summary>
    public string ReportSecondaryText { get => _reportSecondaryText; private set => SetField(ref _reportSecondaryText, value); }

    private string _unavailableSignalsText = "";
    /// <summary>"Nicht verfügbar: GPU-Drosselgründe, CPU-Temperatur" – sensors this system does not provide.</summary>
    public string UnavailableSignalsText { get => _unavailableSignalsText; private set => SetField(ref _unavailableSignalsText, value); }

    private string _stutterText = "";
    public string StutterText { get => _stutterText; private set => SetField(ref _stutterText, value); }

    private void ApplyReport(BottleneckReport? r)
    {
        if (r is null)
        {
            ReportTitle = ReportAdvice = ReportSecondaryText = UnavailableSignalsText = StutterText = "";
            return;
        }
        ReportTitle = r.Title ?? "";
        if (!string.IsNullOrWhiteSpace(r.Summary)) VerdictText = r.Summary;
        ReportAdvice = r.Advice ?? "";
        var secondary = r.Findings.Where(f => f.Kind != r.Primary).Select(f => f.Title).ToList();
        ReportSecondaryText = secondary.Count == 0 ? "" : "Zusätzlich: " + string.Join(" · ", secondary);
        var missing = r.Signals.Where(s => !s.Available).Select(s => s.Name).Distinct().ToList();
        UnavailableSignalsText = missing.Count == 0 ? "" : "Nicht verfügbar auf diesem System: " + string.Join(", ", missing);
        StutterText = r.StutterPerMinute is double spm && double.IsFinite(spm)
            ? $"Frametime-Spitzen: {spm.ToString("F1", De)} pro Minute"
            : "";
    }
}
