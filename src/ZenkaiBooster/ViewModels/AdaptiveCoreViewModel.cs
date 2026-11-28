using System.Collections.ObjectModel;
using System.Globalization;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.ViewModels;

/// <summary>A process that steals CPU time from the game's hot threads (one row in the Adaptive Core panel).</summary>
public sealed class ContenderItem : ObservableObject
{
    private string _name = "";
    public string Name { get => _name; set => SetField(ref _name, value); }

    private string _pidText = "";
    public string PidText { get => _pidText; set => SetField(ref _pidText, value); }

    private string _stolenText = "";
    public string StolenText { get => _stolenText; set => SetField(ref _stolenText, value); }

    private string _shareText = "";
    public string ShareText { get => _shareText; set => SetField(ref _shareText, value); }

    private double _share;
    public double Share { get => _share; set => SetField(ref _share, value); }
}

/// <summary>DPC/ISR load of one driver (one row in the Adaptive Core panel).</summary>
public sealed class DriverItem : ObservableObject
{
    private string _module = "";
    public string Module { get => _module; set => SetField(ref _module, value); }

    private string _loadText = "";
    public string LoadText { get => _loadText; set => SetField(ref _loadText, value); }

    private string _maxText = "";
    public string MaxText { get => _maxText; set => SetField(ref _maxText, value); }

    private double _relativeLoad;
    /// <summary>0..100 relative to the heaviest listed driver (bar length).</summary>
    public double RelativeLoad { get => _relativeLoad; set => SetField(ref _relativeLoad, value); }
}

/// <summary>One A/B/A experiment in the timeline.</summary>
public sealed class ExperimentItem : ObservableObject
{
    public ExperimentItem(string id) => Id = id;

    public string Id { get; }

    private string _name = "";
    public string Name { get => _name; set => SetField(ref _name, value); }

    private string _description = "";
    public string Description { get => _description; set => SetField(ref _description, value); }

    private ExperimentOutcome _outcome;
    public ExperimentOutcome Outcome { get => _outcome; set => SetField(ref _outcome, value); }

    private string _timeText = "";
    public string TimeText { get => _timeText; set => SetField(ref _timeText, value); }

    private double? _delta;
    public double? Delta { get => _delta; set => SetField(ref _delta, value); }

    private string _deltaText = "";
    public string DeltaText { get => _deltaText; set => SetField(ref _deltaText, value); }

    private string _metricsText = "";
    public string MetricsText { get => _metricsText; set => SetField(ref _metricsText, value); }

    private string _verdict = "";
    public string Verdict { get => _verdict; set => SetField(ref _verdict, value); }
}

/// <summary>
/// Presentation model of <see cref="AdaptiveCoreStatus"/> for the dashboard. Status objects arrive as new immutable records
/// (≤ 1 Hz); this model updates its rows IN PLACE so item containers are reused instead of re-templated every second.
/// UI thread only.
/// </summary>
public sealed class AdaptiveCoreViewModel : ObservableObject
{
    private const string Dash = "—";
    private const int MaxExperimentRows = 60;
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    public AdaptiveCoreViewModel(bool enabledByConfig)
    {
        IsEnabledByConfig = enabledByConfig;
        Reset();
    }

    public bool IsEnabledByConfig { get; }

    public ObservableCollection<ContenderItem> Contenders { get; } = new();
    public ObservableCollection<DriverItem> Drivers { get; } = new();
    public ObservableCollection<ExperimentItem> Experiments { get; } = new();
    public ObservableCollection<string> ActiveOptimizations { get; } = new();

    /// <summary>Why the engine skipped actions for the current bottleneck (German, from AdaptiveCoreStatus.PlanNotes).</summary>
    public ObservableCollection<string> PlanNotes { get; } = new();

    private bool _hasStatus;
    public bool HasStatus { get => _hasStatus; private set => SetField(ref _hasStatus, value); }

    private string _phaseText = "";
    public string PhaseText { get => _phaseText; private set => SetField(ref _phaseText, value); }

