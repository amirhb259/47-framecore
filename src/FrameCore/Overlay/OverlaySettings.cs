using System.Globalization;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace FrameCore.Overlay;

/// <summary>Screen anchor the overlay position is measured from (3 × 3 grid).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverlayAnchor { TopLeft, TopCenter, TopRight, MiddleLeft, Center, MiddleRight, BottomLeft, BottomCenter, BottomRight }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverlayOrientation { Vertical, Horizontal }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverlayDensity { Compact, Detailed }

/// <summary>Individually selectable overlay values. The numeric values are persisted – never renumber.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverlayMetric
{
    Fps = 0,
    AverageFps = 1,
    OnePercentLow = 2,
    PointOnePercentLow = 3,
    FrameTime = 4,
    FrameTimeGraph = 5,
    CpuUsage = 6,
    GpuUsage = 7,
    CpuTemperature = 8,
    GpuTemperature = 9,
    CpuClock = 10,
    GpuClock = 11,
    RamUsage = 12,
    VramUsage = 13,
    BoostStatus = 14
}

/// <summary>
/// Everything the user can configure about the in-game overlay. Persisted per Windows user inside
/// %LOCALAPPDATA%\47FrameCore\config.json (property <c>Overlay</c>). Positions are stored as anchor + offset in
/// device-independent pixels, so the overlay keeps its place relative to a screen corner when the resolution or the DPI
/// scaling changes.
/// </summary>
public sealed class OverlaySettings
{
    public const double MinScale = 0.6, MaxScale = 2.0;
    public const double MinFontSize = 9, MaxFontSize = 22;
    public const int MinRefreshMs = 250, MaxRefreshMs = 2000;

    // ------------------------------------------------------------------ position
    /// <summary>Device name of the target monitor (e.g. <c>\\.\DISPLAY2</c>); null/empty = the monitor the game is on.</summary>
    public string? MonitorDevice { get; set; }
    public OverlayAnchor Anchor { get; set; } = OverlayAnchor.TopLeft;
    /// <summary>Distance from the anchor in DIP (positive = towards the screen centre).</summary>
    public double OffsetX { get; set; } = 16;
    public double OffsetY { get; set; } = 16;
    public bool SnapToEdges { get; set; } = true;
    public bool Locked { get; set; }

    // ------------------------------------------------------------------ look
    public double Scale { get; set; } = 1.0;
    public double FontSize { get; set; } = 12;
    /// <summary>Background opacity 0–100 %.</summary>
    public double BackgroundOpacity { get; set; } = 78;
    public string TextColor { get; set; } = "#F4F4F5";
    public string AccentColor { get; set; } = "#FF2038";
    public string BackgroundColor { get; set; } = "#09090B";
    public double BorderThickness { get; set; } = 1;
    public double CornerRadius { get; set; } = 10;
    public OverlayOrientation Orientation { get; set; } = OverlayOrientation.Vertical;
    public OverlayDensity Density { get; set; } = OverlayDensity.Detailed;

    // ------------------------------------------------------------------ content
    public List<OverlayMetric> Metrics { get; set; } = DefaultMetrics();

    // ------------------------------------------------------------------ behaviour
    /// <summary>How often the overlay redraws (it never polls hardware itself – it reads the shared measurements).</summary>
    public int RefreshIntervalMs { get; set; } = 500;
    public string ToggleHotkey { get; set; } = "Ctrl+Shift+F10";
    public string EditHotkey { get; set; } = "Ctrl+Shift+F11";
    /// <summary>
    /// Opt-in: hand the overlay text to a running RivaTuner Statistics Server (RTSS), which draws it inside the game – also
    /// in true exclusive full screen. Off by default; 47 FRAMECORE never installs or starts RTSS.
    /// </summary>
    public bool UseRtss { get; set; }

    public static List<OverlayMetric> DefaultMetrics() => new()
    {
        OverlayMetric.Fps, OverlayMetric.OnePercentLow, OverlayMetric.FrameTime, OverlayMetric.FrameTimeGraph,
        OverlayMetric.CpuUsage, OverlayMetric.GpuUsage, OverlayMetric.GpuTemperature, OverlayMetric.BoostStatus
    };

    [JsonIgnore]
    public bool HasCustomMonitor => !string.IsNullOrWhiteSpace(MonitorDevice);

    public bool Shows(OverlayMetric m) => Metrics.Contains(m);

    /// <summary>Clamps every value into its valid range and repairs invalid colours/hotkeys (after loading user JSON).</summary>
    public OverlaySettings Sanitize()
    {
        if (!Enum.IsDefined(Anchor)) Anchor = OverlayAnchor.TopLeft;
        if (!Enum.IsDefined(Orientation)) Orientation = OverlayOrientation.Vertical;
        if (!Enum.IsDefined(Density)) Density = OverlayDensity.Detailed;
        OffsetX = Finite(OffsetX, 16, -20000, 20000);
        OffsetY = Finite(OffsetY, 16, -20000, 20000);
        Scale = Finite(Scale, 1, MinScale, MaxScale);
        FontSize = Finite(FontSize, 12, MinFontSize, MaxFontSize);
        BackgroundOpacity = Finite(BackgroundOpacity, 78, 0, 100);
        BorderThickness = Finite(BorderThickness, 1, 0, 4);
        CornerRadius = Finite(CornerRadius, 10, 0, 24);
        RefreshIntervalMs = Math.Clamp(RefreshIntervalMs, MinRefreshMs, MaxRefreshMs);
        TextColor = TryParseColor(TextColor, out _) ? NormalizeColor(TextColor) : "#F4F4F5";
        AccentColor = TryParseColor(AccentColor, out _) ? NormalizeColor(AccentColor) : "#FF2038";
        BackgroundColor = TryParseColor(BackgroundColor, out _) ? NormalizeColor(BackgroundColor) : "#09090B";
        Metrics = (Metrics ?? DefaultMetrics()).Where(m => Enum.IsDefined(m)).Distinct().ToList();
        if (!HotkeyGesture.TryParse(ToggleHotkey, out _)) ToggleHotkey = "Ctrl+Shift+F10";
        if (!HotkeyGesture.TryParse(EditHotkey, out _)) EditHotkey = "Ctrl+Shift+F11";
        if (string.IsNullOrWhiteSpace(MonitorDevice)) MonitorDevice = null;
        return this;
    }

    public OverlaySettings Clone()
    {
        var c = (OverlaySettings)MemberwiseClone();
        c.Metrics = new List<OverlayMetric>(Metrics);
        return c;
    }

    private static double Finite(double v, double fallback, double min, double max) =>
        double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    /// <summary>Accepts #RGB, #RRGGBB and #AARRGGBB (alpha is ignored – opacity is a separate setting).</summary>
    public static bool TryParseColor(string? text, out Color color)
    {
        color = Colors.Transparent;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3) s = string.Concat(s.Select(ch => new string(ch, 2)));
        if (s.Length == 8) s = s[2..];
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)) return false;
        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    public static string NormalizeColor(string text) =>
        TryParseColor(text, out var c) ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : text;
}
