using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.UI;

/// <summary>One selectable theme. Colors are the targets the original (Crimson Black) palette is mapped onto.</summary>
/// <param name="Accent">Primary accent (buttons, live values, focus).</param>
/// <param name="AccentHot">Brighter accent (hover, live dot).</param>
/// <param name="NeutralHue">Hue (°) the dark neutrals are tinted with.</param>
/// <param name="NeutralSat">Saturation of that tint (0 = pure grey).</param>
/// <param name="Light">Light theme: lightness of neutrals is inverted, white overlays become dark overlays.</param>
/// <param name="Glow">Factor for glow effects (0 = none). Kept low everywhere – no exaggerated glows.</param>
public sealed record ThemeDefinition(string Id, string Name, string Description, Color Accent, Color AccentHot,
    double NeutralHue, double NeutralSat, bool Light, double Glow);

/// <summary>
/// Runtime theme engine. Every themed color in the XAML is a DynamicResource (Theme.xaml brushes, Literals.xaml for
/// formerly inline values), so a theme switch only replaces resource values: all windows, templates, triggers and dialogs
/// update at once, without restart. The original Crimson Black values are snapshotted at start-up and every theme is a
/// deterministic transform of them (<see cref="Map"/>):
/// <list type="bullet">
/// <item>reds (the accent family) take the theme accent's hue/saturation, keeping their relative lightness;</item>
/// <item>neutrals (backgrounds, surfaces, strokes, text, white overlays) take the theme's neutral tint; light themes invert
/// their lightness, so white-on-dark overlays become dark-on-light;</item>
/// <item>semantic colors (OK green, warning yellow, chart colors) keep their hue, slightly darkened on light themes.</item>
/// </list>
/// Custom-drawn controls (frametime graph, background, particles) subscribe to <see cref="Changed"/>.
/// </summary>
public static class ThemeManager
{
    public const string DefaultId = "crimson";
    public const string CustomId = "custom";
    public const string DefaultCustomAccent = "#FF2038";

    private static readonly Color OriginalAccent = Color.FromRgb(0xFF, 0x20, 0x38);

    public static IReadOnlyList<ThemeDefinition> Themes { get; } = new[]
    {
        new ThemeDefinition("crimson", "Crimson Black", "Schwarz und Rot – das Original",
            Color.FromRgb(0xFF, 0x20, 0x38), Color.FromRgb(0xFF, 0x4D, 0x61), 240, 0.06, false, 0.6),
        new ThemeDefinition("midnight", "Midnight Blue", "Dunkelblau mit Cyan",
            Color.FromRgb(0x22, 0xD3, 0xEE), Color.FromRgb(0x67, 0xE8, 0xF9), 222, 0.32, false, 0.5),
        new ThemeDefinition("obsidian", "Obsidian", "Minimalistisches Schwarz und Grau",
            Color.FromRgb(0xD4, 0xD4, 0xD8), Color.FromRgb(0xF4, 0xF4, 0xF5), 240, 0.0, false, 0.0),
        new ThemeDefinition("purple", "Royal Purple", "Dunkelviolett",
            Color.FromRgb(0xA8, 0x55, 0xF7), Color.FromRgb(0xC0, 0x84, 0xFC), 265, 0.25, false, 0.5),
        new ThemeDefinition("gold", "Elite Gold", "Schwarz und Gold",
            Color.FromRgb(0xE5, 0xB8, 0x4B), Color.FromRgb(0xF5, 0xD0, 0x7A), 40, 0.10, false, 0.4),
        new ThemeDefinition("arctic", "Arctic White", "Modernes Weiß und Grau",
            Color.FromRgb(0x25, 0x63, 0xEB), Color.FromRgb(0x3B, 0x82, 0xF6), 220, 0.10, true, 0.0),
        new ThemeDefinition(CustomId, "Custom", "Eigene Akzentfarbe",
            Color.FromRgb(0xFF, 0x20, 0x38), Color.FromRgb(0xFF, 0x4D, 0x61), 240, 0.06, false, 0.5),
    };

    private static readonly Dictionary<object, object> Originals = new();
    private static ResourceDictionary? _target;

    public static ThemeDefinition Current { get; private set; } = Themes[0];

    /// <summary>Raised on the UI thread after a theme was applied.</summary>
    public static event Action? Changed;

    public static ThemeDefinition Find(string? id) =>
        Themes.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Themes[0];

    /// <summary>Snapshots the original palette. Call once after App resources are loaded, before any window.</summary>
    public static void Initialize(ResourceDictionary appResources)
    {
        _target = appResources;
        Originals.Clear();
        Collect(appResources);
    }

    private static void Collect(ResourceDictionary dict)
    {
        foreach (var merged in dict.MergedDictionaries) Collect(merged);
        foreach (object key in dict.Keys)
        {
            object? v = dict[key];
            if (v is Color or SolidColorBrush or GradientBrush or DropShadowEffect)
                Originals[key] = v is Freezable f ? f.CloneCurrentValue() : v;
        }
    }

    /// <summary>Applies a theme (custom accent only used for the Custom theme). Never throws.</summary>
    public static void Apply(string? id, string? customAccent = null)
    {
        try
        {
            var theme = Resolve(id, customAccent);
            Current = theme;
            if (_target is null) return;

            foreach (var (key, original) in Originals)
                _target[key] = Transform(original, key as string);
            Log.Info("Theme", $"Theme „{theme.Name}“ angewendet ({Originals.Count} Ressourcen).");
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn("Theme", "Theme konnte nicht angewendet werden.", ex);
        }
    }

