using System.Diagnostics;

namespace FrameCore.ViewModels;

/// <summary>
/// Minimum reading time of one onboarding page, measured on the monotonic <see cref="Stopwatch"/> clock (never the wall
/// clock, so changing the system time cannot skip or stretch it). Only time while the page is shown counts:
/// <see cref="Resume"/> when it becomes visible, <see cref="Pause"/> when the user leaves it. Once reached it stays reached.
/// No timer of its own – the owner polls <see cref="Remaining"/> while the page is visible.
/// </summary>
public sealed class OnboardingCountdown
{
    private readonly Func<long> _now;
    private readonly double _ticksPerSecond;
    private long _runningSince = -1;
    private TimeSpan _accumulated;

    /// <param name="required">Required visible time; zero = unlocked from the start.</param>
    /// <param name="timestamp">Monotonic tick source (default <see cref="Stopwatch.GetTimestamp"/>), injectable for tests.</param>
    /// <param name="ticksPerSecond">Frequency of <paramref name="timestamp"/> (default <see cref="Stopwatch.Frequency"/>).</param>
    public OnboardingCountdown(TimeSpan required, Func<long>? timestamp = null, long ticksPerSecond = 0)
    {
        Required = required < TimeSpan.Zero ? TimeSpan.Zero : required;
        _now = timestamp ?? Stopwatch.GetTimestamp;
        _ticksPerSecond = ticksPerSecond > 0 ? ticksPerSecond : timestamp is null ? Stopwatch.Frequency : TimeSpan.TicksPerSecond;
    }

    public TimeSpan Required { get; }

    public bool IsRunning => _runningSince >= 0;

    /// <summary>Visible time so far (capped at <see cref="Required"/>).</summary>
    public TimeSpan Elapsed
    {
        get
        {
            var e = _accumulated;
            if (_runningSince >= 0)
            {
                long delta = Math.Max(0, _now() - _runningSince); // a monotonic source never goes back – guard anyway
                e += TimeSpan.FromSeconds(delta / _ticksPerSecond);
            }
            return e > Required ? Required : e;
        }
    }

    public TimeSpan Remaining => Required - Elapsed;

    public bool IsComplete => Remaining <= TimeSpan.Zero;

    /// <summary>0 … 1 of the required time.</summary>
    public double Fraction => Required <= TimeSpan.Zero ? 1 : Math.Clamp(Elapsed.TotalSeconds / Required.TotalSeconds, 0, 1);

    /// <summary>Whole seconds left, rounded up (what the button shows: 10 … 1, then 0 = unlocked).</summary>
    public int RemainingSeconds => (int)Math.Ceiling(Math.Max(0, Remaining.TotalSeconds) - 1e-9);

    public void Resume()
    {
        if (_runningSince < 0 && !IsComplete) _runningSince = _now();
    }

    public void Pause()
    {
        if (_runningSince < 0) return;
        _accumulated = Elapsed;
        _runningSince = -1;
    }
}
