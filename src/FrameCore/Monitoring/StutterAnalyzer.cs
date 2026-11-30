using System.Globalization;
using FrameCore.Core;

namespace FrameCore.Monitoring;

/// <summary>Where measured stutter (frame-time spikes) comes from – derived only from measured, time-aligned signals.</summary>
public enum StutterCause
{
    /// <summary>No stutter (or too few spikes for an attribution).</summary>
    None,
    /// <summary>Driver interrupts / DPCs on a CPU coincide with the spikes.</summary>
    Dpc,
    /// <summary>Hard page faults (paging from disk) coincide with the spikes.</summary>
    Memory,
    /// <summary>Video memory almost full while the spikes occur (texture eviction) – only settings help.</summary>
    Vram,
    /// <summary>Disk busy / slow (other I/O) while the spikes occur.</summary>
    StorageContention,
    /// <summary>The game itself reads a lot from disk (asset streaming) while the spikes occur.</summary>
    GameStreaming,
    /// <summary>Background CPU load coincides with the spikes.</summary>
    CpuContention,
    /// <summary>Other processes use the GPU while the spikes occur.</summary>
    GpuContention,
    /// <summary>Spikes without any coinciding system signal – inside the game (shader/PSO compilation, engine streaming).</summary>
    Unexplained
}

/// <summary>One monitor tick for the stutter correlation. Every signal may be null (sensor missing).</summary>
/// <param name="Frames">Frames presented in this tick.</param>
/// <param name="Spikes">Frame-time spikes in this tick (same rule as <see cref="FrameStatistics.CountSpikes"/>).</param>
public sealed record StutterSample(
    DateTime Time,
    int Frames,
    int Spikes,
    double? DpcIsrPercentMaxCpu,
    double? HardFaultPagesPerSec,
    double? VramPercent,
    double? DiskLatencyMs,
    double? DiskBusyPercent,
    double? GameReadMbPerSec,
    double? BackgroundCpuPercent,
    double? GpuContenderPercent);

/// <summary>Association of one signal with the spike ticks.</summary>
/// <param name="SpikeShare">Share of spike ticks in which the signal was elevated.</param>
/// <param name="CleanShare">Share of spike-free ticks in which the signal was elevated.</param>
public sealed record CauseScore(StutterCause Cause, double SpikeShare, double CleanShare, double Score, int KernelHits);

/// <summary>Result of the stutter analysis (SMART FPS STABILIZER).</summary>
public sealed record StutterReport(
    DateTime Time,
    bool Active,
    StutterCause Cause,
    double Confidence,
    double SpikesPerMinute,
    int SpikeTicks,
    int SampleTicks,
    string Title,
    string Evidence,
    string Advice,
    bool FixableBySystem,
    bool SpikeClusterNow,
    IReadOnlyList<CauseScore> Scores)
{
    public static StutterReport Empty { get; } = new(DateTime.MinValue, false, StutterCause.None, 0, 0, 0, 0,
        StutterAnalyzer.Title(StutterCause.None), "", "", false, false, Array.Empty<CauseScore>());
}

/// <summary>
/// Time-aligned stutter correlation. Every monitor tick contributes the spikes of that tick and the system signals measured
/// in the same tick; a signal counts as a cause when it is elevated in clearly more spike ticks than spike-free ticks
/// (association, not a guess – signals that are not measured are never used). Kernel windows that were captured during a
/// spike cluster add their DPC/ISR and contender evidence. A new cause must lead for <see cref="CauseSwitchDwell"/> before it
/// replaces the shown one, and the active state uses enter/exit thresholds with dwell times – no flapping.
/// Stateful, not thread-safe (one instance per monitoring loop). Never throws.
/// </summary>
public sealed class StutterAnalyzer
{
    public static readonly TimeSpan Horizon = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CauseSwitchDwell = TimeSpan.FromSeconds(15);
    public const double ActiveEnterPerMin = 6, ActiveExitPerMin = 3;
    /// <summary>Minimum spike ticks before a cause is named.</summary>
    public const int MinSpikeTicks = 5;
    public const double MinSpikeShare = 0.35;