    private static object Transform(object original, string? key)
    {
        switch (original)
        {
            case Color c:
                return Map(c);
            case SolidColorBrush b:
            {
                // Text on accent-colored buttons: dark text when the accent is light (gold, obsidian).
                if (key == "B.OnAccent")
                    return Frozen(new SolidColorBrush(Luminance(Current.Accent) > 0.4 ? Color.FromRgb(0x0B, 0x0B, 0x0D) : Colors.White) { Opacity = b.Opacity });
                return Frozen(new SolidColorBrush(Map(b.Color)) { Opacity = b.Opacity });
            }
            case GradientBrush g:
            {
                var clone = g.CloneCurrentValue();
                foreach (var stop in clone.GradientStops) stop.Color = Map(stop.Color);
                return Frozen(clone);
            }
            case DropShadowEffect e:
            {
                var clone = (DropShadowEffect)e.CloneCurrentValue();
                bool shadow = e.Color.R < 0x10 && e.Color.G < 0x10 && e.Color.B < 0x10;
                clone.Color = shadow ? e.Color : Map(e.Color);
                clone.Opacity = shadow ? (Current.Light ? e.Opacity * 0.35 : e.Opacity) : e.Opacity * Current.Glow;
                return Frozen(clone);
            }
            default:
                return original;
        }
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        if (f.CanFreeze) f.Freeze();
        return f;
    }

    /// <summary>Theme definition for an id; the Custom theme is derived from <paramref name="customAccent"/>.</summary>
    public static ThemeDefinition Resolve(string? id, string? customAccent)
    {
        var theme = Find(id);
        if (theme.Id != CustomId) return theme;
        Color accent = TryParse(customAccent, out var c) ? c : OriginalAccent;
        var (h, s, l) = ToHsl(accent);
        return theme with
        {
            Accent = accent,
            AccentHot = FromHsl(h, s, Math.Min(0.82, l + 0.12), 255),
            NeutralHue = h,
            NeutralSat = Math.Min(0.12, s * 0.15)
        };
    }

    /// <summary>Maps an original (Crimson Black) color into the current theme.</summary>
    public static Color Map(Color c) => MapFor(Current, c);

    /// <summary>Maps an original (Crimson Black) color into <paramref name="t"/> (also used for theme previews).</summary>
    public static Color MapFor(ThemeDefinition t, Color c)
    {
        if (t.Id == "crimson") return c;                                    // the original palette
        if (c.R == 0 && c.G == 0 && c.B == 0) return c;                     // shadows stay black
        var (h, s, l) = ToHsl(c);
        bool reddish = h >= 330 || h <= 15;

        if (reddish && s >= 0.35)
        {
            // accent family: theme hue/saturation, relative lightness kept (0.56 = lightness of the original accent)
            var (th, ts, tl) = ToHsl(t.Accent);
            double nl = t.Light && l < 0.35 ? 0.93 - l * 0.4 : Math.Clamp(l * (tl / 0.56), 0.02, 0.9);
            if (!t.Light && l < 0.35) nl = Math.Clamp(l * 0.9, 0.02, 0.35);  // dark accent shades stay dark
            double ns = ts * Math.Min(1, s / 0.9);
            return FromHsl(th, ns, nl, c.A);
        }

        if (s < 0.35 || reddish)
        {
            // neutrals (incl. reddish-tinted darks): theme tint, light themes invert the lightness
            double nl = l;
            if (t.Light) nl = l < 0.12 ? 0.955 + (l - 0.039) * 0.55 : 0.975 - l * 0.93;
            double ns = l is > 0.97 or < 0.015 ? 0 : Math.Min(t.NeutralSat, 0.04 + s * 0.5);
            if (l > 0.97 && !t.Light) return c;                              // white / white overlays unchanged on dark
            return FromHsl(t.NeutralHue, t.NeutralSat == 0 ? 0 : ns, Math.Clamp(nl, 0, 1), c.A);
        }

        // semantic / chart colors keep their hue; a bit darker on light backgrounds for contrast
        return t.Light ? FromHsl(h, s, l * 0.78, c.A) : c;
    }

    public static bool TryParse(string? text, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim().TrimStart('#');
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)) return false;
        color = Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return true;
    }

    /// <summary>WCAG relative luminance (0 = black, 1 = white) – decides dark or white text on the accent.</summary>
    public static double Luminance(Color c)
    {
        static double Lin(byte v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    // ---------------------------------------------------------------- HSL
    public static (double H, double S, double L) ToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2, d = max - min;
        if (d < 1e-9) return (0, 0, l);
        double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60, s, l);
    }

    public static Color FromHsl(double h, double s, double l, byte a)
    {
        h = ((h % 360) + 360) % 360 / 360.0;
        double r, g, b;
        if (s < 1e-9) r = g = b = l;
        else
        {
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
            r = Hue(p, q, h + 1.0 / 3); g = Hue(p, q, h); b = Hue(p, q, h - 1.0 / 3);
        }
        return Color.FromArgb(a, To8(r), To8(g), To8(b));

        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
        static byte To8(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
    }
}
