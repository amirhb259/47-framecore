#if DEBUG
using System.Windows.Threading;
using FrameCore.Core;

namespace FrameCore.ViewModels;

/// <summary>
/// DEBUG-only design preview (environment variable <c>ZB_UI_PREVIEW</c>, see MainWindow.Preview.cs). Fills the view model
/// with representative sample data so the Ready / Boosting / Adaptive Core layouts can be reviewed without the game.
/// Every system action (preflight, fixes, boost) is blocked while the preview is active. Not compiled in Release builds.
/// </summary>
public sealed partial class MainViewModel
{
    private DispatcherTimer? _previewTimer;
    private readonly Random _previewRng = new(47);
    private int _previewTick;

    internal void ApplyDesignPreview(bool ready, bool boost)
    {
        if (!ready && !boost) return;
        _isDesignPreview = true;
        var fake = new GameProcessInfo(DemoMode.GamePid, "NanosWorld-Win64-Shipping",
            DemoMode.GameExePath, 0);
        SetGame(fake);
        AddLog("Design-Vorschau aktiv – Beispieldaten, keine Systemänderungen.");

        if (!boost)
        {
            State = AppState.Ready;
            Findings.Clear();
            Findings.Add(new DiagnosticFinding("gpu-pref", FindingSeverity.Warning, "GPU-Zuweisung nicht festgelegt",
                "Windows entscheidet selbst, welche Grafikkarte nanos world nutzt. Empfohlen: „Hohe Leistung“.", "gpu-pref"));
            Findings.Add(new DiagnosticFinding("chill", FindingSeverity.Info, "Radeon Chill ist aktiv",
                "Chill begrenzt die Bildrate dynamisch – wird während des Boosts deaktiviert.", null));
            Findings.Add(new DiagnosticFinding("adapter", FindingSeverity.Ok, "Richtige Grafikkarte",
                "nanos world rendert auf der dedizierten Grafikkarte.", null));
            if (Environment.GetEnvironmentVariable("ZB_UI_MANY_FINDINGS") == "1")
            {
                // layout review: a long list (scrolling inside the system check card)
                for (int i = 1; i <= 6; i++)
                    Findings.Add(new DiagnosticFinding("engine-ini-" + i, FindingSeverity.Warning, $"Engine.ini: Beispielhinweis {i} (Demo)",
                        "Beispieltext für die Layoutprüfung – eine Einstellung in Engine.ini oder GameUserSettings.ini weicht vom empfohlenen Wert ab.", null));
            }
            FindingsSummary = "1 Warnung(en)";
            StatusText = "Bereit für den Boost.";
            LastRestoreText = "7 Änderung(en) vollständig zurückgesetzt.";
            return;
        }

        ResetMetrics();
        _boostStartedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(12.4);
        GameAdapterText = DemoMode.GpuName;
        // Elite display only – the real OnEliteChanged would register the global emergency hotkey.
        EliteActive = true;
        EliteStatusText = "Aktiv";
        State = AppState.Boosting;
        StatusText = "Boost aktiv – die Adaptive Core Engine misst und optimiert nanos world.";
        AddLog("Radeon Chill deaktiviert.");
        AddLog("Dienste pausiert: wuauserv, BITS, DoSvc.");
        AddLog("Adaptive Core: Energieplan „Höchstleistung“ behalten (+3,8 % FPS).");
        UpdatePresentationTimer(); // only while the dashboard can be seen

        _previewTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _previewTimer.Tick += (_, _) =>
        {
            if (IsShutdown)
            {
                _previewTimer?.Stop();
                return;
            }
            OnMetricsUpdated(PreviewSnapshot());
            if (_previewTick++ % 4 == 0) OnAdaptiveStatusUpdated(PreviewAdaptive());
        };
        _previewTimer.Start();
        OnMetricsUpdated(PreviewSnapshot());
        OnAdaptiveStatusUpdated(PreviewAdaptive());
    }

    internal void ApplyDesignPreviewState(string mode)
    {
        _isDesignPreview = true;
        if (mode == "restoring")
        {
            State = AppState.Restoring;
            StatusText = "Alle Änderungen werden wiederhergestellt …";
            AddLog("Energieplan wiederhergestellt: Ausbalanciert.");
            AddLog("Dienst „wuauserv“ wieder gestartet.");
            AddLog(StatusText);
        }
        else if (mode == "error")
        {
            ShowError("Der Boost konnte nicht gestartet werden. Details stehen im Aktionsprotokoll und im Log-Ordner.");
        }
    }

    /// <summary>Runtime checks (ZB_UI_ZEROWASTE_SELFTEST): the presentation timer and the measurement feed.</summary>
    /// <summary>Design preview "stop": the same state sequence as a real stop (Restoring → idle) without a session –
    /// used by the emergency stop self-test. Nothing on the system is touched.</summary>
    private async Task StopDesignPreviewAsync()
    {
        IsBusy = true;
        _previewTimer?.Stop();
        _uiTimer.Stop();
        State = AppState.Restoring;
        StatusText = "Design-Vorschau – Wiederherstellung wird simuliert …";
        await Task.Delay(400).ConfigureAwait(true);
        var report = new RestoreReport(3, 0, Array.Empty<string>());
        ReportRestore(report);
        CompleteEmergencyStopIfRequested(report);
        ResetMetrics();
        State = AppState.Ready;
        IsBusy = false;
    }

