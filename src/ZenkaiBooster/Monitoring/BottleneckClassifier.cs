using System.Globalization;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Monitoring;

/// <summary>All inputs of one classification step (one monitor tick). Every part may be null (sensor missing).</summary>
/// <param name="Scheduler">Latest kernel scheduler window of the Adaptive Core Engine (taken only every 30–60 s); ignored
/// when older than <see cref="BottleneckClassifier.SchedulerMaxAge"/>.</param>
public sealed record BottleneckSignals(
    DateTime Time,
    FrameStats? Frames,
    CpuTelemetry? Cpu,
    GpuTelemetry? Gpu,
    SystemPressure? Pressure,
    SchedulerStats? Scheduler,
    GpuAdapter? GameAdapter,
    bool DedicatedGpuPresent);

/// <summary>Raw level of one detector in one sample (relative to its enter/exit thresholds).</summary>
public enum SignalLevel
{
    /// <summary>Sensor missing – treated like <see cref="Below"/> for leaving the state.</summary>
    Unavailable,
    /// <summary>Clearly below the exit threshold.</summary>
    Below,
    /// <summary>Inside the hysteresis band – keeps the current state, resets both dwell timers.</summary>
    Hold,
    /// <summary>Above the enter threshold.</summary>
    Above
}

/// <summary>
/// Enter/exit latch with dwell times: becomes active after the level stayed <see cref="SignalLevel.Above"/> for
/// <see cref="EnterDwell"/>, inactive after it stayed below/unavailable for <see cref="ExitDwell"/> and the state was active
/// for at least <see cref="MinActive"/>. A sample inside the band (Hold) restarts both timers, so a value hovering at the
/// threshold never flaps. Time comes from the samples (deterministic in tests).
/// </summary>
public sealed class HysteresisLatch
{
    public HysteresisLatch(TimeSpan enterDwell, TimeSpan exitDwell, TimeSpan minActive)
    {
        EnterDwell = enterDwell;
        ExitDwell = exitDwell;
        MinActive = minActive;
    }

    public TimeSpan EnterDwell { get; }
    public TimeSpan ExitDwell { get; }
    public TimeSpan MinActive { get; }
    public bool Active { get; private set; }
    public DateTime ActiveSince { get; private set; }

    private DateTime? _aboveSince, _belowSince;

    public bool Update(SignalLevel level, DateTime t)
    {
        switch (level)
        {
            case SignalLevel.Above:
                _belowSince = null;
                _aboveSince ??= t;
                if (!Active && t - _aboveSince.Value >= EnterDwell)
                {
                    Active = true;
                    ActiveSince = t;
                }
                break;
            case SignalLevel.Hold:
                _aboveSince = null;
                _belowSince = null;
                break;
            default: // Below / Unavailable
                _aboveSince = null;
                _belowSince ??= t;
                if (Active && t - _belowSince.Value >= ExitDwell && t - ActiveSince >= MinActive) Active = false;
                break;
        }
        return Active;
    }

    public void Reset()
    {
        Active = false;
        _aboveSince = _belowSince = null;
    }
}