    private string _summaryText = "";
    public string SummaryText { get => _summaryText; private set => SetField(ref _summaryText, value); }

    private bool _isExperimentRunning;
    public bool IsExperimentRunning { get => _isExperimentRunning; private set => SetField(ref _isExperimentRunning, value); }

    private int _keptCount;
    public int KeptCount { get => _keptCount; private set => SetField(ref _keptCount, value); }

    private int _experimentCount;
    public int ExperimentCount { get => _experimentCount; private set => SetField(ref _experimentCount, value); }

    // ---- scheduler window
    private bool _isSchedulerAvailable;
    public bool IsSchedulerAvailable { get => _isSchedulerAvailable; private set => SetField(ref _isSchedulerAvailable, value); }

    private bool _hasSchedulerError;
    public bool HasSchedulerError { get => _hasSchedulerError; private set => SetField(ref _hasSchedulerError, value); }

    private string _schedulerNote = "";
    public string SchedulerNote { get => _schedulerNote; private set => SetField(ref _schedulerNote, value); }

    private string _readyP50Text = Dash;
    public string ReadyP50Text { get => _readyP50Text; private set => SetField(ref _readyP50Text, value); }

    private string _readyP99Text = Dash;
    public string ReadyP99Text { get => _readyP99Text; private set => SetField(ref _readyP99Text, value); }

    private string _preemptionsText = Dash;
    public string PreemptionsText { get => _preemptionsText; private set => SetField(ref _preemptionsText, value); }

    private string _contextSwitchesText = Dash;
    public string ContextSwitchesText { get => _contextSwitchesText; private set => SetField(ref _contextSwitchesText, value); }

    private string _dpcIsrText = Dash;
    public string DpcIsrText { get => _dpcIsrText; private set => SetField(ref _dpcIsrText, value); }

    private string _dpcIsrMaxCpuText = "";
    public string DpcIsrMaxCpuText { get => _dpcIsrMaxCpuText; private set => SetField(ref _dpcIsrMaxCpuText, value); }

    private double _dpcIsrMaxCpuPercent;
    public double DpcIsrMaxCpuPercent { get => _dpcIsrMaxCpuPercent; private set => SetField(ref _dpcIsrMaxCpuPercent, value); }

    private bool _hasContenders;
    public bool HasContenders { get => _hasContenders; private set => SetField(ref _hasContenders, value); }

    private bool _hasDrivers;
    public bool HasDrivers { get => _hasDrivers; private set => SetField(ref _hasDrivers, value); }

    private bool _hasExperiments;
    public bool HasExperiments { get => _hasExperiments; private set => SetField(ref _hasExperiments, value); }

    private bool _hasActiveOptimizations;
    public bool HasActiveOptimizations { get => _hasActiveOptimizations; private set => SetField(ref _hasActiveOptimizations, value); }

    // ---- empty-state texts (they must describe what was actually measured/decided in the current mode)
    public const string ExperimentsEmptyEnabled =
        "Jede Optimierung wird einzeln gemessen: Basislinie → Änderung → Kontrolle. Behalten wird nur, was messbar mehr FPS " +
        "oder bessere 1 % Lows bringt – ohne Frame-Daten nur, was Ready-Latenz oder Verdrängungen der Spiel-Threads " +
        "um mindestens 10 % senkt.";
    public const string ExperimentsEmptyDisabled =
        "Adaptive Experimente sind in der Konfiguration deaktiviert (EnableAdaptive = false) – es wird nichts getestet " +
        "oder übernommen, die Kernel-Analyse läuft nur zur Anzeige.";
    public const string ActiveOptimizationsEmptyEnabled =
        "Keine – bisher hat keine Änderung einen messbaren Vorteil gebracht oder die Basislinie läuft noch.";
    public const string ActiveOptimizationsEmptyDisabled = "Keine – Adaptive Experimente sind deaktiviert.";
    public const string ContendersMeasuredNone = "Keine nennenswerte Konkurrenz um die Spiel-Kerne gemessen.";
    public const string ContendersNoWindow = "Noch kein Analysefenster abgeschlossen – noch keine Kernel-Daten.";
    public const string ContendersUnavailable = "Keine Kernel-Daten (Kernel-Analyse nicht verfügbar) – Konkurrenz nicht messbar.";
    public const string DriversMeasuredNone = "Im letzten Messfenster wurde keine DPC/ISR-Last erfasst.";
    public const string DriversNoWindow = "Noch kein Analysefenster abgeschlossen – noch keine Treiberdaten.";
    public const string DriversUnavailable = "Keine Kernel-Daten (Kernel-Analyse nicht verfügbar) – Treiberlatenz nicht messbar.";