    internal bool EmergencyAutoBoostSuspended => _emergency.AutoBoostSuspended;
    internal bool EmergencyHotkeyRegistered => _emergencyHotkeys is not null;

    internal bool IsPresentationTimerRunning => _uiTimer.IsEnabled;
    internal int MetricsVersion => Volatile.Read(ref _snapshotVersion);
    internal MetricsSnapshot? LatestMetrics => Volatile.Read(ref _pendingSnapshot);

    internal void ShowPreviewToast(bool error)
    {
        if (error) NotifyUpdateFailed("Installer-Prüfsumme stimmt nicht mit dem signierten Manifest überein");
        else NotifyUpdated("1.0.0");
    }

    private MetricsSnapshot PreviewSnapshot()
    {
        var frames = new double[240];
        for (int i = 0; i < frames.Length; i++)
        {
            double ft = 6.4 + _previewRng.NextDouble() * 1.1;
            if (_previewRng.NextDouble() < 0.012) ft *= 2.6;
            frames[i] = ft;
        }
        var sorted = frames.OrderBy(x => x).ToArray();
        double avg = frames.Average();
        double low1 = 1000.0 / sorted[(int)(sorted.Length * 0.99) - 1];
        double low01 = 1000.0 / sorted[^1];

        var cores = new double[16];
        for (int i = 0; i < cores.Length; i++)
            cores[i] = i == 2 ? 92 + _previewRng.NextDouble() * 6 : 18 + _previewRng.NextDouble() * (i < 8 ? 50 : 22);

        // DEBUG design preview only – sample values (no real measurement).
        return new MetricsSnapshot(DateTime.Now,
            new FrameStats(1000.0 / avg, avg, low1, low01, sorted[^1], 712, frames) { SpikesPerMinute = 4.2, JitterMs = 0.62 },
            new CpuTelemetry(41 + _previewRng.NextDouble() * 4, 33 + _previewRng.NextDouble() * 3, 94 + _previewRng.NextDouble() * 4, 13512,
                8.2, cores, 5050 - _previewRng.NextDouble() * 60),
            new GpuTelemetry(true, "ADLX", DemoMode.GpuName, 96 + _previewRng.NextDouble() * 3, 2970, 2518, 62, 78, 287,
                9830, 16304, false, false, null),
            Bottleneck.GpuBound,
            "Die Grafikkarte ist voll ausgelastet – das ist das optimale Ziel. Mehr FPS nur über Grafikeinstellungen.")
        {
            Pressure = new SystemPressure(32604, 14210 - _previewRng.Next(0, 200), 21500, 37400, 2, 6, 0.4, "0 C:", 1.2, 0.3, 850, 100, 99, false),
            Report = PreviewReport()
        };
    }

    /// <summary>DEBUG design preview only – sample bottleneck report for the "Engpass-Analyse" section.</summary>
    private static BottleneckReport PreviewReport() => new(DateTime.Now, LimitKind.Gpu, "GPU-Limit (optimal)",
        "Grafikkarte zu 97 % ausgelastet, Game-Thread bei 95 % eines Kerns – die FPS bestimmt die GPU.",
        "Mehr FPS nur über Grafikeinstellungen, Auflösung oder Upscaling – CPU-seitige Änderungen bringen hier nichts.",
        new[]
        {
            new LimitFinding(LimitKind.Gpu, "GPU-Limit", "GPU-Auslastung 97 % über 30 s.", 42),
            new LimitFinding(LimitKind.BackgroundContention, "Hintergrundlast", "msedge.exe nimmt den Spiel-Kernen 21 ms/s.", 18)
        },
        new[]
        {
            new SignalStatus("GPU-Auslastung", true, "97 %", "ADLX"),
            new SignalStatus("CPU-Temperatur", false, null, "Sensor nicht verfügbar")
        },
        4.2);

    /// <summary>Design preview: fixed Adaptive Core state instead of the demo experiments (layout review of edge cases).</summary>
    internal AdaptiveCoreStatus? PreviewAdaptiveOverride { get; set; }

    private AdaptiveCoreStatus PreviewAdaptive() => PreviewAdaptiveOverride ?? PreviewAdaptiveDemo();