/// <summary>
/// Evidence-based bottleneck classification with thresholds and hysteresis (enter/exit thresholds + dwell times) for:
/// wrong GPU, frame cap, GPU, game thread, whole CPU, background contention, RAM pressure, VRAM pressure, storage,
/// GPU thermal throttling, GPU power limit and CPU clock limit. Missing sensors are reported as „nicht verfügbar“ and
/// never guessed. Stateful, not thread-safe (one instance per monitoring loop). Never throws.
/// <para>Primary limit order (first active wins): wrong GPU → frame cap → RAM → VRAM → storage → GPU → game thread →
/// CPU → background → thermal → power limit → CPU clock limit. Heat/power limits are causes behind a GPU/CPU limit and are
/// therefore usually secondary.</para>
/// </summary>
public sealed class BottleneckClassifier
{
    // ------------------------------------------------------------------ thresholds (enter / exit)
    public const double GpuEnter = 94, GpuExit = 85;
    /// <summary>GPU load at which CPU-side verdicts are vetoed / left.</summary>
    public const double GpuBusyVeto = 92, GpuIdleForCpu = 85;
    public const double GameThreadEnter = 90, GameThreadExit = 78;
    public const double CpuTotalEnter = 90, CpuTotalExit = 80;
    public const double BackgroundEnter = 15, BackgroundExit = 10;
    public const double SchedulerShareEnter = 10, SchedulerShareExit = 6;
    public const double RamAvailEnterPercent = 8, RamAvailExitPercent = 12;
    public const double RamAvailFaultPercent = 15;
    public const double CommitEnterPercent = 92, CommitExitPercent = 88;
    public const double HardFaultsEnter = 1000, HardFaultsExit = 300;
    public const double VramEnterPercent = 92, VramExitPercent = 85;
    public const double DiskBusyEnter = 90, DiskBusyExit = 70;
    public const double DiskLatencyEnterMs = 30, DiskLatencyExitMs = 15;
    public const double StutterEnterPerMin = 6, StutterExitPerMin = 2;
    public const double PerfLimitEnter = 10, PerfLimitExit = 3;
    public const double FrameCapTolerancePercent = 2, FrameCapExitPercent = 4;
    public const double FrameCapMaxCv = 0.06, FrameCapExitCv = 0.12;
    /// <summary>Usual V-Sync / limiter targets (refresh rates and in-game caps).</summary>
    public static readonly double[] CommonCaps = { 30, 48, 50, 60, 72, 75, 90, 100, 120, 144, 165, 170, 175, 180, 200, 240, 280, 360 };

    public static readonly TimeSpan SchedulerMaxAge = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan Dwell5 = TimeSpan.FromSeconds(5);
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    private static readonly LimitKind[] PrimaryOrder =
    {
        LimitKind.WrongGpu, LimitKind.FrameCap, LimitKind.RamPressure, LimitKind.VramPressure, LimitKind.Storage,
        LimitKind.Gpu, LimitKind.CpuGameThread, LimitKind.Cpu, LimitKind.BackgroundContention,
        LimitKind.ThermalThrottling, LimitKind.PowerLimit, LimitKind.CpuClockLimit
    };