    /// <summary>Shown while no experiment is listed; names both keep criteria (frames, scheduler fallback).</summary>
    public string ExperimentsEmptyText => IsEnabledByConfig ? ExperimentsEmptyEnabled : ExperimentsEmptyDisabled;

    /// <summary>Shown while no optimization is active.</summary>
    public string ActiveOptimizationsEmptyText => IsEnabledByConfig ? ActiveOptimizationsEmptyEnabled : ActiveOptimizationsEmptyDisabled;

    private string _contendersEmptyText = ContendersNoWindow;
    /// <summary>
    /// Shown while no contender is listed. Only a completed, valid analysis window may claim "no contention measured";
    /// without kernel data (no window yet, or kernel ETW unavailable) the text says so.
    /// </summary>
    public string ContendersEmptyText { get => _contendersEmptyText; private set => SetField(ref _contendersEmptyText, value); }

    private string _driversEmptyText = DriversNoWindow;
    /// <summary>Shown while no driver is listed (same rules as <see cref="ContendersEmptyText"/>).</summary>
    public string DriversEmptyText { get => _driversEmptyText; private set => SetField(ref _driversEmptyText, value); }

    // ================================================================== update
    public void Apply(AdaptiveCoreStatus? s)
    {
        if (s is null)
        {
            Reset();
            return;
        }

        HasStatus = true;
        PhaseText = string.IsNullOrWhiteSpace(s.Phase) ? "Aktiv" : s.Phase.Trim();
        ApplyScheduler(s.Scheduler);

        var experiments = s.Experiments ?? Array.Empty<ExperimentRecord>();
        SyncExperiments(experiments);
        SyncStrings(ActiveOptimizations, s.ActiveOptimizations ?? Array.Empty<string>());
        HasActiveOptimizations = ActiveOptimizations.Count > 0;
        SyncStrings(PlanNotes, s.PlanNotes ?? Array.Empty<string>());

        int kept = 0, running = 0, finished = 0;
        foreach (var e in experiments)
        {
            if (e is null) continue;
            if (e.Outcome == ExperimentOutcome.Kept) kept++;
            if (e.Outcome == ExperimentOutcome.Running) running++;
            else if (e.Outcome != ExperimentOutcome.Skipped) finished++;
        }
        KeptCount = kept;
        ExperimentCount = finished + running;
        IsExperimentRunning = running > 0;
        SummaryText = ExperimentCount == 0
            ? "Noch keine Experimente"
            : $"{kept} behalten · {finished} abgeschlossen" + (running > 0 ? $" · {running} läuft" : "");
    }

    public void Reset()
    {
        HasStatus = false;
        PhaseText = IsEnabledByConfig
            ? "Startet mit dem Boost – zuerst wird eine Basislinie gemessen."
            : "In der Konfiguration deaktiviert (EnableAdaptive = false).";
        SummaryText = IsEnabledByConfig ? "Noch keine Experimente" : "Deaktiviert";
        KeptCount = 0;
        ExperimentCount = 0;
        IsExperimentRunning = false;
        ApplyScheduler(null);
        Experiments.Clear();
        ActiveOptimizations.Clear();
        PlanNotes.Clear();
        HasExperiments = false;
        HasActiveOptimizations = false;
    }

