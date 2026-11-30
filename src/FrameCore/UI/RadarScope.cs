using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FrameCore.UI;

/// <summary>
/// Search radar shown while FRAMECORE waits for nanos world. Purely visual – it is not connected to the process detection
/// and never shows invented contacts or progress.
/// <para>Rendering: layers drawn once into a <see cref="DrawingImage"/> each and cached as a bitmap – the dish
/// (rings, ticks, cross-hair), the sweep (a fan of thin wedges whose opacity falls off to a soft tail, plus the leading
/// edge), two pulse rings and the centre. Motion is only transform/opacity animation of those cached layers (a 360° turn
/// every 3.6 s at up to 60 fps, staggered pulses), so per frame WPF composes bitmaps – no layout, no re-tessellation.</para>
/// <para>Colors follow the theme accent (theme switches redraw once). <see cref="IsRunning"/> is driven by the main window:
/// false while minimized, in the tray, while a game runs in front or with "Animationen in Windows anzeigen" off.
/// <see cref="PlayLockOn"/> is the one-shot detection animation (≤ 0.45 s, never delays the state change).</para>
/// </summary>
public sealed class RadarScope : Grid
{
    private const double Size = 260;
    private const double R = Size / 2;
    private const double TailDegrees = 100;
    private const int TailSlices = 40;
    private static readonly Duration TurnDuration = new(TimeSpan.FromSeconds(3.6));
    private static readonly Duration PulseDuration = new(TimeSpan.FromSeconds(2.8));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(RadarScope),
        new FrameworkPropertyMetadata(Brushes.Red, (d, _) => ((RadarScope)d).Redraw()));
    public static readonly DependencyProperty LineProperty = DependencyProperty.Register(nameof(Line), typeof(Brush), typeof(RadarScope),
        new FrameworkPropertyMetadata(Brushes.Gray, (d, _) => ((RadarScope)d).Redraw()));
    public static readonly DependencyProperty DishProperty = DependencyProperty.Register(nameof(Dish), typeof(Brush), typeof(RadarScope),
        new FrameworkPropertyMetadata(Brushes.Black, (d, _) => ((RadarScope)d).Redraw()));

    private readonly Image _dish = Layer(), _sweep = Layer(), _pulseA = Layer(), _pulseB = Layer(), _center = Layer(), _lock = Layer();
    private readonly RotateTransform _rotate = new(0);
    private readonly ScaleTransform _pulseScaleA = new(0.2, 0.2), _pulseScaleB = new(0.2, 0.2), _lockScale = new(1, 1);
    private bool _running;

    public RadarScope()
    {
        Width = Height = Size;
        foreach (var l in new[] { _dish, _pulseA, _pulseB, _sweep, _center, _lock }) Children.Add(l);
        _sweep.RenderTransform = _rotate;
        _pulseA.RenderTransform = _pulseScaleA;
        _pulseB.RenderTransform = _pulseScaleB;
        _lock.RenderTransform = _lockScale;
        _pulseA.Opacity = _pulseB.Opacity = _lock.Opacity = 0;
        IsHitTestVisible = false;
        Focusable = false;
        Redraw();
    }

    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Brush Line { get => (Brush)GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public Brush Dish { get => (Brush)GetValue(DishProperty); set => SetValue(DishProperty, value); }

    /// <summary>Animations run only while true (set by the main window). Resuming continues from the current angle.</summary>
    public bool IsRunning
    {
        get => _running;
        set
        {
            if (value == _running) return;
            _running = value;
            if (value) Start(); else Stop();
        }
    }

    /// <summary>One layer: a vector drawing shown as an image, cached as a bitmap; only its transform/opacity animate.</summary>
    private static Image Layer() => new()
    {
        Width = Size, Height = Size, Stretch = Stretch.None, RenderTransformOrigin = new Point(0.5, 0.5), IsHitTestVisible = false,
        CacheMode = new BitmapCache { RenderAtScale = 1, SnapsToDevicePixels = false, EnableClearType = false },
    };

    // ------------------------------------------------------------------ motion
    private void Start()
    {
        double from = _rotate.Angle % 360;
        var turn = new DoubleAnimation(from, from + 360, TurnDuration) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(turn, 60);
        _rotate.BeginAnimation(RotateTransform.AngleProperty, turn);
        StartPulse(_pulseA, _pulseScaleA, TimeSpan.Zero);
        StartPulse(_pulseB, _pulseScaleB, TimeSpan.FromSeconds(1.4));
    }

    private static void StartPulse(Image v, ScaleTransform s, TimeSpan begin)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scale = new DoubleAnimation(0.18, 1, PulseDuration) { RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin, EasingFunction = ease };
        Timeline.SetDesiredFrameRate(scale, 60);
        s.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        var fade = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = begin, Duration = PulseDuration };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0.55, KeyTime.FromPercent(0.12), new SineEase()));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), new CubicEase { EasingMode = EasingMode.EaseIn }));
        Timeline.SetDesiredFrameRate(fade, 60);
        v.BeginAnimation(OpacityProperty, fade);
    }


    private void Stop()
    {
        // freeze in place (angle kept for a seamless resume); pulses fade out of view
        double angle = _rotate.Angle;
        _rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        _rotate.Angle = angle;
        foreach (var s in new[] { _pulseScaleA, _pulseScaleB })
        {
            s.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            s.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
        _pulseA.BeginAnimation(OpacityProperty, null);
        _pulseB.BeginAnimation(OpacityProperty, null);
        _pulseA.Opacity = _pulseB.Opacity = 0;
    }

    /// <summary>Detection: a ring contracts onto the centre and fades (one-shot, runs in parallel to the panel change).</summary>
    public void PlayLockOn()
    {
        bool animate;
        try { animate = SystemParameters.ClientAreaAnimation; } catch (Exception) { animate = true; }
        if (!animate) return;
        var d = new Duration(TimeSpan.FromMilliseconds(420));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _lockScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.05, 0.12, d) { EasingFunction = ease });
        _lockScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.05, 0.12, d) { EasingFunction = ease });
        _lock.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0, d) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
    }

    // ------------------------------------------------------------------ drawing (once per theme)
    private void Redraw()
    {
        Color accent = (Accent as SolidColorBrush)?.Color ?? Colors.Red;
        Color line = (Line as SolidColorBrush)?.Color ?? Colors.Gray;
        var center = new Point(R, R);

        using (var dc = Open(_dish))
        {
            dc.DrawEllipse(Dish, null, center, R, R);
            var ring = Pen(line, 1, 0.9);
            var faint = Pen(line, 1, 0.45);
            foreach (double f in new[] { 1.0, 0.72, 0.44 }) dc.DrawEllipse(null, f == 1.0 ? ring : faint, center, R * f - 0.5, R * f - 0.5);
            dc.DrawLine(faint, new Point(R, 10), new Point(R, Size - 10));
            dc.DrawLine(faint, new Point(10, R), new Point(Size - 10, R));
            // fine ticks on the outer ring (every 10°, longer every 30°)
            for (int deg = 0; deg < 360; deg += 10)
            {
                double a = deg * Math.PI / 180, len = deg % 30 == 0 ? 7 : 3.5;
                var outer = new Point(R + Math.Sin(a) * (R - 3), R - Math.Cos(a) * (R - 3));
                var inner = new Point(R + Math.Sin(a) * (R - 3 - len), R - Math.Cos(a) * (R - 3 - len));
                dc.DrawLine(deg % 30 == 0 ? ring : faint, outer, inner);
            }
        }

        using (var dc = Open(_sweep))
        {
            // fan of thin wedges behind the leading edge (at 0° = top, turning clockwise): opacity falls off quadratically
            double step = TailDegrees / TailSlices;
            for (int i = 0; i < TailSlices; i++)
            {
                double a0 = -i * step, a1 = -(i + 1) * step - 0.35;   // slight overlap: no seams between slices
                double t = 1 - (double)i / TailSlices;
                byte alpha = (byte)Math.Round(92 * t * t);
                if (alpha == 0) continue;
                dc.DrawGeometry(Frozen(new SolidColorBrush(Color.FromArgb(alpha, accent.R, accent.G, accent.B))), null, Wedge(a1, a0, R - 3));
            }
            dc.DrawLine(Pen(accent, 1.6, 1), center, new Point(R, 3));
        }

        foreach (var (v, width) in new[] { (_pulseA, 1.6), (_pulseB, 1.1) })
            using (var dc = Open(v)) dc.DrawEllipse(null, Pen(accent, width, 0.9), center, R - 4, R - 4);

        using (var dc = Open(_center))
        {
            dc.DrawEllipse(Frozen(new SolidColorBrush(Color.FromArgb(0x38, accent.R, accent.G, accent.B))), null, center, 13, 13);
            dc.DrawEllipse(Frozen(new SolidColorBrush(accent)), null, center, 5, 5);
        }

        using (var dc = Open(_lock)) dc.DrawEllipse(null, Pen(accent, 2.2, 1), center, R - 6, R - 6);
    }

    /// <summary>Opens a fresh drawing for a layer; a transparent square fixes the bounds to the full dish (rotation
    /// and scale then pivot exactly on the centre).</summary>
    private static DrawingContext Open(Image layer)
    {
        var group = new DrawingGroup();
        var img = new DrawingImage(group);
        layer.Source = img;
        var dc = group.Open();
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Size, Size));
        return dc;
    }

    private static Geometry Wedge(double fromDeg, double toDeg, double radius)
    {
        Point P(double deg) => new(R + Math.Sin(deg * Math.PI / 180) * radius, R - Math.Cos(deg * Math.PI / 180) * radius);
        var fig = new PathFigure { StartPoint = new Point(R, R), IsClosed = true, IsFilled = true };
        fig.Segments.Add(new LineSegment(P(fromDeg), false));
        fig.Segments.Add(new ArcSegment(P(toDeg), new Size(radius, radius), 0, false, SweepDirection.Clockwise, false));
        var g = new PathGeometry(new[] { fig });
        g.Freeze();
        return g;
    }

    private static Pen Pen(Color c, double width, double opacity)
    {
        var p = new Pen(Frozen(new SolidColorBrush(Color.FromArgb((byte)(c.A * opacity), c.R, c.G, c.B))), width);
        p.Freeze();
        return p;
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }
}
