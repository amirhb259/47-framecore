using System.Collections.Concurrent;
using FrameCore.Adaptive;
using FrameCore.Core;
using FrameCore.Monitoring;
using FrameCore.Optimization;
using FrameCore.Overlay;

namespace FrameCore.Engine;

/// <summary>
/// The SMART FPS STABILIZER's view of one boost session (part of the Adaptive Core Engine, not a separate optimizer): fed by
/// the monitoring loop once per tick (<see cref="Tick"/>), read by the engine from its own thread. All published values are
/// immutable snapshots behind volatile references; kernel windows from the engine are queued and consumed on the loop thread
/// (the analyzer itself is single-threaded).
/// <para>Measurement load per tick: two frame-statistics passes over the ring buffer (tick + 60 s), one cheap DPC/ISR PDH read
/// (in the pressure sampler). Per-process GPU sampling is only requested while the GPU is busy or stutter is active, the
/// display/present diagnosis runs every 5 s.</para>
/// </summary>
internal sealed class StabilizerContext : IStabilizerContext
{
    private const string Src = "Stabilizer";
    private static readonly TimeSpan LatencyInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MonitorRefresh = TimeSpan.FromSeconds(30);

    private readonly BoosterConfig _cfg;
    private readonly BackgroundManager _bg;
    private readonly StutterAnalyzer _analyzer = new();
    private readonly ConcurrentQueue<(SchedulerStats Stats, bool SpikeTriggered, DateTime Time)> _kernel = new();

    private volatile StutterReport? _stutter;
    private volatile FrameStats? _long;
    private volatile LatencyReport? _latency;
    private volatile ILimiterControl? _limiter;
    private int _refreshHz;          // 0 = unknown (Interlocked/volatile semantics via Volatile.Read)
    private double _gpuUtil = double.NaN;
    private bool _gpuSamplingRequested;

    private DateTime _lastLatency = DateTime.MinValue;
    private DateTime _lastMonitors = DateTime.MinValue;
    private IReadOnlyList<DisplayMonitor> _monitors = Array.Empty<DisplayMonitor>();

    public StabilizerContext(BoosterConfig cfg, BackgroundManager bg)
    {
        _cfg = cfg;
        _bg = bg;
    }

    public StutterReport? Stutter => _stutter;
    public FrameStats? LongStats => _long;
    public LatencyReport? Latency => _latency;
    public int? RefreshHz => Volatile.Read(ref _refreshHz) is > 1 and var hz ? hz : null;
    public double? GpuUtilization => Volatile.Read(ref _gpuUtil) is var u && double.IsFinite(u) ? u : null;
    public ILimiterControl? Limiter => _limiter;

    /// <summary>Frame statistics of the last tick (null without frame data or when the stabilizer is off). Loop thread only.</summary>
    public FrameStats? LastTickStats { get; private set; }

    /// <summary>Set by the session once the GPU that renders the game is known.</summary>
    public void SetLimiter(ILimiterControl? limiter)
    {
        _limiter = limiter;
        LimiterProbed = true;
    }

    /// <summary>True once the limiter backend for the game's GPU was created (also when unsupported).</summary>
    public bool LimiterProbed { get; private set; }

    public void OnKernelWindow(SchedulerStats stats, bool spikeTriggered) =>
        _kernel.Enqueue((stats, spikeTriggered, DateTime.Now));

    public IReadOnlyList<ContenderInfo> GpuContenders(int max)
    {
        _gpuSamplingRequested = true;
        return _bg.GetContenders(ResourceKind.Gpu, max);
    }

