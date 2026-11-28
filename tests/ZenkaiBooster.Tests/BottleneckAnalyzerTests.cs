using ZenkaiBooster.Core;
using ZenkaiBooster.Monitoring;

namespace ZenkaiBooster.Tests;

public class BottleneckAnalyzerTests
{
    private static FrameStats Frames(double fps) =>
        new(fps, 1000 / fps, fps * 0.8, fps * 0.7, 1000 / fps * 2, 600, Array.Empty<double>());

    private static CpuTelemetry Cpu(double total = 30, double game = 20, double hottestThread = 40, double background = 10) =>
        new(total, game, hottestThread, 1234, background, Array.Empty<double>(), null);

    private static GpuTelemetry Gpu(double util, bool frtc = false, int? cap = null) =>
        GpuTelemetry.None with { Available = true, Source = "ADLX", UtilizationPercent = util, FrtcEnabled = frtc, FrtcMaxFps = cap };

    private static readonly GpuAdapter Dgpu = new("AMD Radeon RX 9070 XT", 1, 0x1002, 0x7550, 16UL << 30, false);
    private static readonly GpuAdapter Igpu = new("AMD Radeon(TM) Graphics", 2, 0x1002, 0x164E, 512UL << 20, true);

    [Fact]
    public void Integrated_gpu_is_critical_and_beats_everything()
    {
        var (v, text) = BottleneckAnalyzer.Analyze(Frames(20), Cpu(total: 99), Gpu(99), Igpu);
        Assert.Equal(Bottleneck.WrongGpu, v);
        Assert.Contains("iGPU", text);
    }

    [Fact]
    public void No_frames_is_unknown()
    {
        Assert.Equal(Bottleneck.Unknown, BottleneckAnalyzer.Analyze(null, Cpu(), Gpu(50), Dgpu).Verdict);
    }

    [Fact]
    public void Driver_frame_cap_reached()
    {
        Assert.Equal(Bottleneck.FrameCapped, BottleneckAnalyzer.Analyze(Frames(59), Cpu(), Gpu(40, frtc: true, cap: 60), Dgpu).Verdict);
    }

    [Fact]
    public void Saturated_gpu_is_gpu_bound()
    {
        Assert.Equal(Bottleneck.GpuBound, BottleneckAnalyzer.Analyze(Frames(90), Cpu(hottestThread: 95), Gpu(97), Dgpu).Verdict);
    }

    [Fact]
    public void Saturated_game_thread_with_idle_gpu_is_game_thread_bound()
    {
        Assert.Equal(Bottleneck.CpuGameThreadBound,
            BottleneckAnalyzer.Analyze(Frames(40), Cpu(hottestThread: 92), Gpu(55), Dgpu).Verdict);
    }

    [Fact]
    public void Saturated_cpu_is_cpu_bound()
    {
        Assert.Equal(Bottleneck.CpuBound,
            BottleneckAnalyzer.Analyze(Frames(60), Cpu(total: 95, game: 70, hottestThread: 60, background: 25), Gpu(85), Dgpu).Verdict);
    }

    [Fact]
    public void Background_load_with_idle_gpu()
    {
        Assert.Equal(Bottleneck.BackgroundLoad,
            BottleneckAnalyzer.Analyze(Frames(60), Cpu(total: 45, game: 25, hottestThread: 50, background: 20), Gpu(60), Dgpu).Verdict);
    }

    [Fact]
    public void Nothing_saturated_is_balanced()
    {
        Assert.Equal(Bottleneck.Balanced, BottleneckAnalyzer.Analyze(Frames(144), Cpu(), Gpu(85), Dgpu).Verdict);
    }
}
