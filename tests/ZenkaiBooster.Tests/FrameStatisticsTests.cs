using ZenkaiBooster.Monitoring;

namespace ZenkaiBooster.Tests;

public class FrameStatisticsTests
{
    [Fact]
    public void Constant_frame_times_give_identical_average_and_lows()
    {
        var times = Enumerable.Repeat(10.0, 1000).ToArray();
        var s = FrameStatistics.Compute(times);

        Assert.NotNull(s);
        Assert.Equal(100.0, s.Fps, 1);
        Assert.Equal(10.0, s.AvgFrameTimeMs, 2);
        Assert.Equal(100.0, s.OnePercentLowFps, 1);
        Assert.Equal(100.0, s.PointOnePercentLowFps, 1);
        Assert.Equal(10.0, s.MaxFrameTimeMs, 2);
        Assert.Equal(1000, s.SampleCount);
    }

    [Fact]
    public void Lows_are_the_average_of_the_slowest_frames()
    {
        // 990 frames à 10 ms + 10 frames à 50 ms (the slowest 1 %), one of them 100 ms (the slowest 0.1 %).
        var times = Enumerable.Repeat(10.0, 990).Concat(Enumerable.Repeat(50.0, 9)).Append(100.0).ToArray();
        new Random(47).Shuffle(times);
        var s = FrameStatistics.Compute(times)!;

        double sum = 990 * 10.0 + 9 * 50.0 + 100.0;
        Assert.Equal(Math.Round(1000 * 1000.0 / sum, 1), s.Fps, 1);
        Assert.Equal(Math.Round(1000.0 / ((9 * 50.0 + 100.0) / 10), 1), s.OnePercentLowFps, 1);   // avg 55 ms → 18.2 FPS
        Assert.Equal(10.0, s.PointOnePercentLowFps, 1);                                          // 100 ms → 10 FPS
        Assert.Equal(100.0, s.MaxFrameTimeMs, 2);
    }

    [Fact]
    public void Invalid_entries_are_ignored_and_too_few_frames_give_null()
    {
        Assert.Null(FrameStatistics.Compute(Array.Empty<double>()));
        Assert.Null(FrameStatistics.Compute(new[] { 16.6 }));
        Assert.Null(FrameStatistics.Compute(new[] { double.NaN, -1, 0, double.PositiveInfinity, 16.6 }));

        var s = FrameStatistics.Compute(new[] { 20.0, double.NaN, 20.0, -5, 0 });
        Assert.NotNull(s);
        Assert.Equal(2, s.SampleCount);
        Assert.Equal(50.0, s.Fps, 1);
    }

    [Fact]
    public void Recent_frame_times_are_capped_and_newest_last()
    {
        var times = Enumerable.Range(1, 500).Select(i => (double)i).ToArray();
        var s = FrameStatistics.Compute(times, maxRecent: 240)!;
        Assert.Equal(240, s.RecentFrameTimesMs.Count);
        Assert.Equal(261.0, s.RecentFrameTimesMs[0]);
        Assert.Equal(500.0, s.RecentFrameTimesMs[^1]);
    }

    [Fact]
    public void Covered_time_overrides_the_fps_denominator_but_not_the_lows()
    {
        var times = Enumerable.Repeat(10.0, 100).ToArray();
        // 100 frames inside a 500 ms in-window span (e.g. first frame started before the window).
        var s = FrameStatistics.Compute(times, 500.0, times)!;
        Assert.Equal(200.0, s.Fps, 1);
        Assert.Equal(100.0, s.OnePercentLowFps, 1);
    }
}
