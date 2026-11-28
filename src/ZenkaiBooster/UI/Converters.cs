using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.UI;

/// <summary>
/// Shared frozen brushes used by converters and code-behind. The fields are the original (Crimson Black) colors; every
/// property returns them mapped into the current theme (<see cref="ThemeManager.Map"/>), cached until the theme changes.
/// </summary>
internal static class Palette
{
    private static readonly Color OBg = Color.FromRgb(0x09, 0x09, 0x0B);
    private static readonly Color ORed = Color.FromRgb(0xFF, 0x20, 0x38);
    private static readonly Color ORedHot = Color.FromRgb(0xFF, 0x4D, 0x61);
    private static readonly Color OCrimson = Color.FromRgb(0x8C, 0x0E, 0x1E);
    private static readonly Color OOk = Color.FromRgb(0x2B, 0xD6, 0x7B);
    private static readonly Color OWarn = Color.FromRgb(0xFF, 0xB0, 0x20);
    private static readonly Color ONeutral = Color.FromRgb(0xD6, 0xD6, 0xDE);
    private static readonly Color OText = Color.FromRgb(0xF4, 0xF4, 0xF5);
    private static readonly Color OTextDim = Color.FromRgb(0xA1, 0xA1, 0xAA);
    private static readonly Color OMute = Color.FromRgb(0x83, 0x83, 0x8D);

    private static readonly Dictionary<Color, SolidColorBrush> Cache = new();

    static Palette() => ThemeManager.Changed += () => { lock (Cache) Cache.Clear(); };

    public static Color Bg => ThemeManager.Map(OBg);
    public static Color Red => ThemeManager.Map(ORed);
    public static Color RedHot => ThemeManager.Map(ORedHot);
    public static Color Crimson => ThemeManager.Map(OCrimson);
    public static Color Ok => ThemeManager.Map(OOk);
    public static Color Warn => ThemeManager.Map(OWarn);
    public static Color Neutral => ThemeManager.Map(ONeutral);
    public static Color Text => ThemeManager.Map(OText);
    public static Color TextDim => ThemeManager.Map(OTextDim);
    public static Color Mute => ThemeManager.Map(OMute);

    public static SolidColorBrush RedBrush => Themed(ORed);
    public static SolidColorBrush RedHotBrush => Themed(ORedHot);
    public static SolidColorBrush OkBrush => Themed(OOk);
    public static SolidColorBrush WarnBrush => Themed(OWarn);
    public static SolidColorBrush NeutralBrush => Themed(ONeutral);
    public static SolidColorBrush TextBrush => Themed(OText);
    public static SolidColorBrush TextDimBrush => Themed(OTextDim);
    public static SolidColorBrush MuteBrush => Themed(OMute);

    /// <summary>Frozen brush of an original color mapped into the current theme (cached per theme).</summary>
    public static SolidColorBrush Themed(Color original)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(original, out var b)) Cache[original] = b = Frozen(ThemeManager.Map(original));
            return b;
        }
    }

    public static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

/// <summary>bool → Visibility (Collapsed when false). Set <see cref="Invert"/> to flip.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool v = value is bool b && b;
        if (Invert) v = !v;
        return v ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool visible = value is Visibility vis && vis == Visibility.Visible;
        return Invert ? !visible : visible;
    }
}

/// <summary>null / empty string / empty collection → Collapsed, otherwise Visible (<see cref="Invert"/> flips).</summary>
public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool empty = value switch
        {
            null => true,
            string s => string.IsNullOrWhiteSpace(s),
            System.Collections.ICollection c => c.Count == 0,
            _ => false
        };
        if (Invert) empty = !empty;
        return empty ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// True when the value's name (enum → <c>ToString()</c>) is one of the comma-separated names in the converter parameter.