    private AdaptiveCoreStatus PreviewAdaptiveDemo()
    {
        if (PreviewAdaptiveOverride is { } fixedStatus) return fixedStatus;
        var now = DateTime.UtcNow;
        var scheduler = new SchedulerStats(now, 3, true, null,
            6120 + _previewRng.Next(0, 300), 84 + _previewRng.Next(0, 12), 11 + _previewRng.NextDouble() * 3, 162 + _previewRng.Next(0, 40),
            0.42 + _previewRng.NextDouble() * 0.08, 2.9 + _previewRng.NextDouble() * 0.4,
            new[]
            {
                new ContentionSample("msedge.exe", 18244, 21.4, 2.1),
                new ContentionSample("steamwebhelper.exe", 9120, 12.8, 1.3),
                new ContentionSample("Discord.exe", 7716, 6.1, 0.6),
                new ContentionSample("SearchIndexer.exe", 5208, 3.3, 0.3)
            },
            new[]
            {
                new DriverLatency("amdkmdag.sys", 2.84, 0.62, 188, 41),
                new DriverLatency("ndis.sys", 0.91, 0.12, 96, 22),
                new DriverLatency("storport.sys", 0.44, 0.31, 61, 18),
                new DriverLatency("USBXHCI.SYS", 0.21, 0.19, 38, 12)
            });

        var experiments = new[]
        {
            new ExperimentRecord("e1", "Energieplan Höchstleistung", "Höchstleistung + 100 % Prozessorzustand (Netzbetrieb)",
                now.AddMinutes(-11), ExperimentOutcome.Kept, 141.2, 146.6, 102.4, 108.1, 3.8,
                "Behalten: +3,8 % FPS, 1 % Low +5,6 %; Kontrolle fiel auf die Basislinie zurück."),
            new ExperimentRecord("e2", "Spielpriorität „Höher als normal“", "Prozesspriorität des Spiels",
                now.AddMinutes(-9), ExperimentOutcome.Inconclusive, 146.1, 146.9, 107.6, 107.2, 0.5,
                "Ohne Befund: Unterschied innerhalb der Messstreuung – zurückgesetzt."),
            new ExperimentRecord("e3", "High-QoS für nanos world", "Ausnahme von der Energiedrosselung für Spiel und Threads",
                now.AddMinutes(-6), ExperimentOutcome.Reverted, 146.4, 145.1, 108.0, 106.3, -0.9,
                "Zurückgesetzt: kein messbarer Vorteil."),
            new ExperimentRecord("e3b", "GPU-Scheduling-Priorität „Hoch“", "ELITE: GPU-Scheduler bevorzugt nanos world",
                now.AddMinutes(-3), ExperimentOutcome.Kept, 145.2, 146.9, 106.1, 108.0, 1.2,
                "Behalten: +1,2 % FPS, 1 % Low +1,8 %; Kontrolle fiel auf die Basislinie zurück."),
            new ExperimentRecord("e4", "EcoQoS für Hintergrundlast", "msedge, steamwebhelper → EcoQoS + niedrigere Priorität",
                now.AddSeconds(-40), ExperimentOutcome.Running, 146.3, null, 107.9, null, null, "Messung läuft (9/15 s)")
        };

        // DEBUG design preview only – sample values for the SMART FPS STABILIZER card layout.
        var stutter = Monitoring.StutterReport.Empty with
        {
            Active = true, Cause = Monitoring.StutterCause.CpuContention, Confidence = 0.72, SpikesPerMinute = 9.4,
            Title = Monitoring.StutterAnalyzer.Title(Monitoring.StutterCause.CpuContention),
            Evidence = "9,4 Ruckler/min. CPU-Last im Hintergrund bei 71 % der Ruckler erhöht, sonst nur 8 %.",
            Advice = Monitoring.StutterAnalyzer.Advice(Monitoring.StutterCause.CpuContention), FixableBySystem = true
        };
        var longStats = new FrameStats(146.3, 6.84, 107.9, 88.2, 31.0, 8778, Array.Empty<double>())
        { SpikesPerMinute = 9.4, JitterMs = 0.91, P95FrameTimeMs = 8.6, P99FrameTimeMs = 11.9, P999FrameTimeMs = 24.3, TailReliable = true };
        var latency = new Monitoring.LatencyReport("Randloses Vollbild · VSync aus · 165 Hz · VRR aktiv", Array.Empty<string>());
        var stab = new Adaptive.StabilizerStatus(true, false, "Ruckler erkannt – passende Maßnahmen werden geprüft", stutter, longStats,
            latency, new[] { "Konkurrenten drosseln: Ruckler 11,2 → 4,1/min, Jitter −18,0 %, 1 % Low +3,1 %, Ø FPS +0,4 %" },
            "Aus (optional – senkt die Ø FPS bewusst für gleichmäßigere Frametimes)", 2);

        // Same text format as AdaptiveCoreEngine.DescribeKept ("Name (+x,x %): Beschreibung").
        return new AdaptiveCoreStatus("Experiment 4: EcoQoS für Hintergrundlast – Messung 9/15 s", scheduler, experiments,
            new[]
            {
                "Energieplan Höchstleistung (+3,8 %): Höchstleistung + 100 % Prozessorzustand (Netzbetrieb)",
                "Konkurrenten drosseln (+3,1 %): msedge, steamwebhelper → niedrigere Priorität während Rucklern",
                "GPU-Scheduling-Priorität „Hoch“ (+1,2 %): ELITE – der GPU-Scheduler bevorzugt nanos world"
            }) { Stabilizer = stab };
    }
}
#endif
