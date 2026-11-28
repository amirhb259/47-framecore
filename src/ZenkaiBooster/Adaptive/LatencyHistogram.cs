using System.Numerics;

namespace ZenkaiBooster.Adaptive;

/// <summary>
/// Allocation-free log-linear histogram for latencies in 0.1 µs units (relative error ≤ 1/64 ≈ 1.6 %).
/// Used on the kernel-event hot path (tens of thousands of samples per second): Add is O(1) without allocations,
/// quantiles are computed once per capture window. Not thread-safe (one instance per capture, one producer).
/// </summary>
public sealed class LatencyHistogram
{
    private const int SubBucketBits = 6;                   // 64 sub-buckets per power of two
    private const int SubBuckets = 1 << SubBucketBits;
    private const int LinearLimit = SubBuckets * 2;        // values < 128 (12.8 µs) are stored exactly
    private const int MaxExponent = 40;                    // 2^40 × 0.1 µs ≈ 30 h – far beyond any real latency
    private const double UnitsPerMicrosecond = 10.0;

    private readonly long[] _counts = new long[LinearLimit + (MaxExponent - SubBucketBits) * SubBuckets];

    public long Count { get; private set; }
    public double MaxMicroseconds { get; private set; }

    public void Clear()
    {
        Array.Clear(_counts);
        Count = 0;
        MaxMicroseconds = 0;
    }

    /// <summary>Adds one latency sample in microseconds. Negative/NaN values are ignored.</summary>
    public void AddMicroseconds(double us)
    {
        if (!(us >= 0) || double.IsInfinity(us)) return;
        long units = (long)(us * UnitsPerMicrosecond);
        _counts[BucketOf(units)]++;
        Count++;
        if (us > MaxMicroseconds) MaxMicroseconds = us;
    }

    /// <summary>Quantile (0..1) in microseconds, 0 when empty. Returns the midpoint of the bucket containing the quantile.</summary>
    public double QuantileMicroseconds(double q)
    {
        if (Count == 0) return 0;
        q = Math.Clamp(q, 0, 1);
        // Rank of the sample (1-based) that marks the quantile – "nearest rank" definition.
        long rank = Math.Max(1, (long)Math.Ceiling(q * Count));
        long seen = 0;
        for (int i = 0; i < _counts.Length; i++)
        {
            seen += _counts[i];
            if (seen >= rank)
            {
                var (lo, hi) = BucketRange(i);
                double mid = (lo + hi) / 2.0 / UnitsPerMicrosecond;
                return Math.Min(mid, MaxMicroseconds);
            }
        }
        return MaxMicroseconds;
    }

    internal static int BucketOf(long units)
    {
        if (units < LinearLimit) return (int)Math.Max(0, units);
        int exp = 63 - BitOperations.LeadingZeroCount((ulong)units);          // ≥ 7
        if (exp >= MaxExponent) return LinearLimit + (MaxExponent - SubBucketBits - 1) * SubBuckets + SubBuckets - 1;
        int shift = exp - SubBucketBits;                                        // ≥ 1
        int sub = (int)((units >> shift) & (SubBuckets - 1));
        return LinearLimit + (exp - SubBucketBits - 1) * SubBuckets + sub;
    }

    /// <summary>Inclusive lower / exclusive upper bound of a bucket in 0.1 µs units.</summary>
    internal static (long Lo, long Hi) BucketRange(int index)
    {
        if (index < LinearLimit) return (index, index + 1);
        int rel = index - LinearLimit;
        int exp = rel / SubBuckets + SubBucketBits + 1;
        int sub = rel % SubBuckets;
        int shift = exp - SubBucketBits;
        long lo = ((long)(SubBuckets + sub)) << shift;
        return (lo, lo + (1L << shift));
    }
}