    // elevated thresholds per signal
    public const double DpcElevatedPercent = 10;
    public const double KernelDpcElevatedPercent = 15;
    public const double HardFaultsElevated = 300;
    public const double VramElevatedPercent = 92;
    public const double DiskLatencyElevatedMs = 20;
    public const double DiskBusyElevatedPercent = 85;
    public const double GameReadElevatedMbPerSec = 30;
    public const double BackgroundElevatedPercent = 15;
    public const double KernelContenderElevatedPercent = 10;
    public const double GpuContenderElevatedPercent = 10;

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    private readonly List<StutterSample> _samples = new();
    private readonly List<(DateTime Time, SchedulerStats Stats, bool InCluster)> _kernel = new();
    private readonly HysteresisLatch _active = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
    private StutterCause _shown = StutterCause.None;
    private StutterCause _candidate = StutterCause.None;
    private DateTime _candidateSince;

    public StutterReport Last { get; private set; } = StutterReport.Empty;

    /// <summary>Adds a kernel scheduler window (taken at <paramref name="time"/>); <paramref name="inCluster"/> = it was triggered by spikes.</summary>
    public void AddKernelWindow(DateTime time, SchedulerStats stats, bool inCluster)
    {
        if (stats is not { Available: true }) return;
        if (_kernel.Count > 0 && _kernel[^1].Time == time) return;
        _kernel.Add((time, stats, inCluster));
        while (_kernel.Count > 0 && time - _kernel[0].Time > Horizon) _kernel.RemoveAt(0);
    }

    /// <summary>One tick. Never throws (keeps the previous report on an internal error).</summary>
    public StutterReport Update(StutterSample s)
    {
        try
        {
            _samples.Add(s);
            while (_samples.Count > 0 && s.Time - _samples[0].Time > Horizon) _samples.RemoveAt(0);
            Last = Evaluate(s.Time);
        }
        catch (Exception ex)
        {
            Log.Warn("Stutter", "Ruckler-Analyse fehlgeschlagen", ex);
        }
        return Last;
    }

    private StutterReport Evaluate(DateTime now)
    {
        // ---- rate over the last minute (ticks with frames only)
        int spikes = 0, ticksWithFrames = 0;
        double seconds = 0;
        DateTime? first = null;
        foreach (var x in _samples)
        {
            if (now - x.Time > RateWindow || x.Frames <= 0) continue;
            first ??= x.Time;
            spikes += x.Spikes;
            ticksWithFrames++;
        }
        if (first is { } f) seconds = Math.Max(1, (now - f).TotalSeconds + 1);
        double perMin = ticksWithFrames >= 5 ? spikes * 60.0 / seconds : 0;
        var level = ticksWithFrames < 5 ? SignalLevel.Unavailable
            : perMin >= ActiveEnterPerMin ? SignalLevel.Above
            : perMin < ActiveExitPerMin ? SignalLevel.Below : SignalLevel.Hold;
        bool active = _active.Update(level, now);

        int recentSpikes = 0;
        foreach (var x in _samples) if (now - x.Time <= TimeSpan.FromSeconds(5)) recentSpikes += x.Spikes;
        bool cluster = recentSpikes >= 3;

        // ---- association per signal (spike ticks vs. clean ticks, signal of this or the previous tick)
        var scores = Score(now);
        int spikeTicks = 0, framesTicks = 0;
        foreach (var x in _samples) { if (x.Frames > 0) framesTicks++; if (x.Spikes > 0) spikeTicks++; }

        CauseScore? best = null;
        foreach (var sc in scores)
            if (sc.SpikeShare >= MinSpikeShare && sc.SpikeShare >= 2 * sc.CleanShare + 0.05 && (best == null || sc.Score > best.Score))
                best = sc;
        // kernel windows can name a cause on their own when two or more spike-triggered windows agree
        foreach (var sc in scores)
            if (sc.KernelHits >= 2 && (best == null || sc.Score > best.Score)) best = sc;

        StutterCause winner;
        double confidence;
        if (!active && !(perMin >= ActiveExitPerMin)) { winner = StutterCause.None; confidence = 0; }
        else if (spikeTicks < MinSpikeTicks) { winner = _shown == StutterCause.None ? StutterCause.None : _shown; confidence = 0; }
        else if (best != null)
        {
            winner = best.Cause;
            confidence = Math.Clamp(best.Score, 0, 1) * Math.Min(1, spikeTicks / 15.0);
        }
        else
        {
            winner = StutterCause.Unexplained;
            int measured = scores.Count;
            confidence = (measured >= 4 ? 0.6 : 0.3) * Math.Min(1, spikeTicks / 15.0);
        }

        // ---- cause hysteresis
        if (winner != _shown)
        {
            if (winner != _candidate) { _candidate = winner; _candidateSince = now; }
            if (_shown == StutterCause.None || winner == StutterCause.None && !active || now - _candidateSince >= CauseSwitchDwell)
                _shown = winner;
        }
        else _candidate = winner;

        var shownScore = scores.FirstOrDefault(x => x.Cause == _shown);
        return new StutterReport(now, active, _shown, Math.Round(_shown == winner ? confidence : 0.3, 2), Math.Round(perMin, 1),
            spikeTicks, framesTicks, Title(_shown), EvidenceText(_shown, shownScore, perMin), Advice(_shown),
            IsFixableBySystem(_shown), cluster, scores);
    }

