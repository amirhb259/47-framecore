using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZenkaiBooster.UI;

/// <summary>
/// Very lightweight ambient "ember" field: ≤ 40 slowly rising, softly twinkling glow dots.
/// <para>
/// Each ember is a retained <see cref="DrawingVisual"/> holding one pre-rendered, frozen sprite (glow + core). A frame only
/// moves the visuals' <see cref="TranslateTransform"/>s; a visual's content is re-drawn only when its twinkle level changes.
/// That keeps the per-frame work on both the UI and the render thread to a few property updates – no geometry, gradient or
/// drawing content has to be rebuilt.
/// </para>
/// Frames are driven by the shared <see cref="AmbientClock"/> (≤ 12 fps, same frame as the aurora) and only while
/// <see cref="IsRunning"/> is true AND the element is loaded and visible – the owner pauses it while the window is
/// minimized or the game is in front, so the booster never competes with the game for frames.
/// </summary>
public sealed class ParticleField : FrameworkElement
{
    public const int MaxParticles = 40;
    private const int AlphaBuckets = 8;
    private const int SpriteSize = 32;
    private const double GlowFactor = 5.0;   // glow radius = core radius × 5

    public static readonly DependencyProperty IsRunningProperty = DependencyProperty.Register(
        nameof(IsRunning), typeof(bool), typeof(ParticleField),
        new PropertyMetadata(false, (d, _) => ((ParticleField)d).UpdateSubscription()));

    public static readonly DependencyProperty ParticleCountProperty = DependencyProperty.Register(
        nameof(ParticleCount), typeof(int), typeof(ParticleField),
        new PropertyMetadata(28, (d, _) => ((ParticleField)d).Reseed(), (_, v) => Math.Clamp((int)v, 0, MaxParticles)));

    public static readonly DependencyProperty ParticleColorProperty = DependencyProperty.Register(
        nameof(ParticleColor), typeof(Color), typeof(ParticleField),
        new PropertyMetadata(Color.FromRgb(0xFF, 0x20, 0x38), (d, _) => ((ParticleField)d).BuildResources()));

    public static readonly DependencyProperty AccentColorProperty = DependencyProperty.Register(
        nameof(AccentColor), typeof(Color), typeof(ParticleField),
        new PropertyMetadata(Color.FromRgb(0xFF, 0xD6, 0xD0), (d, _) => ((ParticleField)d).BuildResources()));

    public bool IsRunning { get => (bool)GetValue(IsRunningProperty); set => SetValue(IsRunningProperty, value); }
    public int ParticleCount { get => (int)GetValue(ParticleCountProperty); set => SetValue(ParticleCountProperty, value); }
    public Color ParticleColor { get => (Color)GetValue(ParticleColorProperty); set => SetValue(ParticleColorProperty, value); }
    public Color AccentColor { get => (Color)GetValue(AccentColorProperty); set => SetValue(AccentColorProperty, value); }

    private sealed class Ember
    {
        public double X, Y, Vx, Vy, Radius, Phase, PhaseSpeed;
        public bool Accent;
        public int Bucket = -1;
        public readonly DrawingVisual Visual = new();
        public readonly TranslateTransform Shift = new();
    }

    private readonly VisualCollection _children;
    private readonly Random _rng = new();
    private readonly Action<double> _tick;
    private Ember[] _embers = Array.Empty<Ember>();
    private Size _seededFor = Size.Empty;
    private bool _subscribed;

    private readonly ImageSource[] _sprites = new ImageSource[AlphaBuckets];
    private readonly ImageSource[] _accentSprites = new ImageSource[AlphaBuckets];