/// Matching by name keeps the views independent of where an enum is declared.
/// </summary>
public sealed class EnumMatchConverter : IValueConverter
{
    public static bool Matches(object? value, object? parameter)
    {
        if (value is null || parameter is not string names) return false;
        string name = value.ToString() ?? "";
        foreach (var part in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (string.Equals(part, name, StringComparison.Ordinal)) return true;
        return false;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Matches(value, parameter);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Visible when the value's name is in the comma-separated parameter (<see cref="Invert"/> flips).</summary>
public sealed class EnumMatchToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool match = EnumMatchConverter.Matches(value, parameter);
        if (Invert) match = !match;
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class SeverityToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        FindingSeverity.Critical => Palette.RedHotBrush,
        FindingSeverity.Warning => Palette.WarnBrush,
        FindingSeverity.Info => Palette.TextDimBrush,
        FindingSeverity.Ok => Palette.OkBrush,
        _ => Palette.MuteBrush
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class SeverityToLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        FindingSeverity.Critical => "KRITISCH",
        FindingSeverity.Warning => "WARNUNG",
        FindingSeverity.Info => "INFO",
        FindingSeverity.Ok => "OK",
        _ => ""
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BottleneckToBrushConverter : IValueConverter
{
    public static SolidColorBrush Brush(Bottleneck b) => b switch
    {
        Bottleneck.WrongGpu => Palette.RedHotBrush,
        Bottleneck.CpuGameThreadBound => Palette.RedBrush,
        Bottleneck.CpuBound => Palette.RedBrush,
        Bottleneck.BackgroundLoad => Palette.WarnBrush,
        Bottleneck.FrameCapped => Palette.WarnBrush,
        Bottleneck.GpuBound => Palette.OkBrush,
        Bottleneck.Balanced => Palette.OkBrush,
        _ => Palette.MuteBrush
    };

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Bottleneck b ? Brush(b) : Palette.MuteBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class BottleneckToTitleConverter : IValueConverter
{
    public static string Title(Bottleneck b) => b switch
    {
        Bottleneck.WrongGpu => "FALSCHE GPU",
        Bottleneck.CpuGameThreadBound => "GAME-THREAD-LIMIT",
        Bottleneck.CpuBound => "CPU-LIMIT",
        Bottleneck.BackgroundLoad => "HINTERGRUNDLAST",
        Bottleneck.FrameCapped => "FPS-LIMIT AKTIV",
        Bottleneck.GpuBound => "GPU-LIMIT (OPTIMAL)",
        Bottleneck.Balanced => "AUSGEWOGEN",
        _ => "ANALYSE LÄUFT"
    };

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Bottleneck b ? Title(b) : Title(Bottleneck.Unknown);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Percentage 0..100 → scale factor 0..1 (for bars drawn with a ScaleTransform – no layout pass).</summary>
public sealed class PercentToScaleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double v = value switch
        {
            double d => d,
            float f => f,
            int i => i,
            _ => 0
        };
        if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
        return Math.Clamp(v / 100.0, 0.0, 1.0);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Load percentage → color: neutral (relaxed) → amber (busy) → red (saturated).</summary>
public sealed class LoadToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double v = value is double d && double.IsFinite(d) ? d : 0;
        if (v >= 90) return Palette.RedHotBrush;
        if (v >= 70) return Palette.WarnBrush;
        return Palette.NeutralBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class ExperimentOutcomeToBrushConverter : IValueConverter
{
    public static SolidColorBrush Brush(ExperimentOutcome o) => o switch
    {
        ExperimentOutcome.Running => Palette.RedHotBrush,
        ExperimentOutcome.Kept => Palette.OkBrush,
        ExperimentOutcome.Reverted => Palette.TextDimBrush,
        ExperimentOutcome.Inconclusive => Palette.WarnBrush,
        ExperimentOutcome.Failed => Palette.RedHotBrush,
        _ => Palette.MuteBrush
    };

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ExperimentOutcome o ? Brush(o) : Palette.MuteBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class ExperimentOutcomeToLabelConverter : IValueConverter
{
    public static string Label(ExperimentOutcome o) => o switch
    {
        ExperimentOutcome.Running => "LÄUFT",
        ExperimentOutcome.Kept => "BEHALTEN",
        ExperimentOutcome.Reverted => "ZURÜCKGESETZT",
        ExperimentOutcome.Inconclusive => "OHNE BEFUND",
        ExperimentOutcome.Failed => "FEHLER",
        ExperimentOutcome.Skipped => "ÜBERSPRUNGEN",
        _ => ""
    };

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ExperimentOutcome o ? Label(o) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Signed number (e.g. Δ %) → green when positive, red when negative, muted when null/zero.</summary>
public sealed class SignToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double? v = value switch
        {
            double d when double.IsFinite(d) => d,
            float f when float.IsFinite(f) => f,
            int i => i,
            _ => null
        };
        if (v is null || Math.Abs(v.Value) < 0.05) return Palette.TextDimBrush;
        return v.Value > 0 ? Palette.OkBrush : Palette.RedHotBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>"2.1.0" or "v2.1.0" → "v2.1.0"; null/empty → "".</summary>
public sealed class VersionLabelConverter : IValueConverter
{
    public static string Format(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "";
        string v = version.Trim();
        return v.StartsWith('v') || v.StartsWith('V') ? "v" + v[1..] : "v" + v;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Format(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>"Active" when the value's name matches the parameter, otherwise null (drives Tag-based style triggers).</summary>
public sealed class MatchToActiveTagConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        EnumMatchConverter.Matches(value, parameter) ? "Active" : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Hex colour string ("#RRGGBB") → frozen brush (transparent when invalid).</summary>
public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        ZenkaiBooster.Overlay.OverlaySettings.TryParseColor(value as string, out var c) ? Palette.Frozen(c) : Brushes.Transparent;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Multi-binding: true when all values are equal (e.g. active settings section == button parameter).</summary>
public sealed class EqualsMultiConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Length >= 2 && values.Skip(1).All(v => Equals(v?.ToString(), values[0]?.ToString()));

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
