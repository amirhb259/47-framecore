using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FrameCore.Overlay;

/// <summary>
/// The overlay's content – used by the in-game overlay window and by the live preview in the editor, so both always look
/// identical. The element tree is rebuilt only when the settings change; a data refresh only replaces texts whose
/// rounded value actually changed, so steady values cause no layout or allocation work.
/// </summary>
public sealed class OverlayView : Border
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private static readonly FontFamily ValueFont = new("Segoe UI Variable Display, Segoe UI");
    private static readonly FontFamily LabelFont = new("Segoe UI Variable Text, Segoe UI");
    private const string Dash = "—";

    private sealed class Row
    {
        public OverlayMetric Metric;
        public TextBlock Value = null!;
        public TextBlock? Unit;
        public string LastText = "";
    }

    private OverlaySettings _settings = new();
    private OverlayData _data = OverlayData.Empty;
    private readonly List<Row> _rows = new();
    private TextBlock? _fpsValue, _fpsAvg, _status, _tag;
    private Ellipse? _dot;
    private FrameTimeSparkline? _graph;
    private Border? _editOutline;
    private Brush _text = Brushes.White, _dim = Brushes.Gray, _accent = Brushes.Red, _ok = Brushes.LimeGreen, _warn = Brushes.Orange;
    private bool _editMode;

    public OverlayView()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale); // layered window: no ClearType
        System.Windows.Documents.Typography.SetNumeralAlignment(this, FontNumeralAlignment.Tabular);
        Rebuild();
    }

    public OverlaySettings Settings => _settings;

    public void ApplySettings(OverlaySettings settings)
    {
        _settings = settings.Clone();
        Rebuild();
        Render(_data, force: true);
    }

    public bool EditMode
    {
        get => _editMode;
        set
        {
            _editMode = value;
            if (_editOutline is not null) _editOutline.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Cursor = value && !_settings.Locked ? System.Windows.Input.Cursors.SizeAll : null;
        }
    }

    public void Update(OverlayData data) => Render(data ?? OverlayData.Empty, force: false);

    // ------------------------------------------------------------------ build
    private void Rebuild()
    {
        var s = _settings;
        _rows.Clear();
        _fpsValue = _fpsAvg = _status = _tag = null;
        _dot = null;
        _graph = null;

        OverlaySettings.TryParseColor(s.TextColor, out var textC);
        OverlaySettings.TryParseColor(s.AccentColor, out var accentC);
        OverlaySettings.TryParseColor(s.BackgroundColor, out var bgC);
        _text = Frozen(textC);
        _dim = Frozen(Color.FromArgb(0xA6, textC.R, textC.G, textC.B));
        _accent = Frozen(accentC);
        _ok = Frozen(Color.FromRgb(0x34, 0xD3, 0x99));
        _warn = Frozen(Color.FromRgb(0xF5, 0xB0, 0x2E));

        Background = Frozen(Color.FromArgb((byte)Math.Round(s.BackgroundOpacity / 100.0 * 255), bgC.R, bgC.G, bgC.B));
        BorderBrush = Frozen(Color.FromArgb(0xB4, accentC.R, accentC.G, accentC.B));
        BorderThickness = new Thickness(s.BorderThickness);
        CornerRadius = new CornerRadius(s.CornerRadius);
        bool compact = s.Density == OverlayDensity.Compact;
        double fs = s.FontSize;
        Padding = compact ? new Thickness(fs * 0.7, fs * 0.45, fs * 0.8, fs * 0.5) : new Thickness(fs, fs * 0.65, fs * 1.1, fs * 0.75);
        LayoutTransform = Math.Abs(s.Scale - 1) < 0.001 ? Transform.Identity : new ScaleTransform(s.Scale, s.Scale);

        var host = new Grid();
        var content = s.Orientation == OverlayOrientation.Horizontal ? BuildHorizontal(compact, fs) : BuildVertical(compact, fs);
        host.Children.Add(content);
        _editOutline = DashedOutline(s);
        _editOutline.Visibility = _editMode ? Visibility.Visible : Visibility.Collapsed;
        host.Children.Add(_editOutline);
        Child = host;
    }

    private Border DashedOutline(OverlaySettings s)
    {
        var rect = new Rectangle
        {
            Stroke = _accent,
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            RadiusX = Math.Max(0, s.CornerRadius - 3),
            RadiusY = Math.Max(0, s.CornerRadius - 3),
            IsHitTestVisible = false
        };
        return new Border
        {
            Child = rect,
            Margin = new Thickness(-Padding.Left + 3, -Padding.Top + 3, -Padding.Right + 3, -Padding.Bottom + 3),
            IsHitTestVisible = false
        };
    }

    private FrameworkElement BuildHeader(bool compact, double fs)
    {
        var header = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, compact ? 2 : fs * 0.3) };
        _dot = new Ellipse { Width = fs * 0.5, Height = fs * 0.5, Fill = _ok, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_dot, Dock.Right);
        header.Children.Add(_dot);
        if (!compact)
        {
            var brand = new TextBlock { FontFamily = ValueFont, FontWeight = FontWeights.SemiBold, FontSize = fs * 0.78,
                VerticalAlignment = VerticalAlignment.Center };
            brand.Inlines.Add(new System.Windows.Documents.Run("47 ") { Foreground = _dim });
            brand.Inlines.Add(new System.Windows.Documents.Run("FRAMECORE") { Foreground = _accent });
            DockPanel.SetDock(brand, Dock.Left);
            header.Children.Add(brand);
        }
        _tag = new TextBlock { FontFamily = LabelFont, FontSize = fs * 0.7, Foreground = _warn, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(fs * 0.5, 0, fs * 0.5, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        DockPanel.SetDock(_tag, Dock.Right);
        header.Children.Add(_tag);
        return header;
    }

    private FrameworkElement BuildVertical(bool compact, double fs)
    {
        var s = _settings;
        var stack = new StackPanel();
        stack.Children.Add(BuildHeader(compact, fs));

        if (s.Shows(OverlayMetric.Fps))
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            _fpsValue = new TextBlock { FontFamily = ValueFont, FontWeight = FontWeights.SemiBold, FontSize = fs * (compact ? 2.0 : 2.5),
                Foreground = _text, Text = Dash, MinWidth = fs * (compact ? 2.4 : 3.1) };
            line.Children.Add(_fpsValue);
            line.Children.Add(new TextBlock { Text = "FPS", FontFamily = LabelFont, FontSize = fs * 0.85, Foreground = _dim,
                VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(fs * 0.35, 0, 0, fs * 0.45) });
            if (s.Shows(OverlayMetric.AverageFps))
            {
                _fpsAvg = new TextBlock { FontFamily = ValueFont, FontSize = fs * 0.85, Foreground = _dim, Text = "Ø " + Dash,
                    VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(fs * 0.8, 0, 0, fs * 0.45) };
                line.Children.Add(_fpsAvg);
            }
            stack.Children.Add(line);
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var m in OrderedRows())
        {
            if (m == OverlayMetric.FrameTimeGraph)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _graph = new FrameTimeSparkline(_accent, _dim) { Height = fs * (compact ? 2.2 : 2.9), Margin = new Thickness(0, fs * 0.35, 0, fs * 0.2) };
                Grid.SetRow(_graph, grid.RowDefinitions.Count - 1);
                Grid.SetColumnSpan(_graph, 2);
                grid.Children.Add(_graph);
                continue;
            }
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int r = grid.RowDefinitions.Count - 1;
            var label = new TextBlock { Text = Label(m, compact), FontFamily = LabelFont, FontSize = fs * 0.88, Foreground = _dim,
                Margin = new Thickness(0, fs * 0.08, fs * 1.0, fs * 0.08), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, r);
            grid.Children.Add(label);
            var row = new Row { Metric = m };
            var cell = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            row.Value = new TextBlock { FontFamily = ValueFont, FontWeight = FontWeights.SemiBold, FontSize = fs, Foreground = _text,
                Text = Dash, TextAlignment = TextAlignment.Right, MinWidth = fs * MinChars(m) * 0.6 };
            cell.Children.Add(row.Value);
            string unit = Unit(m);
            if (unit.Length > 0)
            {
                row.Unit = new TextBlock { Text = unit, FontFamily = LabelFont, FontSize = fs * 0.8, Foreground = _dim,
                    Margin = new Thickness(fs * 0.3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom, MinWidth = fs * 1.6 };
                cell.Children.Add(row.Unit);
            }
            Grid.SetRow(cell, r);
            Grid.SetColumn(cell, 1);
            grid.Children.Add(cell);
            _rows.Add(row);
        }
        if (grid.RowDefinitions.Count > 0) stack.Children.Add(grid);

        if (!compact)
        {
            _status = new TextBlock { FontFamily = LabelFont, FontSize = fs * 0.72, Foreground = _dim, TextWrapping = TextWrapping.Wrap,
                MaxWidth = fs * 16, Margin = new Thickness(0, fs * 0.3, 0, 0), Visibility = Visibility.Collapsed };
            stack.Children.Add(_status);
        }
        return stack;
    }

    private FrameworkElement BuildHorizontal(bool compact, double fs)
    {
        var s = _settings;
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        _dot = new Ellipse { Width = fs * 0.5, Height = fs * 0.5, Fill = _ok, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, fs * 0.7, 0) };
        line.Children.Add(_dot);
        _tag = new TextBlock { FontFamily = LabelFont, FontSize = fs * 0.7, Foreground = _warn, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, fs * 0.7, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        line.Children.Add(_tag);

        if (s.Shows(OverlayMetric.Fps))
        {
            _fpsValue = new TextBlock { FontFamily = ValueFont, FontWeight = FontWeights.SemiBold, FontSize = fs * 1.5, Foreground = _text,
                Text = Dash, MinWidth = fs * 1.9, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            line.Children.Add(_fpsValue);
            line.Children.Add(new TextBlock { Text = "FPS", FontFamily = LabelFont, FontSize = fs * 0.8, Foreground = _dim,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(fs * 0.3, 0, fs * 0.9, 0) });
            if (s.Shows(OverlayMetric.AverageFps))
            {
                _fpsAvg = new TextBlock { FontFamily = ValueFont, FontSize = fs * 0.85, Foreground = _dim, Text = "Ø " + Dash,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, fs * 0.9, 0) };
                line.Children.Add(_fpsAvg);
            }
        }
        foreach (var m in OrderedRows())
        {
            if (m == OverlayMetric.FrameTimeGraph)
            {
                _graph = new FrameTimeSparkline(_accent, _dim) { Width = fs * 7, Height = fs * 1.6, Margin = new Thickness(0, 0, fs * 0.9, 0),
                    VerticalAlignment = VerticalAlignment.Center };
                line.Children.Add(_graph);
                continue;
            }
            line.Children.Add(new TextBlock { Text = Label(m, true), FontFamily = LabelFont, FontSize = fs * 0.8, Foreground = _dim,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, fs * 0.3, 0) });
            var row = new Row { Metric = m };
            row.Value = new TextBlock { FontFamily = ValueFont, FontWeight = FontWeights.SemiBold, FontSize = fs, Foreground = _text,
                Text = Dash, MinWidth = fs * MinChars(m) * 0.6, VerticalAlignment = VerticalAlignment.Center };
            line.Children.Add(row.Value);
            string unit = Unit(m);
            row.Unit = new TextBlock { Text = unit, FontFamily = LabelFont, FontSize = fs * 0.75, Foreground = _dim,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(fs * 0.2, 0, fs * 0.9, 0) };
            line.Children.Add(row.Unit);
            _rows.Add(row);
        }
        if (!compact)
        {
            _status = new TextBlock { FontFamily = LabelFont, FontSize = fs * 0.72, Foreground = _dim, VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed };
            line.Children.Add(_status);
        }
        return line;
    }

    private IEnumerable<OverlayMetric> OrderedRows() => RowOrder.Where(_settings.Shows);

    /// <summary>Fixed, readable order of the value rows; FPS and Ø FPS live in the headline.</summary>
    internal static readonly OverlayMetric[] RowOrder =
    {
        OverlayMetric.OnePercentLow, OverlayMetric.PointOnePercentLow, OverlayMetric.FrameTime, OverlayMetric.FrameTimeGraph,
        OverlayMetric.CpuUsage, OverlayMetric.GpuUsage, OverlayMetric.CpuTemperature, OverlayMetric.GpuTemperature,
        OverlayMetric.CpuClock, OverlayMetric.GpuClock, OverlayMetric.RamUsage, OverlayMetric.VramUsage, OverlayMetric.BoostStatus
    };

    /// <summary>Headline metrics first, then the value rows – the order every overlay output uses.</summary>
    internal static IEnumerable<OverlayMetric> Order(OverlaySettings s) =>
        new[] { OverlayMetric.Fps, OverlayMetric.AverageFps }.Concat(RowOrder).Where(s.Shows);

    public static string Label(OverlayMetric m, bool compact) => m switch
    {
        OverlayMetric.Fps => "FPS",
        OverlayMetric.AverageFps => compact ? "Ø" : "Ø FPS",
        OverlayMetric.OnePercentLow => compact ? "1 %" : "1 % Low",
        OverlayMetric.PointOnePercentLow => compact ? "0,1 %" : "0,1 % Low",
        OverlayMetric.FrameTime => compact ? "FT" : "Frametime",
        OverlayMetric.FrameTimeGraph => "Frametime-Diagramm",
        OverlayMetric.CpuUsage => "CPU",
        OverlayMetric.GpuUsage => "GPU",
        OverlayMetric.CpuTemperature => compact ? "CPU" : "CPU-Temp.",
        OverlayMetric.GpuTemperature => compact ? "GPU" : "GPU-Temp.",
        OverlayMetric.CpuClock => compact ? "CPU" : "CPU-Takt",
        OverlayMetric.GpuClock => compact ? "GPU" : "GPU-Takt",
        OverlayMetric.RamUsage => "RAM",
        OverlayMetric.VramUsage => "VRAM",
        OverlayMetric.BoostStatus => "Boost",
        _ => m.ToString()
    };

    internal static string Unit(OverlayMetric m) => m switch
    {
        OverlayMetric.OnePercentLow or OverlayMetric.PointOnePercentLow => "FPS",
        OverlayMetric.FrameTime => "ms",
        OverlayMetric.CpuUsage or OverlayMetric.GpuUsage => "%",
        OverlayMetric.CpuTemperature or OverlayMetric.GpuTemperature => "°C",
        OverlayMetric.CpuClock or OverlayMetric.GpuClock => "MHz",
        OverlayMetric.RamUsage or OverlayMetric.VramUsage => "GB",
        _ => ""
    };

    private static int MinChars(OverlayMetric m) => m switch
    {
        OverlayMetric.RamUsage or OverlayMetric.VramUsage => 9,
        OverlayMetric.CpuClock or OverlayMetric.GpuClock => 5,
        OverlayMetric.FrameTime => 5,
        OverlayMetric.BoostStatus => 4,
        _ => 3
    };

    // ------------------------------------------------------------------ data
    private void Render(OverlayData d, bool force)
    {
        _data = d;
        var valueBrush = d.IsStale ? _dim : _text;

        if (_fpsValue is not null)
        {
            SetText(_fpsValue, Fmt(d.Fps, "F0"), force);
            _fpsValue.Foreground = valueBrush;
        }
        if (_fpsAvg is not null) SetText(_fpsAvg, "Ø " + Fmt(d.AverageFps, "F0"), force);

        foreach (var r in _rows)
        {
            string text = r.Metric switch
            {
                OverlayMetric.OnePercentLow => Fmt(d.OnePercentLow, "F0"),
                OverlayMetric.PointOnePercentLow => Fmt(d.PointOnePercentLow, "F0"),
                OverlayMetric.FrameTime => Fmt(d.FrameTimeMs, "F2"),
                OverlayMetric.CpuUsage => Fmt(d.CpuPercent, "F0"),
                OverlayMetric.GpuUsage => Fmt(d.GpuPercent, "F0"),
                OverlayMetric.CpuTemperature => Fmt(d.CpuTemperatureC, "F0"),
                OverlayMetric.GpuTemperature => Fmt(d.GpuTemperatureC, "F0"),
                OverlayMetric.CpuClock => Fmt(d.CpuClockMhz, "N0"),
                OverlayMetric.GpuClock => Fmt(d.GpuClockMhz, "N0"),
                OverlayMetric.RamUsage => Pair(d.RamUsedGb, d.RamTotalGb),
                OverlayMetric.VramUsage => Pair(d.VramUsedGb, d.VramTotalGb),
                OverlayMetric.BoostStatus => d.BoostActive ? "aktiv" : "aus",
                _ => Dash
            };
            if (force || text != r.LastText)
            {
                r.LastText = text;
                r.Value.Text = text;
            }
            r.Value.Foreground = r.Metric == OverlayMetric.BoostStatus ? (d.BoostActive ? _accent : _dim) : valueBrush;
        }

        _graph?.SetData(d.FrameTimes, d.IsStale);

        if (_dot is not null)
            _dot.Fill = d.IsSample ? _warn : d.IsStale || d.Fps is null ? _warn : _ok;
        if (_tag is not null)
        {
            string tag = d.IsSample ? "BEISPIELWERTE" : d.IsStale ? "VERALTET" : "";
            _tag.Text = tag;
            _tag.Visibility = tag.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        if (_status is not null)
        {
            string status = d.FrameGeneration == true ? "Frame Generation aktiv – FPS enthält generierte Frames" : "";
            _status.Text = status;
            _status.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private static void SetText(TextBlock tb, string text, bool force)
    {
        if (force || !string.Equals(tb.Text, text, StringComparison.Ordinal)) tb.Text = text;
    }

    private static string Fmt(double? v, string format) => v is double d && double.IsFinite(d) ? d.ToString(format, De) : Dash;

    private static string Pair(double? used, double? total) => used is double u && double.IsFinite(u)
        ? total is double t && t > 0 ? u.ToString("F1", De) + " / " + t.ToString("F1", De) : u.ToString("F1", De)
        : Dash;

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

/// <summary>Minimal frametime line (newest right). Redraws only when new data arrives.</summary>
public sealed class FrameTimeSparkline : FrameworkElement
{
    private readonly Pen _line, _guide;
    private readonly Brush _fill;
    private IReadOnlyList<double> _frames = Array.Empty<double>();
    private bool _stale;

    public FrameTimeSparkline(Brush accent, Brush dim)
    {
        var accentColor = accent is SolidColorBrush sb ? sb.Color : Colors.Red;
        _line = new Pen(accent, 1.2) { LineJoin = PenLineJoin.Round };
        _line.Freeze();
        _guide = new Pen(dim, 0.6) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };
        _guide.Freeze();
        var fill = new LinearGradientBrush(Color.FromArgb(0x50, accentColor.R, accentColor.G, accentColor.B),
            Color.FromArgb(0x00, accentColor.R, accentColor.G, accentColor.B), 90);
        fill.Freeze();
        _fill = fill;
        IsHitTestVisible = false;
    }

    public void SetData(IReadOnlyList<double> frames, bool stale)
    {
        if (ReferenceEquals(frames, _frames) && stale == _stale) return;
        _frames = frames ?? Array.Empty<double>();
        _stale = stale;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 120 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 30 : availableSize.Height);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;
        dc.DrawLine(_guide, new Point(0, h - 0.5), new Point(w, h - 0.5));
        var f = _frames;
        int n = f.Count;
        if (n < 2) return;

        // Scale to the 99th-percentile-ish maximum so a single spike does not flatten the line (spikes are clipped).
        double max = 0, sum = 0;
        for (int i = 0; i < n; i++) { double v = f[i]; if (double.IsFinite(v)) { sum += v; if (v > max) max = v; } }
        double avg = sum / n;
        double top = Math.Max(avg * 2.2, Math.Min(max, avg * 4));
        if (!(top > 0)) return;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (int i = 0; i < n; i++)
            {
                double v = double.IsFinite(f[i]) ? Math.Min(f[i], top) : avg;
                var p = new Point(w * i / (n - 1), h - 1 - (h - 2) * v / top);
                if (i == 0) ctx.BeginFigure(p, false, false);
                else ctx.LineTo(p, true, true);
            }
        }
        geo.Freeze();
        dc.PushOpacity(_stale ? 0.4 : 1.0);
        dc.DrawGeometry(null, _line, geo);
        dc.Pop();
    }
}