    private List<CauseScore> Score(DateTime now)
    {
        var result = new List<CauseScore>(8);
        Add(result, StutterCause.Dpc, x => x.DpcIsrPercentMaxCpu, v => v >= DpcElevatedPercent,
            k => k.DpcIsrPercentMaxCpu >= KernelDpcElevatedPercent);
        Add(result, StutterCause.Memory, x => x.HardFaultPagesPerSec, v => v >= HardFaultsElevated, null);
        Add(result, StutterCause.Vram, x => x.VramPercent, v => v >= VramElevatedPercent, null);
        Add(result, StutterCause.StorageContention, x => Max(x.DiskLatencyMs is { } l ? l / DiskLatencyElevatedMs : null,
                x.DiskBusyPercent is { } b ? b / DiskBusyElevatedPercent : null), v => v >= 1, null);
        Add(result, StutterCause.GameStreaming, x => x.GameReadMbPerSec, v => v >= GameReadElevatedMbPerSec, null);
        Add(result, StutterCause.CpuContention, x => x.BackgroundCpuPercent, v => v >= BackgroundElevatedPercent,
            k => k.TopContenders.Sum(c => c.SharePercent) >= KernelContenderElevatedPercent);
        Add(result, StutterCause.GpuContention, x => x.GpuContenderPercent, v => v >= GpuContenderElevatedPercent, null);
        return result;
    }

    private static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private void Add(List<CauseScore> result, StutterCause cause, Func<StutterSample, double?> signal, Func<double, bool> elevated,
        Func<SchedulerStats, bool>? kernelElevated)
    {
        int spikeN = 0, spikeHit = 0, cleanN = 0, cleanHit = 0;
        bool any = false;
        for (int i = 0; i < _samples.Count; i++)
        {
            var x = _samples[i];
            if (x.Frames <= 0) continue;
            double? v = signal(x);
            double? p = i > 0 ? signal(_samples[i - 1]) : null;
            double? m = Max(v, p);
            if (m is null) continue;
            any = true;
            bool hit = elevated(m.Value);
            if (x.Spikes > 0) { spikeN++; if (hit) spikeHit++; }
            else { cleanN++; if (hit) cleanHit++; }
        }
        int kernelHits = 0;
        if (kernelElevated != null)
            foreach (var k in _kernel)
                if (k.InCluster && kernelElevated(k.Stats)) kernelHits++;
        if (!any && kernelHits == 0) return; // signal not measured on this system – never used
        double ps = spikeN > 0 ? (double)spikeHit / spikeN : 0;
        double pc = cleanN > 0 ? (double)cleanHit / cleanN : 0;
        double score = ps - pc + Math.Min(0.6, 0.3 * kernelHits);
        result.Add(new CauseScore(cause, Math.Round(ps, 2), Math.Round(pc, 2), Math.Round(score, 3), kernelHits));
    }

    // ------------------------------------------------------------------ texts
    public static string Title(StutterCause c) => c switch
    {
        StutterCause.None => "Keine Ruckler erkannt",
        StutterCause.Dpc => "Treiber-Interrupts (DPC/ISR)",
        StutterCause.Memory => "Auslagerung aus dem Arbeitsspeicher",
        StutterCause.Vram => "Grafikspeicher voll",
        StutterCause.StorageContention => "Datenträger durch andere Programme belastet",
        StutterCause.GameStreaming => "Nachladen des Spiels (Streaming vom Datenträger)",
        StutterCause.CpuContention => "Hintergrundprogramme (CPU)",
        StutterCause.GpuContention => "Andere Programme auf der GPU",
        _ => "Im Spiel selbst (vermutlich Shader-Kompilierung oder Streaming)"
    };

