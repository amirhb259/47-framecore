using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FrameCore.UI;

/// <summary>
/// Live frame-time graph (newest frame on the right). Draws guide lines for common frame-rate targets, a filled
/// area + line of the frame times and marks spikes (&gt; 2× median). Re-renders only when <see cref="FrameTimes"/>
/// is replaced – the view model does that at most 4× per second.
/// </summary>
public sealed class FrameTimeGraph : FrameworkElement
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    // In priority order – lower-priority guides are dropped when their labels would collide.
    private static readonly (double Ms, string Label)[] Guides =
    {
        (1000.0 / 60, "60"), (1000.0 / 144, "144"), (1000.0 / 30, "30"), (1000.0 / 240, "240"), (1000.0 / 120, "120")
    };

    public static readonly DependencyProperty FrameTimesProperty = DependencyProperty.Register(
        nameof(FrameTimes), typeof(IReadOnlyList<double>), typeof(FrameTimeGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CapacityProperty = DependencyProperty.Register(
        nameof(Capacity), typeof(int), typeof(FrameTimeGraph),
        new FrameworkPropertyMetadata(240, FrameworkPropertyMetadataOptions.AffectsRender, null,
            (_, v) => Math.Clamp((int)v, 10, 2000)));

    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(FrameTimeGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushChanged)); // null = theme accent

    public static readonly DependencyProperty SpikeBrushProperty = DependencyProperty.Register(
        nameof(SpikeBrush), typeof(Brush), typeof(FrameTimeGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushChanged)); // null = theme warning

    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(FrameTimeGraph),
        new FrameworkPropertyMetadata("Warte auf Frame-Daten …", FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? FrameTimes
    {
        get => (IReadOnlyList<double>?)GetValue(FrameTimesProperty);
        set => SetValue(FrameTimesProperty, value);
    }
    public int Capacity { get => (int)GetValue(CapacityProperty); set => SetValue(CapacityProperty, value); }
    public Brush? LineBrush { get => (Brush?)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }
    public Brush? SpikeBrush { get => (Brush?)GetValue(SpikeBrushProperty); set => SetValue(SpikeBrushProperty, value); }
    public string EmptyText { get => (string)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }

    // Theme-mapped in BuildPens (originals are the Crimson Black values).
    private Pen GridPen = null!;
    private Pen GuidePen = null!;
    private Brush LabelBrush = null!;
    private Brush LabelBackdrop = null!;
    private Brush EmptyBrush = null!;
    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal,
        FontWeights.Normal, FontStretches.Normal);

    private Pen _linePen = null!;
    private Pen _spikePen = null!;
    private Brush _fill = null!;

    public FrameTimeGraph()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        BuildPens();
        ThemeManager.Changed += () => { BuildPens(); InvalidateVisual(); };
    }

    private static void OnBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((FrameTimeGraph)d).BuildPens();

    private static Pen FrozenPen(Color c, double thickness, bool dashed)
    {
        var p = new Pen(new SolidColorBrush(c), thickness);
        if (dashed) p.DashStyle = new DashStyle(new double[] { 3, 4 }, 0);
        p.Freeze();
        return p;
    }

    private void BuildPens()
    {
        GridPen = FrozenPen(ThemeManager.Map(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)), 1, dashed: false);
        GuidePen = FrozenPen(ThemeManager.Map(Color.FromArgb(0x30, 0xD6, 0xD6, 0xDE)), 1, dashed: true);
        LabelBrush = Palette.Themed(Color.FromArgb(0x90, 0xA1, 0xA1, 0xAA));
        // opaque: at 85 % the bright trace still showed through the guide labels ("144 FPS" looked crossed out)
        LabelBackdrop = Palette.Themed(Color.FromArgb(0xFF, 0x13, 0x13, 0x16));
        EmptyBrush = Palette.Themed(Color.FromArgb(0xB0, 0xA1, 0xA1, 0xAA));
        var line = LineBrush ?? Palette.RedHotBrush;
        _linePen = new Pen(line, 1.6) { LineJoin = PenLineJoin.Round };
        _linePen.Freeze();
        _spikePen = new Pen(SpikeBrush ?? Palette.WarnBrush, 1.4);
        _spikePen.Freeze();

        // Area fill: line color fading downwards.
        Color c = line is SolidColorBrush s ? s.Color : Palette.RedHot;
        var fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        fill.GradientStops.Add(new GradientStop(Color.FromArgb(0x48, c.R, c.G, c.B), 0));
        fill.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, c.R, c.G, c.B), 1));
        fill.Freeze();
        _fill = fill;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Transparent hit-free background so the element has extent.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        // Horizontal grid (4 bands)
        for (int i = 1; i < 4; i++)
        {
            double y = Math.Round(h * i / 4.0) + 0.5;
            dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));
        }

        var data = FrameTimes;
        if (data is null || data.Count < 2)
        {
            var ft = new FormattedText(EmptyText ?? "", De, FlowDirection.LeftToRight, LabelFace, 13, EmptyBrush, pixelsPerDip);
            dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
            return;
        }

        int cap = Capacity;
        int count = Math.Min(data.Count, cap);
        int start = data.Count - count;

        // Robust scale: based on the larger of 1.25× the 99th percentile and 1.1× median×2, at least 10 ms.
        var sorted = new double[count];
        for (int i = 0; i < count; i++)
        {
            double v = data[start + i];
            sorted[i] = double.IsFinite(v) && v > 0 ? v : 0;
        }
        Array.Sort(sorted);
        double median = sorted[count / 2];
        double p99 = sorted[Math.Clamp((int)Math.Ceiling(count * 0.99) - 1, 0, count - 1)];
        double max = sorted[count - 1];
        double scale = Math.Max(10.0, Math.Max(p99 * 1.25, median * 2.2));
        scale = NiceCeiling(scale);

        const double top = 6;
        double plotH = h - top;
        double Y(double ms) => top + plotH - Math.Min(ms, scale) / scale * plotH;
        double step = w / (cap - 1);
        double X(int i) => w - (count - 1 - i) * step;

        // Guides for common refresh targets inside the scale (skip ones whose labels would overlap)
        var usedGuideY = new List<double>(Guides.Length);
        var guideLabels = new List<(FormattedText Text, double Y)>(Guides.Length);
        foreach (var (ms, label) in Guides)
        {
            if (ms >= scale * 0.97 || ms <= scale * 0.06) continue;
            double y = Math.Round(Y(ms)) + 0.5;
            if (usedGuideY.Any(u => Math.Abs(u - y) < 20)) continue;
            usedGuideY.Add(y);
            dc.DrawLine(GuidePen, new Point(0, y), new Point(w, y));
            guideLabels.Add((new FormattedText(label + " FPS", De, FlowDirection.LeftToRight, LabelFace, 10, LabelBrush, pixelsPerDip), y));
        }

        // Scale label (top right)
        var scaleText = new FormattedText(scale.ToString("0.#", De) + " ms", De, FlowDirection.LeftToRight, LabelFace, 10,
            LabelBrush, pixelsPerDip);
        dc.DrawText(scaleText, new Point(w - scaleText.Width - 6, top));

        // Area + line
        var area = new StreamGeometry();
        var line = new StreamGeometry();
        using (var ac = area.Open())
        using (var lc = line.Open())
        {
            var first = new Point(X(0), Y(Value(data, start)));
            ac.BeginFigure(new Point(first.X, h), true, true);
            ac.LineTo(first, false, false);
            lc.BeginFigure(first, false, false);
            for (int i = 1; i < count; i++)
            {
                var pt = new Point(X(i), Y(Value(data, start + i)));
                ac.LineTo(pt, false, false);
                lc.LineTo(pt, true, true);
            }
            ac.LineTo(new Point(X(count - 1), h), false, false);
        }
        area.Freeze();
        line.Freeze();
        dc.DrawGeometry(_fill, null, area);
        dc.DrawGeometry(null, _linePen, line);

        // Spikes: frames longer than 2× median (stutter) get a red tick from the baseline.
        double spikeThreshold = Math.Max(median * 2, 4);
        for (int i = 0; i < count; i++)
        {
            double v = Value(data, start + i);
            if (v < spikeThreshold) continue;
            double x = X(i);
            dc.DrawLine(_spikePen, new Point(x, h), new Point(x, Y(v)));
        }

        // Guide labels on top of the trace, on a small backdrop so the line never runs through the text.
        foreach (var (text, gy) in guideLabels)
        {
            var box = new Rect(4, gy - text.Height / 2 - 1, text.Width + 8, text.Height + 2);
            dc.DrawRoundedRectangle(LabelBackdrop, null, box, 4, 4);
            dc.DrawText(text, new Point(8, gy - text.Height / 2));
        }

        // Max marker label
        if (max > 0)
        {
            var maxText = new FormattedText("max " + max.ToString("0.0", De) + " ms", De, FlowDirection.LeftToRight, LabelFace, 10,
                max >= spikeThreshold ? SpikeBrush : LabelBrush, pixelsPerDip);
            dc.DrawText(maxText, new Point(w - maxText.Width - 6, top + scaleText.Height + 2));
        }
    }

    private static double Value(IReadOnlyList<double> data, int i)
    {
        double v = data[i];
        return double.IsFinite(v) && v > 0 ? v : 0;
    }

    private static double NiceCeiling(double v)
    {
        double[] steps = { 10, 12.5, 15, 20, 25, 30, 40, 50, 60, 80, 100, 150, 200, 300, 500, 1000 };
        foreach (double s in steps)
            if (v <= s) return s;
        return Math.Ceiling(v / 500) * 500;
    }
}
