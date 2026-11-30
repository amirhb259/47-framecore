using System.Buffers;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Monitoring;

/// <summary>
/// Pure frame-time statistics (no state, no I/O, never throws) – used by <see cref="FrameMonitor"/> and unit tests.
/// <list type="bullet">
/// <item>FPS = frames × 1000 / covered time; average frame time = covered time / frames.</item>
/// <item>1 % / 0.1 % low = FPS of the <b>average of the slowest 1 % / 0.1 %</b> frames (at least one frame each).</item>
/// <item>Entries that are not finite or ≤ 0 are ignored. Fewer than two valid frames → null.</item>
/// </list>
/// The slowest frames are found with a bounded min-heap (O(n log k), no copy or sort of the whole input), so a
/// 15 s window at 1000 FPS costs well under a millisecond and allocates only the result.
/// </summary>
public static class FrameStatistics
{
    /// <summary>Default length of <see cref="FrameStats.RecentFrameTimesMs"/> (frame-time graph).</summary>
    public const int DefaultRecentCount = 240;

    private const int StackHeapLimit = 512;   // 4 KB of doubles on the stack, larger heaps come from the ArrayPool

    /// <summary>
    /// Statistics over <paramref name="frameTimesMs"/> (oldest first). The covered time is the sum of the frame times;
    /// <see cref="FrameStats.RecentFrameTimesMs"/> are the last <paramref name="maxRecent"/> valid entries (newest last).
    /// </summary>
    public static FrameStats? Compute(ReadOnlySpan<double> frameTimesMs, int maxRecent = DefaultRecentCount) =>
        Compute(frameTimesMs, double.NaN, frameTimesMs, maxRecent);

    /// <summary>
    /// Statistics over <paramref name="frameTimesMs"/> (oldest first).
    /// </summary>
    /// <param name="frameTimesMs">Frame times of the measurement window.</param>
    /// <param name="coveredTimeMs">
    /// Time the frames cover inside the measurement window. A frame that started before the window start contributes only
    /// its in-window part, so FPS never uses a denominator longer than the window. NaN or ≤ 0 → sum of the frame times.
    /// The lows and <see cref="FrameStats.MaxFrameTimeMs"/> always use the real (unclipped) frame times.
    /// </param>
    /// <param name="recentFrameTimesMs">Source of <see cref="FrameStats.RecentFrameTimesMs"/> (newest last); may reach further back than the window.</param>
    /// <param name="maxRecent">Maximum length of <see cref="FrameStats.RecentFrameTimesMs"/>.</param>
    public static FrameStats? Compute(ReadOnlySpan<double> frameTimesMs, double coveredTimeMs,
        ReadOnlySpan<double> recentFrameTimesMs, int maxRecent = DefaultRecentCount)
    {
        try
        {
            int n = 0, hitches = 0;
            double sum = 0, max = 0, hitchMs = 0, jitterSum = 0, prev = double.NaN;
            foreach (double v in frameTimesMs)
            {
                if (!IsValid(v)) continue;
                n++;
                sum += v;
                if (v > max) max = v;
                if (v > HitchFrameTimeMs) { hitches++; hitchMs += v; }
                if (!double.IsNaN(prev)) jitterSum += Math.Abs(v - prev);
                prev = v;
            }
            if (n < 2 || !(sum > 0)) return null;

            double covered = double.IsFinite(coveredTimeMs) && coveredTimeMs > 0 ? coveredTimeMs : sum;

            int k1 = Math.Max(1, n / 100);
            int k01 = Math.Max(1, n / 1000);
            // Nearest-rank percentiles: P_q is the k-th largest value with k = ceil(n·(1−q)).
            int k95 = Math.Max(1, (int)Math.Ceiling(n * 0.05));
            int r99 = Math.Max(1, (int)Math.Ceiling(n * 0.01));
            int r999 = Math.Max(1, (int)Math.Ceiling(n * 0.001));
            SlowestAverages(frameTimesMs, k1, k01, k95, r99, r999,
                out double slowest1, out double slowest01, out double p95, out double p99, out double p999);

            int spikes = CountSpikes(frameTimesMs);
            return new FrameStats(
                Fps: Math.Round(n * 1000.0 / covered, 1),
                AvgFrameTimeMs: Math.Round(covered / n, 2),
                OnePercentLowFps: Math.Round(ToFps(slowest1), 1),
                PointOnePercentLowFps: Math.Round(ToFps(slowest01), 1),
                MaxFrameTimeMs: Math.Round(max, 2),
                SampleCount: n,
                RecentFrameTimesMs: TakeRecent(recentFrameTimesMs, maxRecent))
            {
                SpikeCount = spikes,
                SpikesPerMinute = Math.Round(spikes * 60_000.0 / Math.Max(covered, sum), 1),
                P95FrameTimeMs = Math.Round(p95, 2),
                P99FrameTimeMs = Math.Round(p99, 2),
                P999FrameTimeMs = Math.Round(p999, 2),
                JitterMs = Math.Round(jitterSum / (n - 1), 3),
                HitchCount = hitches,
                HitchTimeMs = Math.Round(hitchMs, 1),
                TailReliable = n >= MinFramesForTail
            };
        }
        catch (Exception ex)
        {
            Log.Warn("FrameStatistics", "Frame-Statistik konnte nicht berechnet werden", ex);
            return null;
        }
    }

    /// <summary>A frame longer than this is a hitch (counted separately; the A/B/A protocol uses the hitch share).</summary>
    public const double HitchFrameTimeMs = 250;

