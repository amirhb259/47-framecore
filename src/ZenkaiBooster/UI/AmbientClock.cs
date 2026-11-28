using System.Diagnostics;
using System.Windows.Threading;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.UI;

/// <summary>
/// One shared low-rate clock (≤ 12 fps) for all ambient background layers (aurora bitmap + particles).
/// <para>
/// Why not <c>CompositionTarget.Rendering</c>? A Rendering subscription keeps WPF's render loop running at the monitor
/// refresh rate (60–240 callbacks per second) even when every frame is skipped. A single dispatcher timer wakes the UI
/// thread only ~11× per second, and because all layers advance in the same dispatcher operation they invalidate the
/// same composition frame instead of two interleaved ones. The timer only exists while at least one layer is running.
/// </para>
/// UI-thread only.
/// </summary>
internal static class AmbientClock
{
    public const int FramesPerSecond = 12;

    private static readonly List<Action<double>> Subscribers = new();
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    private static DispatcherTimer? _timer;
    private static double _lastSeconds;

    public static void Subscribe(Action<double> onTick)
    {
        ArgumentNullException.ThrowIfNull(onTick);
        if (Subscribers.Contains(onTick)) return;
        Subscribers.Add(onTick);
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(1000.0 / FramesPerSecond)
            };
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled)
        {
            _lastSeconds = Watch.Elapsed.TotalSeconds;
            _timer.Start();
        }
    }

    public static void Unsubscribe(Action<double> onTick)
    {
        Subscribers.Remove(onTick);
        if (Subscribers.Count == 0) _timer?.Stop();
    }

    private static void OnTick(object? sender, EventArgs e)
    {
        double now = Watch.Elapsed.TotalSeconds;
        // After a stall (debugger, suspended UI thread) continue smoothly instead of jumping.
        double dt = Math.Clamp(now - _lastSeconds, 0, 0.25);
        _lastSeconds = now;

        var snapshot = Subscribers.ToArray();
        foreach (var s in snapshot)
        {
            try { s(dt); }
            catch (Exception ex)
            {
                Log.Warn("UI", "Hintergrundanimation fehlgeschlagen – wird angehalten.", ex);
                Subscribers.Remove(s);
            }
        }
        if (Subscribers.Count == 0) _timer?.Stop();
    }
}
