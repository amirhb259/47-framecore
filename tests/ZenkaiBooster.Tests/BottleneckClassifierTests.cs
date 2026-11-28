using ZenkaiBooster.Core;
using ZenkaiBooster.Gpu;
using ZenkaiBooster.Monitoring;

namespace ZenkaiBooster.Tests;

/// <summary>Pure classification with synthetic signal series (simulated – no hardware involved).</summary>
public class BottleneckClassifierTests
{
    private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private static readonly GpuAdapter Dgpu = new("Dedicated GPU", 1, 0x10DE, 0x2684, 16UL << 30, false);
    private static readonly GpuAdapter Igpu = new("Integrated GPU", 2, 0x1002, 0x5678, 512UL << 20, true);

    private static FrameStats Frames(double fps, double spikesPerMin = 0, double jitter = 0.2)
    {
        double ft = 1000 / fps;
        var recent = Enumerable.Range(0, 120).Select(i => ft + (i % 2 == 0 ? jitter : -jitter)).ToArray();
        return new FrameStats(fps, ft, fps * 0.8, fps * 0.7, ft * 1.5, (int)(fps * 5), recent) { SpikesPerMinute = spikesPerMin };
    }

    private static CpuTelemetry Cpu(double total = 30, double hottest = 40, double background = 5) =>
        new(total, Math.Max(0, total - background), hottest, 4242, background, Array.Empty<double>(), null);

    private static GpuTelemetry Gpu(double? util, double? vramUsed = 4000, double? vramTotal = 16000, GpuThrottleInfo? throttle = null) =>
        (GpuTelemetry.None with { Available = true, Source = "NVML", UtilizationPercent = util, VramUsedMb = vramUsed, VramTotalMb = vramTotal })
        with { Throttle = throttle };

    private static SystemPressure Pressure(double availPct = 50, double commitPct = 40, double hardFaults = 0,
        double diskBusy = 5, double diskMs = 1, double? perfLimit = 0) =>
        new(32768, 32768 * availPct / 100, 40000 * commitPct / 100, 40000, hardFaults, diskBusy, diskMs, "0 C:", 1, 0, 50,
            perfLimit is { } l ? 100 - l : null, 100, false);   // counter reports guaranteed performance (100 = no limit)

    private static BottleneckSignals S(int second, FrameStats? frames = null, CpuTelemetry? cpu = null, GpuTelemetry? gpu = null,
        SystemPressure? p = null, GpuAdapter? adapter = null) =>
        new(T0.AddSeconds(second), frames ?? Frames(83), cpu ?? Cpu(), gpu ?? Gpu(60), p ?? Pressure(), null, adapter ?? Dgpu, true);

    /// <summary>Feeds one signal per second from <paramref name="from"/> to <paramref name="to"/> (inclusive).</summary>
    private static BottleneckReport Run(BottleneckClassifier c, int from, int to, Func<int, BottleneckSignals> make)
    {
        BottleneckReport r = null!;
        for (int s = from; s <= to; s++) r = c.Update(make(s));
        return r;
    }