    public ParticleField()
    {
        // Particle colors follow the theme accent (originals: #FF2038 / #FFD6D0) – now and on every change.
        if (ThemeManager.Current.Id != ThemeManager.DefaultId)
        {
            ParticleColor = ThemeManager.Map(Color.FromRgb(0xFF, 0x20, 0x38));
            AccentColor = ThemeManager.Map(Color.FromRgb(0xFF, 0xD6, 0xD0));
        }
        ThemeManager.Changed += () =>
        {
            ParticleColor = ThemeManager.Map(Color.FromRgb(0xFF, 0x20, 0x38));
            AccentColor = ThemeManager.Map(Color.FromRgb(0xFF, 0xD6, 0xD0));
        };
        _children = new VisualCollection(this);
        _tick = OnTick;
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        SnapsToDevicePixels = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        BuildResources();
        Loaded += (_, _) => UpdateSubscription();
        Unloaded += (_, _) => UpdateSubscription();
        IsVisibleChanged += (_, _) => UpdateSubscription();
    }

    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_seededFor.IsEmpty || _embers.Length == 0)
        {
            Reseed();
            return;
        }
        // Keep the composition stable on resize: rescale positions instead of reseeding.
        double sx = _seededFor.Width > 0 ? sizeInfo.NewSize.Width / _seededFor.Width : 1;
        double sy = _seededFor.Height > 0 ? sizeInfo.NewSize.Height / _seededFor.Height : 1;
        foreach (var e in _embers)
        {
            e.X *= sx;
            e.Y *= sy;
        }
        _seededFor = sizeInfo.NewSize;
        Render();
    }

    private void Reseed()
    {
        _children.Clear();
        double w = ActualWidth, h = ActualHeight;
        int count = ParticleCount;
        if (w <= 1 || h <= 1)
        {
            _embers = Array.Empty<Ember>();
            _seededFor = Size.Empty;
            return;
        }
        _embers = new Ember[count];
        for (int i = 0; i < count; i++)
        {
            double angle = _rng.NextDouble() * Math.PI * 2;
            double speed = 3 + _rng.NextDouble() * 9;            // px per second – deliberately slow (12 fps clock)
            var e = new Ember
            {
                X = _rng.NextDouble() * w,
                Y = _rng.NextDouble() * h,
                Vx = Math.Cos(angle) * speed,
                Vy = Math.Sin(angle) * speed - 4,                // upward drift ("rising embers")
                Radius = 0.8 + _rng.NextDouble() * 1.5,
                Phase = _rng.NextDouble() * Math.PI * 2,
                PhaseSpeed = 0.3 + _rng.NextDouble() * 0.9,
                Accent = _rng.NextDouble() < 0.12
            };
            e.Visual.Transform = e.Shift;
            _embers[i] = e;
            _children.Add(e.Visual);
        }
        _seededFor = new Size(w, h);
        Render();
    }

    private void BuildResources()
    {
        Color pc = ParticleColor, ac = AccentColor;
        for (int b = 0; b < AlphaBuckets; b++)
        {
            double a = (b + 1) / (double)AlphaBuckets;               // 0.125 … 1
            _sprites[b] = BuildSprite(pc, pc, a, coreAlpha: 0.24 + a * 0.66);
            _accentSprites[b] = BuildSprite(pc, ac, a, coreAlpha: 0.16 + a * 0.6);
        }
        foreach (var e in _embers) e.Bucket = -1;   // force a content refresh with the new sprites
        Render();
    }

    /// <summary>
    /// Premultiplied BGRA sprite: soft glow (alpha a·0.31 → a·0.09 at 35 % → 0) in <paramref name="glow"/> plus an
    /// anti-aliased core (radius = 1/<see cref="GlowFactor"/> of the sprite) in <paramref name="core"/>.
    /// </summary>
    private static BitmapSource BuildSprite(Color glow, Color core, double a, double coreAlpha)
    {
        const int n = SpriteSize;
        var px = new byte[n * n * 4];
        double c = (n - 1) / 2.0, coreR = 1.0 / GlowFactor;
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                double dx = (x - c) / (n / 2.0), dy = (y - c) / (n / 2.0);
                double r = Math.Sqrt(dx * dx + dy * dy);
                double ga = r >= 1 ? 0
                    : r <= 0.35 ? Lerp(a * 0.31, a * 0.094, r / 0.35)
                    : Lerp(a * 0.094, 0, (r - 0.35) / 0.65);
                double ca = coreAlpha * Math.Clamp((coreR - r) * (n / 2.0) + 0.5, 0, 1);   // 1-px AA edge

                // core over glow, premultiplied
                double outA = ca + ga * (1 - ca);
                double outR = core.R / 255.0 * ca + glow.R / 255.0 * ga * (1 - ca);
                double outG = core.G / 255.0 * ca + glow.G / 255.0 * ga * (1 - ca);
                double outB = core.B / 255.0 * ca + glow.B / 255.0 * ga * (1 - ca);
                int o = (y * n + x) * 4;
                px[o] = (byte)Math.Round(Math.Clamp(outB, 0, 1) * 255);
                px[o + 1] = (byte)Math.Round(Math.Clamp(outG, 0, 1) * 255);
                px[o + 2] = (byte)Math.Round(Math.Clamp(outR, 0, 1) * 255);
                px[o + 3] = (byte)Math.Round(Math.Clamp(outA, 0, 1) * 255);
            }
        }
        var bmp = BitmapSource.Create(n, n, 96, 96, PixelFormats.Pbgra32, null, px, n * 4);
        bmp.Freeze();
        return bmp;
    }

    private static double Lerp(double from, double to, double t) => from + (to - from) * Math.Clamp(t, 0, 1);

    private void UpdateSubscription()
    {
        bool shouldRun = IsRunning && IsLoaded && IsVisible;
        if (shouldRun == _subscribed) return;
        if (shouldRun) AmbientClock.Subscribe(_tick);
        else AmbientClock.Unsubscribe(_tick);
        _subscribed = shouldRun;
    }

    private void OnTick(double dt)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 1 || h <= 1) return;
        const double margin = 20;
        foreach (var e in _embers)
        {
            e.X += e.Vx * dt;
            e.Y += e.Vy * dt;
            e.Phase += e.PhaseSpeed * dt;
            if (e.Phase > Math.PI * 2) e.Phase -= Math.PI * 2;
            if (e.X < -margin) e.X = w + margin;
            else if (e.X > w + margin) e.X = -margin;
            if (e.Y < -margin) e.Y = h + margin;
            else if (e.Y > h + margin) e.Y = -margin;
        }
        Render();
    }

    private void Render()
    {
        foreach (var e in _embers)
        {
            double twinkle = 0.55 + 0.45 * Math.Sin(e.Phase);
            int bucket = Math.Clamp((int)(twinkle * AlphaBuckets), 0, AlphaBuckets - 1);
            if (bucket != e.Bucket)
            {
                e.Bucket = bucket;
                double glowR = e.Radius * GlowFactor;
                using var dc = e.Visual.RenderOpen();
                // drawn around the origin; the transform places it
                dc.DrawImage(e.Accent ? _accentSprites[bucket] : _sprites[bucket], new Rect(-glowR, -glowR, glowR * 2, glowR * 2));
            }
            e.Shift.X = e.X;
            e.Shift.Y = e.Y;
        }
    }
}