    /// <summary>True when the Adaptive Core Engine has a system-side action for this cause.</summary>
    public static bool IsFixableBySystem(StutterCause c) =>
        c is StutterCause.Dpc or StutterCause.Memory or StutterCause.StorageContention or StutterCause.GameStreaming
            or StutterCause.CpuContention or StutterCause.GpuContention;

    public static string Advice(StutterCause c) => c switch
    {
        StutterCause.None => "",
        StutterCause.Dpc => "Die Engine testet höhere Priorität und QoS für das Spiel; im ELITE SYSTEM MODE werden die Spiel-Kerne " +
                            "von den interruptlastigen Kernen getrennt. Typische Verursacher sind Netzwerk-, WLAN-, Audio- und USB-Treiber – " +
                            "ein Treiber-Update hilft oft mehr als jede Einstellung.",
        StutterCause.Memory => "Die Engine senkt testweise die Speicherpriorität speicherhungriger Hintergrundprogramme. Dauerhaft hilft nur " +
                               "mehr freier Arbeitsspeicher (Programme schließen oder RAM aufrüsten). RAM wird nie „bereinigt“.",
        StutterCause.Vram => "Ruckler entstehen, wenn Texturen aus dem vollen Grafikspeicher verdrängt werden. Das lässt sich nur über " +
                             "die Texturqualität oder Auflösung im Spiel lösen – 47 FRAMECORE ändert keine Grafikeinstellungen.",
        StutterCause.StorageContention => "Die Engine drosselt testweise die Programme mit der meisten Datenträgerlast; Indizierung und " +
                                          "Update-Dienste werden während des Boosts pausiert, sofern das Pausieren von Diensten aktiv ist.",
        StutterCause.GameStreaming => "Das Spiel lädt gerade viel nach. Die Engine hält den Datenträger frei (Drosselung anderer Programme); " +
                                     "liegt das Spiel auf einer HDD, hilft eine SSD am meisten.",
        StutterCause.CpuContention => "Die Engine testet EcoQoS und niedrigere Priorität für die gemessenen Hintergrundprogramme bzw. " +
                                      "begrenzt sie auf andere Kerne.",
        StutterCause.GpuContention => "Die Engine testet EcoQoS und niedrigere Priorität für die Programme mit GPU-Last (z. B. Browser-Video, " +
                                      "Live-Hintergründe).",
        _ => "Keines der gemessenen Systemsignale fällt mit den Rucklern zusammen. Typisch sind Shader- bzw. PSO-Kompilierung und " +
             "Streaming der Engine – das lässt sich von außen nicht beheben. Den Shader-Cache des Treibers nicht löschen; nach einem " +
             "Treiber-Update verschwinden solche Ruckler meist nach der ersten Spielsitzung."
    };

    private static string EvidenceText(StutterCause c, CauseScore? s, double perMin)
    {
        string rate = perMin.ToString("0.#", De) + " Ruckler/min";
        if (c == StutterCause.None) return perMin > 0 ? rate + " – unter der Schwelle." : "";
        if (c == StutterCause.Unexplained || s == null) return rate + " – kein Systemsignal fällt mit den Rucklern zusammen.";
        string share = $"bei {Pct(s.SpikeShare)} der Ruckler erhöht, sonst nur {Pct(s.CleanShare)}";
        string kernel = s.KernelHits > 0 ? $"; {s.KernelHits} Kernel-Messung(en) während Rucklern bestätigen es" : "";
        string signal = c switch
        {
            StutterCause.Dpc => "DPC/ISR-Last",
            StutterCause.Memory => "Harte Seitenfehler",
            StutterCause.Vram => "Grafikspeicher-Belegung",
            StutterCause.StorageContention => "Datenträgerlast/-latenz",
            StutterCause.GameStreaming => "Leserate des Spiels",
            StutterCause.CpuContention => "CPU-Last im Hintergrund",
            _ => "GPU-Last anderer Programme"
        };
        return $"{rate}. {signal} {share}{kernel}.";
    }

    private static string Pct(double share) => (share * 100).ToString("0", De) + " %";
}