    private readonly Dictionary<LimitKind, HysteresisLatch> _latches = new()
    {
        [LimitKind.WrongGpu] = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
        [LimitKind.FrameCap] = new(Dwell5, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)),
        [LimitKind.RamPressure] = new(Dwell5, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)),
        [LimitKind.VramPressure] = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)),
        [LimitKind.Storage] = new(Dwell5, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(20)),
        [LimitKind.Gpu] = new(Dwell5, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)),
        [LimitKind.CpuGameThread] = new(Dwell5, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)),
        [LimitKind.Cpu] = new(Dwell5, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)),
        [LimitKind.BackgroundContention] = new(Dwell5, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)),
        [LimitKind.ThermalThrottling] = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)),
        [LimitKind.PowerLimit] = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)),
        [LimitKind.CpuClockLimit] = new(Dwell5, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15)),
    };

    /// <summary>Latest report (null before the first <see cref="Update"/>).</summary>
    public BottleneckReport? Last { get; private set; }

    /// <summary>One classification step. Never throws (on an internal error the previous report is returned).</summary>
    public BottleneckReport Update(BottleneckSignals s)
    {
        try
        {
            Last = Classify(s);
        }
        catch (Exception ex)
        {
            Log.Warn("Bottleneck", "Engpass-Klassifikation fehlgeschlagen", ex);
            Last ??= new BottleneckReport(s.Time, LimitKind.Unknown, Title(LimitKind.Unknown), "Analyse nicht möglich.", "",
                Array.Empty<LimitFinding>(), Array.Empty<SignalStatus>(), null);
        }
        return Last;
    }

    private BottleneckReport Classify(BottleneckSignals s)
    {
        DateTime t = s.Time;
        var levels = new Dictionary<LimitKind, SignalLevel>(PrimaryOrder.Length);
        foreach (var kind in PrimaryOrder) levels[kind] = Level(kind, s);
        foreach (var (kind, level) in levels) _latches[kind].Update(level, t);

        bool haveFrames = HasFrames(s.Frames);
        var findings = new List<LimitFinding>();
        foreach (var kind in PrimaryOrder)
        {
            var latch = _latches[kind];
            if (!latch.Active) continue;
            findings.Add(new LimitFinding(kind, Title(kind), Evidence(kind, s), Math.Round((t - latch.ActiveSince).TotalSeconds)));
        }

        LimitKind primary;
        if (findings.Count > 0 && findings[0].Kind == LimitKind.WrongGpu) primary = LimitKind.WrongGpu;
        else if (!haveFrames) primary = LimitKind.Unknown;
        else primary = findings.Count > 0 ? findings[0].Kind : LimitKind.Balanced;

        string summary = primary switch
        {
            LimitKind.Unknown => "Keine Frame-Daten – warte auf Bilder vom Spiel …",
            LimitKind.Balanced => BalancedText(s),
            _ => findings[0].Evidence
        };

        return new BottleneckReport(t, primary, Title(primary), summary, Advice(primary), findings, Signals(s),
            haveFrames ? s.Frames!.SpikesPerMinute : null);
    }

    // ------------------------------------------------------------------ detectors (pure)
    /// <summary>Raw level of one detector for one sample (pure – exposed for tests).</summary>
    public static SignalLevel Level(LimitKind kind, BottleneckSignals s)
    {
        double? gpuUtil = s.Gpu is { Available: true } ? s.Gpu.UtilizationPercent : null;
        bool haveFrames = HasFrames(s.Frames);
        var p = s.Pressure;
        switch (kind)
        {
            case LimitKind.WrongGpu:
                return s.GameAdapter?.IsIntegrated == true && s.DedicatedGpuPresent ? SignalLevel.Above : SignalLevel.Below;

            case LimitKind.FrameCap:
                return FrameCapLevel(s, gpuUtil);

            case LimitKind.Gpu:
                if (gpuUtil is not { } u) return SignalLevel.Unavailable;
                return u >= GpuEnter ? SignalLevel.Above : u < GpuExit ? SignalLevel.Below : SignalLevel.Hold;

            case LimitKind.CpuGameThread:
            {
                if (s.Cpu == null || !haveFrames) return SignalLevel.Unavailable;
                double h = s.Cpu.HottestGameThreadPercent;
                if (gpuUtil >= GpuBusyVeto || h < GameThreadExit) return SignalLevel.Below;
                return h >= GameThreadEnter && !(gpuUtil >= GpuIdleForCpu) ? SignalLevel.Above : SignalLevel.Hold;
            }

            case LimitKind.Cpu:
            {
                if (s.Cpu == null || !haveFrames) return SignalLevel.Unavailable;
                double total = s.Cpu.TotalPercent;
                if (gpuUtil >= GpuBusyVeto || total < CpuTotalExit) return SignalLevel.Below;
                return total >= CpuTotalEnter && !(gpuUtil >= GpuIdleForCpu) ? SignalLevel.Above : SignalLevel.Hold;
            }

            case LimitKind.BackgroundContention:
            {
                if (s.Cpu == null || !haveFrames) return SignalLevel.Unavailable;
                double bg = s.Cpu.BackgroundPercent;
                double share = SchedulerShare(s);
                if (gpuUtil >= GpuBusyVeto) return SignalLevel.Below;
                bool above = (bg >= BackgroundEnter || share >= SchedulerShareEnter) && !(gpuUtil >= GpuIdleForCpu);
                if (above) return SignalLevel.Above;
                return bg < BackgroundExit && share < SchedulerShareExit ? SignalLevel.Below : SignalLevel.Hold;
            }

            case LimitKind.RamPressure:
            {
                double? a = p?.AvailableRamPercent, c = p?.CommitPercent, hf = p?.HardFaultPagesPerSec;
                if (a == null && c == null) return SignalLevel.Unavailable;
                bool above = a < RamAvailEnterPercent || c >= CommitEnterPercent || (a < RamAvailFaultPercent && hf >= HardFaultsEnter);
                if (above) return SignalLevel.Above;
                bool below = !(a < RamAvailExitPercent) && !(c >= CommitExitPercent) && !(a < RamAvailFaultPercent && hf >= HardFaultsExit);
                return below ? SignalLevel.Below : SignalLevel.Hold;
            }

            case LimitKind.VramPressure:
            {
                if (VramPercent(s) is not { } v) return SignalLevel.Unavailable;
                return v >= VramEnterPercent ? SignalLevel.Above : v < VramExitPercent ? SignalLevel.Below : SignalLevel.Hold;
            }

            case LimitKind.Storage:
            {
                double? busy = p?.DiskBusyPercent, lat = p?.DiskSecPerTransferMs;
                if (busy == null && lat == null) return SignalLevel.Unavailable;
                // A busy disk only limits the game when frame-time spikes occur at the same time.
                if (!haveFrames) return SignalLevel.Below;
                double stutter = s.Frames!.SpikesPerMinute;
                bool stressed = busy >= DiskBusyEnter || lat >= DiskLatencyEnterMs;
                if (stressed && stutter >= StutterEnterPerMin) return SignalLevel.Above;
                bool relaxed = !(busy >= DiskBusyExit) && !(lat >= DiskLatencyExitMs);
                return relaxed || stutter < StutterExitPerMin ? SignalLevel.Below : SignalLevel.Hold;
            }

            case LimitKind.ThermalThrottling:
            {
                var th = s.Gpu?.Throttle;
                if (th == null) return SignalLevel.Unavailable;
                return th.Thermal || th.HardwareSlowdown ? SignalLevel.Above : SignalLevel.Below;
            }

            case LimitKind.PowerLimit:
            {
                var th = s.Gpu?.Throttle;
                if (th == null) return SignalLevel.Unavailable;
                return th.PowerCap || th.CurrentLimit ? SignalLevel.Above : SignalLevel.Below;
            }

            case LimitKind.CpuClockLimit:
            {
                if (p?.CpuClockLimitPercent is not { } pl) return SignalLevel.Unavailable;
                return pl >= PerfLimitEnter ? SignalLevel.Above : pl < PerfLimitExit ? SignalLevel.Below : SignalLevel.Hold;
            }

            default:
                return SignalLevel.Unavailable;
        }
    }

    private static SignalLevel FrameCapLevel(BottleneckSignals s, double? gpuUtil)
    {
        if (!HasFrames(s.Frames)) return SignalLevel.Unavailable;
        double fps = s.Frames!.Fps;

        // 1) driver limiter (Radeon FRTC) reached
        if (s.Gpu?.FrtcEnabled == true && s.Gpu.FrtcMaxFps is > 0)
        {
            int cap = s.Gpu.FrtcMaxFps.Value;
            double tolerance = Math.Max(2.0, cap * 0.05);
            return fps >= cap - tolerance ? SignalLevel.Above : SignalLevel.Below;
        }

        // 2) stable frame rate at a usual cap value while neither GPU nor CPU is saturated (V-Sync / in-game limit)
        if (gpuUtil >= GpuBusyVeto) return SignalLevel.Below;
        if (s.Cpu is { } cpu && (cpu.HottestGameThreadPercent >= GameThreadEnter || cpu.TotalPercent >= CpuTotalEnter)) return SignalLevel.Below;
        double? cv = FrameTimeCv(s.Frames.RecentFrameTimesMs);
        double dev = NearestCapDeviationPercent(fps, out _);
        if (cv is not { } c) return SignalLevel.Below;
        if (dev <= FrameCapTolerancePercent && c <= FrameCapMaxCv && !(gpuUtil >= GpuIdleForCpu)) return SignalLevel.Above;
        return dev > FrameCapExitPercent || c > FrameCapExitCv ? SignalLevel.Below : SignalLevel.Hold;
    }

    /// <summary>Relative deviation (%) of <paramref name="fps"/> from the nearest value of <see cref="CommonCaps"/>.</summary>
    public static double NearestCapDeviationPercent(double fps, out double cap)
    {
        cap = 0;
        double best = double.MaxValue;
        foreach (double c in CommonCaps)
        {
            double d = Math.Abs(fps - c) / c * 100;
            if (d < best) { best = d; cap = c; }
        }
        return best;
    }

    /// <summary>Coefficient of variation of the frame times (stdev / mean), null with fewer than 30 frames.</summary>
    public static double? FrameTimeCv(IReadOnlyList<double> ms)
    {
        if (ms == null || ms.Count < 30) return null;
        double sum = 0, sq = 0;
        int n = 0;
        for (int i = 0; i < ms.Count; i++)
        {
            double v = ms[i];
            if (!(v > 0) || !double.IsFinite(v)) continue;
            sum += v; sq += v * v; n++;
        }
        if (n < 30) return null;
        double mean = sum / n;
        double var = Math.Max(0, sq / n - mean * mean);
        return mean > 0 ? Math.Sqrt(var) / mean : null;
    }

    private static bool HasFrames(FrameStats? f) => f is { SampleCount: >= 2, Fps: > 0 };

    private static double SchedulerShare(BottleneckSignals s)
    {
        var st = s.Scheduler;
        // Sample time may be local (DateTime.Now) or UTC; SchedulerStats.TimeUtc is UTC.
        if (st is not { Available: true } || s.Time.ToUniversalTime() - st.TimeUtc > SchedulerMaxAge) return 0;
        double share = 0;
        foreach (var c in st.TopContenders) share += c.SharePercent;
        return share;
    }

    /// <summary>Dedicated VRAM use in % of the adapter's VRAM; null when unknown or the game renders on an iGPU (shared memory).</summary>
    public static double? VramPercent(BottleneckSignals s)
    {
        if (s.GameAdapter?.IsIntegrated == true) return null;
        if (s.Gpu is not { Available: true } g || g.VramUsedMb is not { } used || g.VramTotalMb is not > 0) return null;
        return Math.Clamp(used / g.VramTotalMb.Value * 100, 0, 100);
    }

    // ------------------------------------------------------------------ texts
    public static string Title(LimitKind k) => k switch
    {
        LimitKind.Unknown => "Analyse läuft",
        LimitKind.Balanced => "Ausgeglichen",
        LimitKind.WrongGpu => "Falsche GPU",
        LimitKind.FrameCap => "FPS-Limit aktiv",
        LimitKind.Gpu => "GPU-Limit",
        LimitKind.CpuGameThread => "Game-Thread-Limit",
        LimitKind.Cpu => "CPU-Limit",
        LimitKind.BackgroundContention => "Hintergrundlast",
        LimitKind.RamPressure => "RAM-Druck",
        LimitKind.VramPressure => "VRAM-Druck",
        LimitKind.Storage => "Datenträger-Limit",
        LimitKind.ThermalThrottling => "Thermische Drosselung",
        LimitKind.PowerLimit => "Power-Limit",
        LimitKind.CpuClockLimit => "CPU-Taktbegrenzung",
        _ => k.ToString()
    };

    private static string Evidence(LimitKind k, BottleneckSignals s)
    {
        var p = s.Pressure;
        var g = s.Gpu;
        var c = s.Cpu;
        switch (k)
        {
            case LimitKind.WrongGpu:
                return $"Spiel läuft auf der iGPU ({s.GameAdapter?.Name}) statt auf der dedizierten Grafikkarte.";
            case LimitKind.FrameCap:
                if (g?.FrtcEnabled == true && g.FrtcMaxFps is > 0)
                    return $"Treiber-Limit (FRTC) {g.FrtcMaxFps} FPS erreicht ({F0(s.Frames!.Fps)} FPS).";
                NearestCapDeviationPercent(s.Frames!.Fps, out double cap);
                return $"Konstant {F0(s.Frames.Fps)} FPS (≈ {F0(cap)}, Frametime-Schwankung {F0((FrameTimeCv(s.Frames.RecentFrameTimesMs) ?? 0) * 100)} %), " +
                       $"GPU {Pct(g?.UtilizationPercent)}, CPU nicht ausgelastet – wahrscheinlich V-Sync oder ein FPS-Limit im Spiel.";
            case LimitKind.Gpu:
                return $"GPU-Auslastung {Pct(g?.UtilizationPercent)} (Schwelle {F0(GpuEnter)} %).";
            case LimitKind.CpuGameThread:
                return $"Thread {c?.HottestGameThreadId} bei {F0(c?.HottestGameThreadPercent ?? 0)} % eines Kerns, GPU {Pct(g?.UtilizationPercent)}.";
            case LimitKind.Cpu:
                return $"CPU gesamt {F0(c?.TotalPercent ?? 0)} % (Spiel {F0(c?.GameProcessPercent ?? 0)} %, Hintergrund {F0(c?.BackgroundPercent ?? 0)} %), GPU {Pct(g?.UtilizationPercent)}.";
            case LimitKind.BackgroundContention:
            {
                string sched = SchedulerShare(s) is > 0 and var sh ? $", Kernel-Messung: Konkurrenten belegen {F0(sh)} % der Spiel-Threads" : "";
                return $"{F0(c?.BackgroundPercent ?? 0)} % CPU außerhalb des Spiels{sched}, GPU {Pct(g?.UtilizationPercent)}.";
            }
            case LimitKind.RamPressure:
                return $"Freier RAM {Mb(p?.AvailableRamMb)} ({Pct(p?.AvailableRamPercent)}), Commit {Pct(p?.CommitPercent)} des Limits, " +
                       $"harte Seitenfehler {F0(p?.HardFaultPagesPerSec)} Seiten/s.";
            case LimitKind.VramPressure:
                return $"VRAM {Mb(g?.VramUsedMb)} von {Mb(g?.VramTotalMb)} belegt ({Pct(VramPercent(s))}, gesamter Adapter).";
            case LimitKind.Storage:
                return $"Datenträger {p?.BusiestDisk ?? "?"} {Pct(p?.DiskBusyPercent)} ausgelastet, {F1(p?.DiskSecPerTransferMs)} ms pro Zugriff; " +
                       $"{F1(s.Frames?.SpikesPerMinute)} Ruckler/min; Spiel liest {F1(p?.GameReadMbPerSec)} MB/s.";
            case LimitKind.ThermalThrottling:
                return g?.Throttle is { Thermal: true }
                    ? g.Throttle.Derived
                        ? $"GPU-Temperatur am gemeldeten Maximum ({Deg(g.TemperatureC)}, Hotspot {Deg(g.HotspotC)}) – Drosselung abgeleitet, Quelle {g.Throttle.Source}."
                        : $"GPU senkt den Takt wegen Temperatur ({Deg(g.TemperatureC)}, vom Treiber gemeldet, Quelle {g.Throttle.Source})."
                    : $"GPU meldet Hardware-Drosselung (Temperatur oder Stromversorgung, {Deg(g?.TemperatureC)}).";
            case LimitKind.PowerLimit:
                return $"GPU erreicht ihr Power-Limit ({F0(g?.PowerW)} W) und senkt den Takt.";
            case LimitKind.CpuClockLimit:
                return $"CPU garantiert nur {F0(p?.CpuGuaranteedPerformancePercent)} % ihrer Nennleistung (Energierichtlinie, Power-Limit oder Temperatur), " +
                       $"Takt {F0(p?.CpuPercentOfMaxFrequency)} % des Maximums{(p?.OnBattery == true ? ", Akkubetrieb" : "")}.";
            default:
                return "";
        }
    }

    private static string BalancedText(BottleneckSignals s)
    {
        var f = s.Frames!;
        string detail = s.Gpu?.UtilizationPercent is { } u ? $" GPU {F0(u)} %" : "";
        if (s.Cpu != null) detail += $"{(detail.Length > 0 ? "," : "")} CPU {F0(s.Cpu.TotalPercent)} %";
        return $"Ausgeglichen – {F0(f.Fps)} FPS, 1 % Low {F0(f.OnePercentLowFps)} FPS.{(detail.Length > 0 ? detail + "." : "")}";
    }

    public static string Advice(LimitKind k) => k switch
    {
        LimitKind.WrongGpu => "Grafikeinstellung auf „Hohe Leistung“ setzen und das Spiel neu starten – vorher hilft keine andere Änderung.",
        LimitKind.FrameCap => "Die FPS sind begrenzt (Limit/V-Sync). Mehr FPS nur durch Anheben oder Abschalten des Limits.",
        LimitKind.Gpu => "Die Grafikkarte ist voll ausgelastet – CPU-seitige Änderungen bringen hier nichts. Mehr FPS nur über Grafikeinstellungen, Auflösung oder Upscaling (FSR, DLSS, XeSS).",
        LimitKind.CpuGameThread => "Ein Spiel-Thread ist das Limit (Server-Skripte, viele Entities). Geprüft werden Spiel-QoS/-Priorität, Energiesparplan und das Drosseln von Konkurrenten.",
        LimitKind.Cpu => "Die CPU ist voll ausgelastet. Geprüft werden das Drosseln/Auslagern von Konkurrenten und die Spielpriorität.",
        LimitKind.BackgroundContention => "Andere Programme nehmen dem Spiel CPU-Zeit. Geprüft wird das Drosseln bzw. Auslagern der gemessenen Konkurrenten.",
        LimitKind.RamPressure => "Arbeitsspeicher knapp. Geprüft wird eine niedrigere Speicherpriorität für Hintergrundprogramme; RAM wird nie „bereinigt“. Dauerhaft hilft nur, Programme zu schließen oder RAM nachzurüsten.",
        LimitKind.VramPressure => "Grafikspeicher fast voll – Texturqualität oder Auflösung senken bzw. andere GPU-Programme schließen. CPU-seitig nicht lösbar.",
        LimitKind.Storage => "Datenträger ausgelastet, während Ruckler auftreten. Geprüft wird das Drosseln der Programme mit der meisten Datenträgerlast; Indizierung/Update-Dienste werden (falls aktiviert) bereits pausiert.",
        LimitKind.ThermalThrottling => "Die GPU drosselt wegen Temperatur. Kühlung/Lüfterkurve prüfen; ein Höchstleistungsplan würde nur zusätzliche Wärme erzeugen.",
        LimitKind.PowerLimit => "Die GPU läuft am Power-Limit (bei voller Last normal). Takt/Spannung werden bewusst nicht verändert.",
        LimitKind.CpuClockLimit => "Die CPU wird von der Firmware gebremst (Temperatur oder Power-Limit). Energiesparplan „Höchstleistung“/100 % Prozessorzustand wären hier kontraproduktiv und werden nicht getestet.",
        _ => ""
    };

    private static IReadOnlyList<SignalStatus> Signals(BottleneckSignals s)
    {
        var p = s.Pressure;
        var g = s.Gpu;
        const string na = "nicht verfügbar";
        var list = new List<SignalStatus>(10)
        {
            HasFrames(s.Frames)
                ? new("Frames", true, $"{F0(s.Frames!.Fps)} FPS, 1 % Low {F0(s.Frames.OnePercentLowFps)}, {F1(s.Frames.SpikesPerMinute)} Ruckler/min", "ETW (DXGI Present)")
                : new("Frames", false, null, "Noch keine Frame-Daten"),
            s.Cpu != null
                ? new("CPU", true, $"{F0(s.Cpu.TotalPercent)} % gesamt, heißester Spiel-Thread {F0(s.Cpu.HottestGameThreadPercent)} %", null)
                : new("CPU", false, null, na),
            g is { Available: true, UtilizationPercent: { } gu }
                ? new("GPU-Auslastung", true, Pct(gu), g.Source)
                : new("GPU-Auslastung", false, null, na),
            VramPercent(s) is { } vp
                ? new("VRAM", true, $"{Mb(g!.VramUsedMb)} / {Mb(g.VramTotalMb)} ({Pct(vp)})", g.Source)
                : new("VRAM", false, null, s.GameAdapter?.IsIntegrated == true ? "iGPU nutzt gemeinsamen Arbeitsspeicher" : na),
            p?.AvailableRamMb is { } avail
                ? new("RAM", true, $"{Mb(avail)} frei ({Pct(p.AvailableRamPercent)}), Commit {Pct(p.CommitPercent)}", "GlobalMemoryStatusEx")
                : new("RAM", false, null, na),
            p?.HardFaultPagesPerSec is { } hf
                ? new("Harte Seitenfehler", true, $"{F0(hf)} Seiten/s", @"\Memory\Pages Input/sec")
                : new("Harte Seitenfehler", false, null, na),
            p?.DiskBusyPercent is { } db
                ? new("Datenträger", true, $"{p.BusiestDisk} – {Pct(db)} ausgelastet, {F1(p.DiskSecPerTransferMs)} ms/Zugriff", @"\PhysicalDisk(*)")
                : new("Datenträger", false, null, na),
            p?.CpuClockLimitPercent is { } pl
                ? new("CPU-Leistungslimit", true, $"{F0(pl)} % begrenzt (garantiert {F0(p.CpuGuaranteedPerformancePercent)} %), Takt {F0(p.CpuPercentOfMaxFrequency)} % des Maximums", @"\Processor Information(_Total)")
                : new("CPU-Leistungslimit", false, null, na),
            g?.Throttle is { } th
                ? new("GPU-Drosselgründe", true, ThrottleText(th), th.Source)
                : new("GPU-Drosselgründe", false, null, g is { Available: true } ? $"{g.Source} meldet keine Drosselgründe" : na),
            g?.TemperatureC is { } temp
                ? new("GPU-Temperatur", true, g.HotspotC is { } hs ? $"{Deg(temp)} (Hotspot {Deg(hs)})" : Deg(temp), g.Source)
                : new("GPU-Temperatur", false, null, na),
            s.Scheduler is { Available: true }
                ? new("Scheduler (Kernel-ETW)", true, $"{F0(SchedulerShare(s))} % Konkurrenz-Anteil", "Adaptive Core Engine")
                : new("Scheduler (Kernel-ETW)", false, null, s.Scheduler?.Error ?? "noch keine Messung")
        };
        return list;
    }

    private static string ThrottleText(GpuThrottleInfo th)
    {
        var parts = new List<string>(5);
        if (th.Thermal) parts.Add("Temperatur");
        if (th.PowerCap) parts.Add("Power-Limit");
        if (th.CurrentLimit) parts.Add("Strom-Limit");
        if (th.VoltageLimit) parts.Add("Spannungs-Limit");
        if (th.HardwareSlowdown) parts.Add("Hardware-Drosselung");
        string text = parts.Count == 0 ? (th.Idle ? "keine (GPU im Leerlauf)" : "keine") : string.Join(", ", parts);
        return th.Derived
            ? text + " – abgeleitet aus Sensorwerten, kein vom Treiber gemeldeter Grund" + (th.Detail is { Length: > 0 } d ? $" ({d})" : "")
            : text + " – vom Treiber gemeldet";
    }

    private static string F0(double? v) => v is { } d ? d.ToString("0", De) : "?";
    private static string F1(double? v) => v is { } d ? d.ToString("0.#", De) : "?";
    private static string Pct(double? v) => v is { } d ? d.ToString("0", De) + " %" : "? %";
    private static string Mb(double? v) => v is { } d ? (d >= 1024 ? (d / 1024).ToString("0.0", De) + " GB" : d.ToString("0", De) + " MB") : "?";
    private static string Deg(double? v) => v is { } d ? d.ToString("0", De) + " °C" : "? °C";
}