    /// <summary>Minimum frames for a reportable 0.1 % low / P99.9: at least two frames in the 0.1 % tail.</summary>
    public const int MinFramesForTail = 2000;

    /// <summary>Block length of the rolling median used by <see cref="CountSpikes"/>.</summary>
    public const int SpikeMedianBlock = 32;
    /// <summary>A spike is longer than this multiple of the rolling median …</summary>
    public const double SpikeFactor = 2.0;
    /// <summary>… and at least this many ms above it (at 400 FPS a 2.5 → 5 ms frame is not a visible stutter).</summary>
    public const double SpikeMinExcessMs = 4.0;

    /// <summary>
    /// Stutter spikes: frames longer than <see cref="SpikeFactor"/> × the rolling median and at least
    /// <see cref="SpikeMinExcessMs"/> above it. The rolling median is the median of the block of
    /// <see cref="SpikeMedianBlock"/> consecutive valid frames the frame belongs to (a final block shorter than 8 frames
    /// uses the previous block's median). O(n log 32), no heap allocation. Invalid entries are ignored.
    /// </summary>
    public static int CountSpikes(ReadOnlySpan<double> frameTimesMs)
    {
        Span<double> block = stackalloc double[SpikeMedianBlock];
        Span<double> sorted = stackalloc double[SpikeMedianBlock];
        int spikes = 0, len = 0;
        double prevMedian = 0;
        int i = 0;
        while (true)
        {
            // fill the next block with valid frames
            len = 0;
            while (i < frameTimesMs.Length && len < SpikeMedianBlock)
            {
                double v = frameTimesMs[i++];
                if (IsValid(v)) block[len++] = v;
            }
            if (len == 0) break;

            double median;
            if (len < 8 && prevMedian > 0)
            {
                median = prevMedian;
            }
            else
            {
                var s = sorted[..len];
                block[..len].CopyTo(s);
                s.Sort();
                median = (len & 1) == 1 ? s[len / 2] : (s[len / 2 - 1] + s[len / 2]) / 2;
            }
            for (int k = 0; k < len; k++)
            {
                double v = block[k];
                if (v > SpikeFactor * median && v - median >= SpikeMinExcessMs) spikes++;
            }
            prevMedian = median;
            if (len < SpikeMedianBlock) break;
        }
        return spikes;
    }

    private static bool IsValid(double v) => v > 0 && double.IsFinite(v);

    private static double ToFps(double frameTimeMs) => frameTimeMs > 0 ? 1000.0 / frameTimeMs : 0;

    /// <summary>
    /// Average of the k1 and of the k01 (≤ k1) largest valid values, plus the r95-th / r99-th / r999-th largest value
    /// (nearest-rank percentiles). One bounded min-heap of the max(k1, r95) largest values.
    /// </summary>
    private static void SlowestAverages(ReadOnlySpan<double> values, int k1, int k01, int r95, int r99, int r999,
        out double avgK1, out double avgK01, out double p95, out double p99, out double p999)
    {
        int cap = Math.Max(k1, Math.Max(r95, Math.Max(r99, r999)));
        double[]? rented = null;
        Span<double> heap = cap <= StackHeapLimit
            ? stackalloc double[cap]
            : (rented = ArrayPool<double>.Shared.Rent(cap)).AsSpan(0, cap);
        try
        {
            // min-heap holding the k1 largest values seen so far
            int size = 0;
            foreach (double v in values)
            {
                if (!IsValid(v)) continue;
                if (size < cap)
                {
                    int i = size++;
                    heap[i] = v;
                    while (i > 0)
                    {
                        int parent = (i - 1) >> 1;
                        if (heap[parent] <= heap[i]) break;
                        (heap[parent], heap[i]) = (heap[i], heap[parent]);
                        i = parent;
                    }
                }
                else if (v > heap[0])
                {
                    heap[0] = v;
                    int i = 0;
                    while (true)
                    {
                        int l = 2 * i + 1, r = l + 1, smallest = i;
                        if (l < size && heap[l] < heap[smallest]) smallest = l;
                        if (r < size && heap[r] < heap[smallest]) smallest = r;
                        if (smallest == i) break;
                        (heap[smallest], heap[i]) = (heap[i], heap[smallest]);
                        i = smallest;
                    }
                }
            }

            var top = heap[..size];
            top.Sort(); // ascending → the slowest frames are at the end
            int m1 = Math.Min(k1, size);
            double s1 = 0;
            for (int i = size - m1; i < size; i++) s1 += top[i];
            int m = Math.Min(k01, size);
            double s01 = 0;
            for (int i = size - m; i < size; i++) s01 += top[i];
            avgK1 = m1 > 0 ? s1 / m1 : 0;
            avgK01 = m > 0 ? s01 / m : 0;
            p95 = size > 0 ? top[size - Math.Min(r95, size)] : 0;
            p99 = size > 0 ? top[size - Math.Min(r99, size)] : 0;
            p999 = size > 0 ? top[size - Math.Min(r999, size)] : 0;
        }
        finally
        {
            if (rented != null) ArrayPool<double>.Shared.Return(rented);
        }
    }

    private static double[] TakeRecent(ReadOnlySpan<double> source, int maxRecent)
    {
        if (maxRecent <= 0 || source.IsEmpty) return Array.Empty<double>();
        int count = 0, start = source.Length;
        while (start > 0 && count < maxRecent)
        {
            if (IsValid(source[--start])) count++;
        }
        var result = new double[count];
        int j = 0;
        for (int i = start; i < source.Length && j < count; i++)
            if (IsValid(source[i])) result[j++] = source[i];
        return result;
    }
}