    private void ApplyScheduler(SchedulerStats? st)
    {
        if (st is null)
        {
            IsSchedulerAvailable = false;
            HasSchedulerError = false;
            SchedulerNote = "Noch kein Analysefenster abgeschlossen.";
            ContendersEmptyText = ContendersNoWindow;
            DriversEmptyText = DriversNoWindow;
            ClearSchedulerValues();
            return;
        }
        if (!st.Available)
        {
            IsSchedulerAvailable = false;
            HasSchedulerError = true;
            SchedulerNote = string.IsNullOrWhiteSpace(st.Error)
                ? "Kernel-Analyse nicht verfügbar."
                : "Kernel-Analyse nicht verfügbar: " + st.Error!.Trim();
            ContendersEmptyText = ContendersUnavailable;
            DriversEmptyText = DriversUnavailable;
            ClearSchedulerValues();
            return;
        }

        IsSchedulerAvailable = true;
        HasSchedulerError = false;
        ContendersEmptyText = ContendersMeasuredNone;
        DriversEmptyText = DriversMeasuredNone;
        SchedulerNote = $"Kernel-ETW · Messfenster {Num(st.WindowSeconds, "0.#")} s · " +
                        st.TimeUtc.ToLocalTime().ToString("HH:mm:ss", De);
        ReadyP50Text = Micro(st.ReadyLatencyP50Us);
        ReadyP99Text = Micro(st.ReadyLatencyP99Us);
        PreemptionsText = Num(st.GameInvoluntaryPreemptionsPerSec, "N0");
        ContextSwitchesText = Num(st.GameContextSwitchesPerSec, "N0");
        DpcIsrText = Num(st.DpcIsrPercentTotal, "0.00");
        DpcIsrMaxCpuText = "schlechteste CPU " + Num(st.DpcIsrPercentMaxCpu, "0.0") + " %";
        DpcIsrMaxCpuPercent = double.IsFinite(st.DpcIsrPercentMaxCpu) ? Math.Clamp(st.DpcIsrPercentMaxCpu, 0, 100) : 0;

        var contenders = st.TopContenders ?? Array.Empty<ContentionSample>();
        SyncByIndex(Contenders, contenders, () => new ContenderItem(), (item, c) =>
        {
            item.Name = string.IsNullOrWhiteSpace(c.ProcessName) ? "unbekannt" : BoosterConfig.StripExe(c.ProcessName);
            item.PidText = c.Pid > 0 ? "PID " + c.Pid.ToString(De) : "";
            item.StolenText = Num(c.StolenMsPerSec, "0.0") + " ms/s";
            item.ShareText = Num(c.SharePercent, "0.0") + " %";
            item.Share = double.IsFinite(c.SharePercent) ? Math.Clamp(c.SharePercent, 0, 100) : 0;
        });
        HasContenders = Contenders.Count > 0;

        var drivers = st.TopDrivers ?? Array.Empty<DriverLatency>();
        double maxLoad = 0;
        foreach (var d in drivers) maxLoad = Math.Max(maxLoad, Total(d));
        SyncByIndex(Drivers, drivers, () => new DriverItem(), (item, d) =>
        {
            item.Module = string.IsNullOrWhiteSpace(d.Module) ? "unbekannt" : d.Module;
            item.LoadText = "DPC " + Num(d.DpcMsPerSec, "0.00") + " · ISR " + Num(d.IsrMsPerSec, "0.00") + " ms/s";
            item.MaxText = "max. " + Micro(d.MaxDpcUs) + " / " + Micro(d.MaxIsrUs);
            item.RelativeLoad = maxLoad > 0 ? Total(d) / maxLoad * 100 : 0;
        });
        HasDrivers = Drivers.Count > 0;
    }

    private void ClearSchedulerValues()
    {
        ReadyP50Text = ReadyP99Text = PreemptionsText = ContextSwitchesText = DpcIsrText = Dash;
        DpcIsrMaxCpuText = "";
        DpcIsrMaxCpuPercent = 0;
        Contenders.Clear();
        Drivers.Clear();
        HasContenders = false;
        HasDrivers = false;
    }

    private static double Total(DriverLatency d) =>
        (double.IsFinite(d.DpcMsPerSec) ? d.DpcMsPerSec : 0) + (double.IsFinite(d.IsrMsPerSec) ? d.IsrMsPerSec : 0);

