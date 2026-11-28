using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZenkaiBooster.UI;

/// <summary>
/// Ambient black/red "aurora" background: slowly drifting soft crimson glows plus a static vignette, computed per pixel
/// into a small OPAQUE bitmap (1/6 resolution per axis, bilinear-upscaled – the glows are pure soft falloffs with radii of
/// 300–470 px, so the low resolution is invisible).
/// <para>
/// Why not XAML ellipses with RadialGradientBrushes? Animated, fade-to-transparent gradients left unpainted (alpha 0)
/// seams along low-alpha contours in WPF's composition on this system. An opaque bitmap cannot produce such seams.
/// </para>
/// <para>
/// Cost: per frame ≈ 26 k pixels × 4 glows with a squared-distance lookup table (no sqrt / pow in the loop); the vignette
/// is pre-computed per size and baked in, so the window needs no extra full-size translucent layer.
/// </para>
/// Frames are driven by the shared <see cref="AmbientClock"/> (≤ 12 fps) and only while <see cref="IsRunning"/> is true
/// and the element is loaded and visible.
/// </summary>
public sealed class AuroraBackground : FrameworkElement
{
    public static readonly DependencyProperty IsRunningProperty = DependencyProperty.Register(
        nameof(IsRunning), typeof(bool), typeof(AuroraBackground),
        new PropertyMetadata(false, (d, _) => ((AuroraBackground)d).UpdateSubscription()));

    public bool IsRunning { get => (bool)GetValue(IsRunningProperty); set => SetValue(IsRunningProperty, value); }

    private const int Downscale = 6;
    private const int LutSize = 1024;

    /// <summary>Base colour (#07070A). Blending happens in sRGB space – exactly like WPF's own alpha blending.</summary>
    private static (float R, float G, float B) BaseColor = Themed(0x09, 0x09, 0x0B);

    /// <summary>
    /// One drifting glow (window-relative anchor). Motion is a sine-eased auto-reversing drift:
    /// offset(t) = amp · (1 − cos(π·t / duration)) / 2.
    /// </summary>
    private sealed class Blob
    {
        public Blob(Func<double, double, Point> center, double radius, (float R, float G, float B) color,
            (double Offset, double Alpha)[] stops, double ampX, double durX, double ampY, double durY)
        {
            Center = center;
            Radius = radius;
            Color = color;
            AmpX = ampX;
            DurX = durX;
            AmpY = ampY;
            DurY = durY;
            // alpha as a function of the squared normalized distance → no sqrt per pixel
            Lut = new float[LutSize + 1];
            for (int i = 0; i <= LutSize; i++) Lut[i] = (float)Sample(stops, Math.Sqrt(i / (double)LutSize));
        }

        public Func<double, double, Point> Center { get; }
        public double Radius { get; }
        public (float R, float G, float B) Color { get; }
        public double AmpX { get; }
        public double DurX { get; }
        public double AmpY { get; }
        public double DurY { get; }
        public float[] Lut { get; }
    }

    private static Blob[] Blobs = BuildBlobs();

    /// <summary>Theme change: base and glow colors are mapped into the current theme (originals = Crimson Black).</summary>
    private static void RebuildForTheme()
    {
        BaseColor = Themed(0x09, 0x09, 0x0B);
        Blobs = BuildBlobs();
    }

    private static (float R, float G, float B) Themed(byte r, byte g, byte b)
    {
        var c = ThemeManager.Map(Color.FromRgb(r, g, b));
        return Srgb(c.R, c.G, c.B);
    }

    private static Blob[] BuildBlobs() => new Blob[]
    {
        // deep crimson, top-left (main light source)
        new((w, h) => new Point(110, 30), 470, Themed(0x8C, 0x0E, 0x1E),
            new[] { (0.0, 0x5C / 255.0), (0.5, 0x1C / 255.0), (1.0, 0.0) }, 160, 23, 100, 17),
        // primary red, bottom-right – faint
        new((w, h) => new Point(w - 90, h - 40), 440, Themed(0xFF, 0x20, 0x38),
            new[] { (0.0, 0x22 / 255.0), (0.5, 0x09 / 255.0), (1.0, 0.0) }, -170, 27, -90, 19),
        // dark red, top-right
        new((w, h) => new Point(w - 340, 20), 300, Themed(0x5A, 0x00, 0x0A),
            new[] { (0.0, 0x34 / 255.0), (1.0, 0.0) }, -130, 21, 120, 25),
        // crimson, bottom-left
        new((w, h) => new Point(400, h + 90), 360, Themed(0x8C, 0x0E, 0x1E),
            new[] { (0.0, 0x2C / 255.0), (1.0, 0.0) }, 120, 29, -80, 22),
    };

    private readonly Action<double> _tick;
    private WriteableBitmap? _bitmap;
    private byte[] _pixels = Array.Empty<byte>();
    private float[] _vignette = Array.Empty<float>();
    private bool _subscribed;
    private double _time;