    [Fact]
    public void Gpu_limit_needs_the_enter_dwell_time()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 3, s => S(s, gpu: Gpu(99)));
        Assert.Equal(LimitKind.Balanced, r.Primary);           // 3 s above → not yet
        r = Run(c, 4, 6, s => S(s, gpu: Gpu(99)));
        Assert.Equal(LimitKind.Gpu, r.Primary);                 // ≥ 5 s above → GPU limit
        Assert.Contains("99", r.Summary);
        Assert.Contains("Upscaling", r.Advice);
    }

    [Fact]
    public void Single_spike_above_the_threshold_does_not_enter()
    {
        var c = new BottleneckClassifier();
        for (int s = 0; s < 30; s++)
        {
            var r = c.Update(S(s, gpu: Gpu(s % 4 == 0 ? 99 : 80)));
            Assert.NotEqual(LimitKind.Gpu, r.Primary);
        }
    }

    [Fact]
    public void Value_hovering_in_the_hysteresis_band_does_not_flap()
    {
        var c = new BottleneckClassifier();
        Run(c, 0, 6, s => S(s, gpu: Gpu(99)));
        Assert.Equal(LimitKind.Gpu, c.Last!.Primary);
        // 86 … 93 % is inside the band (exit < 85, enter ≥ 94): stays GPU-limited for a whole minute
        for (int s = 7; s < 70; s++)
        {
            var r = c.Update(S(s, gpu: Gpu(s % 2 == 0 ? 86 : 93)));
            Assert.Equal(LimitKind.Gpu, r.Primary);
        }
    }

    [Fact]
    public void Leaving_needs_exit_dwell_and_minimum_active_time()
    {
        var c = new BottleneckClassifier();
        Run(c, 0, 6, s => S(s, gpu: Gpu(99)));                  // active at t = 5
        var r = Run(c, 7, 12, s => S(s, gpu: Gpu(50)));         // 6 s below (< 8 s exit dwell)
        Assert.Equal(LimitKind.Gpu, r.Primary);
        r = Run(c, 13, 22, s => S(s, gpu: Gpu(50)));            // ≥ 8 s below and ≥ 15 s active
        Assert.Equal(LimitKind.Balanced, r.Primary);
    }

    [Fact]
    public void Alternating_below_and_above_never_produces_a_flapping_verdict()
    {
        var c = new BottleneckClassifier();
        var primaries = new List<LimitKind>();
        for (int s = 0; s < 120; s++)
            primaries.Add(c.Update(S(s, gpu: Gpu((s / 3) % 2 == 0 ? 99 : 70))).Primary);   // 3 s up, 3 s down
        Assert.DoesNotContain(LimitKind.Gpu, primaries);
    }

    [Fact]
    public void Game_thread_limit_when_one_thread_saturates_and_the_gpu_waits()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, cpu: Cpu(total: 35, hottest: 98), gpu: Gpu(55)));
        Assert.Equal(LimitKind.CpuGameThread, r.Primary);
        Assert.Contains("4242", r.Summary);
    }

    [Fact]
    public void Busy_gpu_vetoes_cpu_verdicts()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 10, s => S(s, cpu: Cpu(total: 95, hottest: 98), gpu: Gpu(99)));
        Assert.Equal(LimitKind.Gpu, r.Primary);
        Assert.False(r.Has(LimitKind.CpuGameThread));
        Assert.False(r.Has(LimitKind.Cpu));
    }

    [Fact]
    public void Background_contention_from_cpu_sampling()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, cpu: Cpu(total: 60, hottest: 60, background: 25), gpu: Gpu(60)));
        Assert.Equal(LimitKind.BackgroundContention, r.Primary);
    }

    [Fact]
    public void Ram_pressure_from_low_available_memory_with_evidence()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, p: Pressure(availPct: 5, hardFaults: 2500)));
        Assert.Equal(LimitKind.RamPressure, r.Primary);
        Assert.Contains("Seitenfehler", r.Summary);
        Assert.Contains("nie „bereinigt“", r.Advice);
    }

    [Fact]
    public void Ram_pressure_from_commit_charge_near_the_limit()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, p: Pressure(availPct: 30, commitPct: 95)));
        Assert.Equal(LimitKind.RamPressure, r.Primary);
    }

    [Fact]
    public void Moderate_free_memory_with_hard_faults_counts_as_pressure_but_plain_low_use_does_not()
    {
        var c = new BottleneckClassifier();
        Assert.Equal(LimitKind.RamPressure, Run(c, 0, 8, s => S(s, p: Pressure(availPct: 13, hardFaults: 1500))).Primary);
        var c2 = new BottleneckClassifier();
        Assert.Equal(LimitKind.Balanced, Run(c2, 0, 8, s => S(s, p: Pressure(availPct: 13, hardFaults: 50))).Primary);
    }

    [Fact]
    public void Vram_pressure_needs_ten_seconds_and_is_secondary_to_ram()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, gpu: Gpu(70, vramUsed: 15500, vramTotal: 16000)));
        Assert.False(r.Has(LimitKind.VramPressure));
        r = Run(c, 9, 11, s => S(s, gpu: Gpu(70, vramUsed: 15500, vramTotal: 16000)));
        Assert.Equal(LimitKind.VramPressure, r.Primary);
        Assert.Contains("gesamter Adapter", r.Summary);
    }

    [Fact]
    public void Vram_is_not_available_on_an_igpu()
    {
        var s = S(0, gpu: Gpu(70, vramUsed: 500, vramTotal: 512), adapter: Igpu) with { DedicatedGpuPresent = false };
        Assert.Equal(SignalLevel.Unavailable, BottleneckClassifier.Level(LimitKind.VramPressure, s));
        var r = new BottleneckClassifier().Update(s);
        var vram = Assert.Single(r.Signals, x => x.Name == "VRAM");
        Assert.False(vram.Available);
        Assert.Contains("gemeinsamen", vram.Note);
    }

    [Fact]
    public void Storage_limit_needs_a_busy_disk_and_stutter_at_the_same_time()
    {
        var busyNoStutter = new BottleneckClassifier();
        var r = Run(busyNoStutter, 0, 10, s => S(s, frames: Frames(83, spikesPerMin: 0), p: Pressure(diskBusy: 99, diskMs: 45)));
        Assert.False(r.Has(LimitKind.Storage));

        var stutterIdleDisk = new BottleneckClassifier();
        r = Run(stutterIdleDisk, 0, 10, s => S(s, frames: Frames(83, spikesPerMin: 20), p: Pressure(diskBusy: 10, diskMs: 2)));
        Assert.False(r.Has(LimitKind.Storage));

        var both = new BottleneckClassifier();
        r = Run(both, 0, 10, s => S(s, frames: Frames(83, spikesPerMin: 20), p: Pressure(diskBusy: 99, diskMs: 45)));
        Assert.Equal(LimitKind.Storage, r.Primary);
        Assert.Contains("0 C:", r.Summary);
        Assert.Equal(20, r.StutterPerMinute);
    }

    [Fact]
    public void Gpu_thermal_throttling_from_nvml_is_secondary_to_the_gpu_limit()
    {
        var thermal = new GpuThrottleInfo("NVML", Thermal: true, PowerCap: false, HardwareSlowdown: false, Idle: false, RawMask: 0x20);
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, gpu: Gpu(99, throttle: thermal)));
        Assert.Equal(LimitKind.Gpu, r.Primary);
        Assert.Contains(LimitKind.ThermalThrottling, r.Secondary);
    }

    [Fact]
    public void Power_cap_reported_as_power_limit()
    {
        var cap = new GpuThrottleInfo("NVML", Thermal: false, PowerCap: true, HardwareSlowdown: false, Idle: false, RawMask: 0x4);
        var r = Run(new BottleneckClassifier(), 0, 8, s => S(s, gpu: Gpu(99, throttle: cap)));
        Assert.True(r.Has(LimitKind.PowerLimit));
    }

    [Fact]
    public void Cpu_clock_limit_from_performance_limit_counter()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, p: Pressure(perfLimit: 30)));
        Assert.Equal(LimitKind.CpuClockLimit, r.Primary);
        Assert.Contains("garantiert nur 70 %", r.Summary);   // 30 % withheld
        // 5 % is inside the band (exit < 3, enter ≥ 10) → stays
        r = Run(c, 9, 40, s => S(s, p: Pressure(perfLimit: 5)));
        Assert.Equal(LimitKind.CpuClockLimit, r.Primary);
    }

    [Fact]
    public void Missing_sensors_are_reported_unavailable_and_never_guessed()
    {
        var c = new BottleneckClassifier();
        var s0 = new BottleneckSignals(T0, Frames(83), Cpu(), GpuTelemetry.None, SystemPressure.Empty, null, null, true);
        BottleneckReport r = null!;
        for (int s = 0; s < 20; s++) r = c.Update(s0 with { Time = T0.AddSeconds(s) });

        Assert.Equal(LimitKind.Balanced, r.Primary);
        Assert.Empty(r.Findings);
        foreach (var name in new[] { "GPU-Auslastung", "VRAM", "RAM", "Harte Seitenfehler", "Datenträger", "CPU-Leistungslimit", "GPU-Drosselgründe", "GPU-Temperatur" })
        {
            var sig = Assert.Single(r.Signals, x => x.Name == name);
            Assert.False(sig.Available);
            Assert.Null(sig.Value);
        }
        Assert.True(Assert.Single(r.Signals, x => x.Name == "Frames").Available);
        Assert.Equal(SignalLevel.Unavailable, BottleneckClassifier.Level(LimitKind.ThermalThrottling, s0));
        Assert.Equal(SignalLevel.Unavailable, BottleneckClassifier.Level(LimitKind.RamPressure, s0));
    }

    [Fact]
    public void Sensor_dropping_out_while_active_leaves_the_state_after_the_exit_dwell()
    {
        var c = new BottleneckClassifier();
        Run(c, 0, 20, s => S(s, p: Pressure(availPct: 5)));
        Assert.Equal(LimitKind.RamPressure, c.Last!.Primary);
        var r = Run(c, 21, 25, s => S(s, p: SystemPressure.Empty));
        Assert.Equal(LimitKind.RamPressure, r.Primary);         // no instant drop on a sensor gap
        r = Run(c, 26, 40, s => S(s, p: SystemPressure.Empty));
        Assert.Equal(LimitKind.Balanced, r.Primary);
    }

    [Fact]
    public void Stable_frame_rate_at_a_common_cap_is_a_frame_cap()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => S(s, frames: Frames(60.2, jitter: 0.3), cpu: Cpu(total: 30, hottest: 45), gpu: Gpu(55)));
        Assert.Equal(LimitKind.FrameCap, r.Primary);
        Assert.Contains("60", r.Summary);
    }

    [Fact]
    public void Unstable_frame_rate_near_a_cap_is_not_a_frame_cap()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 10, s => S(s, frames: Frames(60, jitter: 5), cpu: Cpu(total: 30, hottest: 45), gpu: Gpu(55)));
        Assert.NotEqual(LimitKind.FrameCap, r.Primary);
    }

    [Fact]
    public void Driver_frame_limiter_is_a_frame_cap()
    {
        var gpu = GpuTelemetry.None with { Available = true, Source = "ADLX", UtilizationPercent = 50, FrtcEnabled = true, FrtcMaxFps = 141 };
        var r = Run(new BottleneckClassifier(), 0, 8, s => S(s, frames: Frames(140, jitter: 4), gpu: gpu));
        Assert.Equal(LimitKind.FrameCap, r.Primary);
        Assert.Contains("FRTC", r.Summary);
    }

    [Fact]
    public void Without_frames_the_primary_is_unknown_but_resource_limits_are_still_listed()
    {
        var c = new BottleneckClassifier();
        var r = Run(c, 0, 8, s => new BottleneckSignals(T0.AddSeconds(s), null, Cpu(), Gpu(50), Pressure(availPct: 4), null, Dgpu, true));
        Assert.Equal(LimitKind.Unknown, r.Primary);
        Assert.True(r.Has(LimitKind.RamPressure));
        Assert.Null(r.StutterPerMinute);
    }

    [Fact]
    public void Wrong_gpu_beats_everything_immediately()
    {
        var r = new BottleneckClassifier().Update(S(0, gpu: Gpu(99), adapter: Igpu, p: Pressure(availPct: 3)));
        Assert.Equal(LimitKind.WrongGpu, r.Primary);
    }

    [Fact]
    public void Hysteresis_latch_respects_min_active_time()
    {
        var latch = new HysteresisLatch(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        Assert.False(latch.Update(SignalLevel.Above, T0));
        Assert.True(latch.Update(SignalLevel.Above, T0.AddSeconds(2)));
        Assert.True(latch.Update(SignalLevel.Below, T0.AddSeconds(3)));
        Assert.True(latch.Update(SignalLevel.Below, T0.AddSeconds(6)));   // exit dwell met, but active only 4 s
        Assert.False(latch.Update(SignalLevel.Below, T0.AddSeconds(12))); // ≥ 10 s active
    }

    // ------------------------------------------------------------------ frame spikes / NVML mask

    [Fact]
    public void Spikes_are_frames_above_twice_the_rolling_median()
    {
        var ft = Enumerable.Repeat(10.0, 200).ToArray();
        ft[50] = 40; ft[120] = 25; ft[180] = 19;   // 19 ms < 2 × 10 ms → no spike
        Assert.Equal(2, FrameStatistics.CountSpikes(ft));
        var stats = FrameStatistics.Compute(ft)!;
        Assert.Equal(2, stats.SpikeCount);
        Assert.True(stats.SpikesPerMinute > 50);    // 2 spikes in ~2 s
    }

    [Fact]
    public void Tiny_frame_time_doublings_at_very_high_fps_are_not_spikes()
    {
        var ft = Enumerable.Repeat(2.5, 400).ToArray();
        ft[100] = 6;   // 2.4× but only 3.5 ms above the median
        ft[200] = 9;   // 6.5 ms above → spike
        Assert.Equal(1, FrameStatistics.CountSpikes(ft));
    }

    [Fact]
    public void Nvml_reason_mask_maps_to_thermal_power_and_idle()
    {
        var t = NvmlSession.FromMask(0x20 | 0x4);
        Assert.True(t.Thermal);
        Assert.True(t.PowerCap);
        Assert.False(t.HardwareSlowdown);
        var hw = NvmlSession.FromMask(0x8 | 0x1);
        Assert.True(hw.HardwareSlowdown);
        Assert.True(hw.Idle);
        Assert.False(hw.Thermal);
        Assert.False(NvmlSession.FromMask(0x80).Thermal);
        Assert.True(NvmlSession.FromMask(0x80).PowerCap);
    }
}