/// <summary>Present parameters of the measured swap chain (from the DXGI Present events).</summary>
/// <param name="VsyncShare">Share of presents with SyncInterval ≥ 1.</param>
/// <param name="TearingShare">Share of presents with DXGI_PRESENT_ALLOW_TEARING (flip model, tearing allowed).</param>
public sealed record PresentParameters(int Presents, double VsyncShare, double TearingShare, int LastSyncInterval);

/// <summary>Presentation mode and system-caused latency findings (German).</summary>
public sealed record LatencyReport(string PresentMode, IReadOnlyList<string> Issues)
{
    public static LatencyReport Empty { get; } = new("—", Array.Empty<string>());
}

/// <summary>
/// Pure presentation/latency diagnosis from measured values only: display mode (window geometry + shell state), VSync and
/// tearing flags of the DXGI presents, refresh rate, VRR (vendor API, null = unknown), GPU load, DPC/ISR and ready latency.
/// It reports – it changes nothing. Independent flip vs. composition cannot be read without the DxgKrnl provider and is
/// therefore never claimed.
/// </summary>
public static class LatencyDiagnostics
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    public static LatencyReport Evaluate(PresentParameters? present, FrameCore.Overlay.GameDisplayMode mode, int? refreshHz,
        bool? vrr, double? gpuUtil, FrameStats? frames, double? dpcIsrMaxCpu, double? readyP99Us, bool ownLimiterActive)
    {
        var parts = new List<string>(3);
        parts.Add(mode switch
        {
            FrameCore.Overlay.GameDisplayMode.ExclusiveFullscreen => "Exklusives Vollbild",
            FrameCore.Overlay.GameDisplayMode.OptimizedFullscreen => "Vollbild (Windows-optimiert)",
            FrameCore.Overlay.GameDisplayMode.Borderless => "Randloses Vollbild",
            FrameCore.Overlay.GameDisplayMode.Windowed => "Fenstermodus",
            _ => "Anzeigemodus unbekannt"
        });
        bool vsync = present is { VsyncShare: >= 0.5 };
        if (present != null)
        {
            parts.Add(vsync ? "VSync an" : "VSync aus");
            if (present.TearingShare >= 0.5) parts.Add("Flip-Modell, Tearing erlaubt");
        }
        if (refreshHz is > 1) parts.Add(refreshHz + " Hz");
        parts.Add(vrr switch { true => "VRR aktiv", false => "VRR aus", _ => "VRR unbekannt" });

        var issues = new List<string>();
        if (mode == FrameCore.Overlay.GameDisplayMode.Windowed)
            issues.Add("Fenstermodus: Das Bild wird vom Desktop-Fenstermanager zusammengesetzt – meist ein Bild mehr Latenz. " +
                       "Randloses Vollbild oder Vollbild im Spiel wählen.");
        if (vsync && vrr != true)
            issues.Add($"VSync ohne variable Bildwiederholrate: bis zu ein Bild zusätzliche Latenz, und unter {(refreshHz is > 1 ? refreshHz + " FPS" : "der Bildwiederholrate")} springt die Bildrate auf die Hälfte.");
        if (vsync && vrr == true && refreshHz is > 1 && frames is { Fps: > 0 } fv && fv.Fps >= refreshHz.Value - 2)
            issues.Add("VSync greift an der Obergrenze des VRR-Bereichs (zusätzliche Latenz). Ein Limit wenige FPS unter der " +
                       "Bildwiederholrate vermeidet das – der Treiber-FPS-Limiter kann das testen, wenn er im Startdialog erlaubt wurde.");
        if (gpuUtil >= 97 && !ownLimiterActive && frames is { Fps: > 0 })
            issues.Add("GPU dauerhaft voll ausgelastet: Bilder stauen sich in der Render-Warteschlange (höhere Eingabelatenz). Ohne " +
                       "Grafikänderung hilft ein Limit knapp unter der erreichbaren Bildrate (Treiber-FPS-Limiter, optional im Startdialog).");
        if (dpcIsrMaxCpu >= 15)
            issues.Add($"Hohe Treiber-Interruptlast auf einem Kern ({dpcIsrMaxCpu.Value.ToString("0", De)} %) – kann Eingaben und Bilder verzögern.");
        if (readyP99Us >= 1000)
            issues.Add($"Spiel-Threads warten im ungünstigsten Fall {(readyP99Us.Value / 1000).ToString("0.0", De)} ms auf einen freien Kern (Ready-Latenz p99).");
        return new LatencyReport(string.Join(" · ", parts), issues);
    }
}