    public AuroraBackground()
    {
        ThemeManager.Changed += () => { RebuildForTheme(); if (_bitmap != null) DrawFrame(); InvalidateVisual(); };
        _tick = OnTick;
        IsHitTestVisible = false;
        Focusable = false;
        Loaded += (_, _) => UpdateSubscription();
        Unloaded += (_, _) => UpdateSubscription();
        IsVisibleChanged += (_, _) => UpdateSubscription();
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        EnsureBitmap();
        DrawFrame();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_bitmap is null) EnsureBitmap();
        if (_bitmap is null) return;
        dc.DrawImage(_bitmap, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    private void EnsureBitmap()
    {
        if (ActualWidth < 1 || ActualHeight < 1) return;
        int bw = Math.Max(2, (int)Math.Ceiling(ActualWidth / Downscale));
        int bh = Math.Max(2, (int)Math.Ceiling(ActualHeight / Downscale));
        if (_bitmap is not null && _bitmap.PixelWidth == bw && _bitmap.PixelHeight == bh) return;
        _bitmap = new WriteableBitmap(bw, bh, 96, 96, PixelFormats.Bgr32, null);
        _pixels = new byte[bw * bh * 4];
        _vignette = BuildVignette(bw, bh);
    }

    /// <summary>
    /// Static vignette (towards the base colour): elliptical, centre (0.5, 0.42), radii (0.78, 0.82) of the element size,
    /// transparent up to half the radius, 72 % at the edge – the former XAML vignette, now baked into the bitmap.
    /// </summary>
    private static float[] BuildVignette(int bw, int bh)
    {
        var v = new float[bw * bh];
        for (int y = 0; y < bh; y++)
        {
            double ny = ((y + 0.5) / bh - 0.42) / 0.82;
            for (int x = 0; x < bw; x++)
            {
                double nx = ((x + 0.5) / bw - 0.5) / 0.78;
                double e = Math.Sqrt(nx * nx + ny * ny);
                double k = Math.Clamp((e - 0.5) / 0.5, 0, 1);
                v[y * bw + x] = (float)(0.72 * k);
            }
        }
        return v;
    }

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
        _time += dt;
        DrawFrame();
    }

    private void DrawFrame()
    {
        var bmp = _bitmap;
        if (bmp is null) return;
        int bw = bmp.PixelWidth, bh = bmp.PixelHeight;
        double w = ActualWidth, h = ActualHeight;
        float sx = (float)(w / bw), sy = (float)(h / bh);

        // Blob geometry for this frame (device-independent pixels).
        Span<float> cx = stackalloc float[Blobs.Length];
        Span<float> cy = stackalloc float[Blobs.Length];
        Span<float> lutScale = stackalloc float[Blobs.Length];   // d² → LUT index
        Span<float> r2 = stackalloc float[Blobs.Length];
        for (int i = 0; i < Blobs.Length; i++)
        {
            var b = Blobs[i];
            var c = b.Center(w, h);
            cx[i] = (float)(c.X + b.AmpX * (1 - Math.Cos(Math.PI * _time / b.DurX)) / 2);
            cy[i] = (float)(c.Y + b.AmpY * (1 - Math.Cos(Math.PI * _time / b.DurY)) / 2);
            r2[i] = (float)(b.Radius * b.Radius);
            lutScale[i] = LutSize / r2[i];
        }

        var px = _pixels;
        var vig = _vignette;
        float baseR = BaseColor.R, baseG = BaseColor.G, baseB = BaseColor.B;
        for (int y = 0; y < bh; y++)
        {
            float fy = (y + 0.5f) * sy;
            int row = y * bw;
            float ditherRow = ((y & 1) * 2 - 1) * 0.125f;
            for (int x = 0; x < bw; x++)
            {
                float fx = (x + 0.5f) * sx;
                float r = baseR, g = baseG, bl = baseB;
                for (int i = 0; i < Blobs.Length; i++)
                {
                    float dx = fx - cx[i], dy = fy - cy[i];
                    float d2 = dx * dx + dy * dy;
                    if (d2 >= r2[i]) continue;
                    float a = Blobs[i].Lut[(int)(d2 * lutScale[i])];
                    var col = Blobs[i].Color;
                    // "over" blend (sRGB space, like WPF)
                    r += (col.R - r) * a;
                    g += (col.G - g) * a;
                    bl += (col.B - bl) * a;
                }
                float v = vig[row + x];
                r += (baseR - r) * v;
                g += (baseG - g) * v;
                bl += (baseB - bl) * v;

                // ordered dither (±0.5 LSB) hides 8-bit banding in the very dark gradients
                float dither = (((x & 1) ^ (y & 1)) * 2 - 1) * 0.25f + ditherRow;
                int o = (row + x) * 4;
                px[o] = ToByte(bl, dither);
                px[o + 1] = ToByte(g, dither);
                px[o + 2] = ToByte(r, dither);
                px[o + 3] = 255;
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, bw, bh), px, bw * 4, 0);
    }

    private static double Sample((double Offset, double Alpha)[] stops, double t)
    {
        for (int i = 1; i < stops.Length; i++)
        {
            if (t <= stops[i].Offset)
            {
                var (o0, a0) = stops[i - 1];
                var (o1, a1) = stops[i];
                double k = (t - o0) / (o1 - o0);
                k = k * k * (3 - 2 * k); // smoothstep: softer falloff than a linear gradient
                return a0 + (a1 - a0) * k;
            }
        }
        return stops[^1].Alpha;
    }

    private static (float R, float G, float B) Srgb(byte r, byte g, byte b) => (r / 255f, g / 255f, b / 255f);

    private static byte ToByte(float v, float dither)
    {
        int i = (int)(v * 255f + 0.5f + dither);
        return (byte)(i < 0 ? 0 : i > 255 ? 255 : i);
    }
}