    // ---- experiments: keyed by Id, newest first, items updated in place
    private void SyncExperiments(IReadOnlyList<ExperimentRecord> source)
    {
        var ordered = source.Where(e => e is not null)
            .OrderByDescending(e => e.StartedUtc)
            .Take(MaxExperimentRows)
            .ToList();

        for (int i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            string id = string.IsNullOrEmpty(e.Id) ? e.Name + "|" + e.StartedUtc.Ticks.ToString(CultureInfo.InvariantCulture) : e.Id;
            if (i < Experiments.Count && Experiments[i].Id == id)
            {
                UpdateExperiment(Experiments[i], e);
                continue;
            }
            int existing = -1;
            for (int j = i + 1; j < Experiments.Count; j++)
            {
                if (Experiments[j].Id != id) continue;
                existing = j;
                break;
            }
            if (existing >= 0)
            {
                Experiments.Move(existing, i);
                UpdateExperiment(Experiments[i], e);
            }
            else
            {
                var item = new ExperimentItem(id);
                UpdateExperiment(item, e);
                Experiments.Insert(i, item);
            }
        }
        while (Experiments.Count > ordered.Count) Experiments.RemoveAt(Experiments.Count - 1);
        HasExperiments = Experiments.Count > 0;
    }

    private static void UpdateExperiment(ExperimentItem item, ExperimentRecord e)
    {
        item.Name = string.IsNullOrWhiteSpace(e.Name) ? "Experiment" : e.Name;
        item.Description = e.Description ?? "";
        item.Outcome = e.Outcome;
        item.TimeText = e.StartedUtc.ToLocalTime().ToString("HH:mm:ss", De);
        item.Delta = e.DeltaPercent is double d && double.IsFinite(d) ? d : null;
        item.DeltaText = item.Delta is double dv ? (dv >= 0 ? "+" : "−") + Math.Abs(dv).ToString("0.0", De) + " %" : Dash;
        item.Verdict = e.Verdict ?? "";

        var parts = new List<string>(2);
        if (e.BaselineFps is double bf && e.TrialFps is double tf && double.IsFinite(bf) && double.IsFinite(tf))
            parts.Add($"FPS {bf.ToString("0", De)} → {tf.ToString("0", De)}");
        if (e.BaselineLow1Fps is double bl && e.TrialLow1Fps is double tl && double.IsFinite(bl) && double.IsFinite(tl))
            parts.Add($"1 % Low {bl.ToString("0", De)} → {tl.ToString("0", De)}");
        item.MetricsText = string.Join("  ·  ", parts);
    }

    // ---- helpers
    private static void SyncByIndex<TItem, TSrc>(ObservableCollection<TItem> target, IReadOnlyList<TSrc> source,
        Func<TItem> create, Action<TItem, TSrc> update)
    {
        for (int i = 0; i < source.Count; i++)
        {
            if (i < target.Count)
            {
                update(target[i], source[i]);
            }
            else
            {
                var item = create();
                update(item, source[i]);
                target.Add(item);
            }
        }
        while (target.Count > source.Count) target.RemoveAt(target.Count - 1);
    }

    private static void SyncStrings(ObservableCollection<string> target, IReadOnlyList<string> source)
    {
        int n = 0;
        foreach (var raw in source)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string s = raw.Trim();
            if (n < target.Count)
            {
                if (!string.Equals(target[n], s, StringComparison.Ordinal)) target[n] = s;
            }
            else
            {
                target.Add(s);
            }
            n++;
        }
        while (target.Count > n) target.RemoveAt(target.Count - 1);
    }

    private static string Num(double v, string format) => double.IsFinite(v) ? v.ToString(format, De) : Dash;

    /// <summary>Microseconds, switching to milliseconds above 10 000 µs.</summary>
    private static string Micro(double us)
    {
        if (!double.IsFinite(us) || us < 0) return Dash;
        return us >= 10_000 ? (us / 1000).ToString("0.0", De) + " ms" : us.ToString("N0", De) + " µs";
    }
}