    /// <summary>One monitoring tick (loop thread). Never throws.</summary>
    public void Tick(DateTime now, FrameMonitor frames, bool framesRunning, int intervalMs, CpuTelemetry? cpu, GpuTelemetry gpu,
        SystemPressure pressure, GameProcessInfo game, bool alive, SchedulerStats? lastScheduler, bool ownLimiterActive)
    {
        try
        {
            Volatile.Write(ref _gpuUtil, gpu is { Available: true, UtilizationPercent: { } u } ? u : double.NaN);
            if (!_cfg.EnableSmartStabilizer)
            {
                // switched off: no analysis, no GPU sampling – only the long-window numbers for the dashboard
                _long = framesRunning ? frames.GetStats(SmartStabilizer.LongWindow) : null;
                _stutter = null;
                LastTickStats = null;
                return;
            }

            while (_kernel.TryDequeue(out var k)) _analyzer.AddKernelWindow(k.Time, k.Stats, k.SpikeTriggered);

            FrameStats? tick = framesRunning ? frames.GetStats(TimeSpan.FromMilliseconds(intervalMs)) : null;
            LastTickStats = tick;
            _long = framesRunning ? frames.GetStats(SmartStabilizer.LongWindow) : null;

            double? vram = gpu is { VramUsedMb: > 0, VramTotalMb: > 0 } ? gpu.VramUsedMb / gpu.VramTotalMb * 100 : null;
            // Per-process GPU sampling costs PDH queries – only while it can matter (GPU busy or stutter active).
            double? gpuContenders = null;
            bool wantGpu = gpu.UtilizationPercent >= 85 || _stutter is { Active: true };
            if (wantGpu || _gpuSamplingRequested)
            {
                // The first request switches the contender monitor's per-process GPU sampling on for the session.
                _gpuSamplingRequested = true;
                var list = _bg.GetContenders(ResourceKind.Gpu, 8);
                gpuContenders = list.Count == 0 ? 0 : list.Sum(c => c.GpuPercent ?? 0);
            }

            var sample = new StutterSample(now, tick?.SampleCount ?? 0, tick?.SpikeCount ?? 0, pressure.DpcIsrPercentMaxCpu,
                pressure.HardFaultPagesPerSec, vram, pressure.DiskSecPerTransferMs, pressure.DiskBusyPercent,
                pressure.GameReadMbPerSec, cpu?.BackgroundPercent, gpuContenders);
            _stutter = alive ? _analyzer.Update(sample) : null;

            if (now - _lastLatency >= LatencyInterval)
            {
                _lastLatency = now;
                _latency = alive ? EvaluateLatency(now, frames, game, gpu, lastScheduler, pressure, ownLimiterActive) : null;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Stabilizer-Messung fehlgeschlagen", ex);
        }
    }

    private LatencyReport EvaluateLatency(DateTime now, FrameMonitor frames, GameProcessInfo game, GpuTelemetry gpu,
        SchedulerStats? sched, SystemPressure pressure, bool ownLimiter)
    {
        var mode = GameDisplayMode.Unknown;
        int? hz = null;
        try
        {
            if (now - _lastMonitors >= MonitorRefresh || _monitors.Count == 0)
            {
                _monitors = DisplayMonitors.Enumerate();
                _lastMonitors = now;
            }
            IntPtr hwnd = GameWindows.FindMainWindow(game.Pid);
            if (hwnd != IntPtr.Zero)
            {
                var win = GameWindows.Read(hwnd);
                var mon = DisplayMonitors.FromWindow(hwnd, _monitors);
                mode = GameWindows.Classify(win, mon?.Bounds, null);
                if (mon is { RefreshHz: > 1 }) hz = mon.RefreshHz;
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Anzeigemodus nicht ermittelbar: " + ex.Message);
        }
        Volatile.Write(ref _refreshHz, hz ?? 0);
        bool? vrr = null;
        try { vrr = _limiter?.VrrEnabled; } catch { /* unknown */ }
        double? ready = sched is { Available: true } && DateTime.UtcNow - sched.TimeUtc < TimeSpan.FromMinutes(2) ? sched.ReadyLatencyP99Us : null;
        return LatencyDiagnostics.Evaluate(frames.TakePresentParameters(), mode, hz, vrr,
            gpu is { Available: true } ? gpu.UtilizationPercent : null, _long, pressure.DpcIsrPercentMaxCpu, ready, ownLimiter);
    }
}
