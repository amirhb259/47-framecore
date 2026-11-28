using System.Text.Json;
using System.Windows.Media;
using ZenkaiBooster.Core;
using ZenkaiBooster.UI;

namespace ZenkaiBooster.Tests;

/// <summary>Theme color transform (pure) and settings persistence/sanitizing.</summary>
public class ThemeAndSettingsTests
{
    private static readonly Color Bg = Color.FromRgb(0x09, 0x09, 0x0B);
    private static readonly Color Text = Color.FromRgb(0xF4, 0xF4, 0xF5);
    private static readonly Color Accent = Color.FromRgb(0xFF, 0x20, 0x38);
    private static readonly Color Ok = Color.FromRgb(0x2B, 0xD6, 0x7B);
    private static readonly Color WhiteOverlay = Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF);

    [Fact]
    public void Seven_themes_with_unique_ids()
    {
        Assert.Equal(7, ThemeManager.Themes.Count);
        Assert.Equal(7, ThemeManager.Themes.Select(t => t.Id).Distinct().Count());
        Assert.Contains(ThemeManager.Themes, t => t.Id == ThemeManager.CustomId);
    }

    [Fact]
    public void Crimson_black_is_the_unchanged_original()
    {
        var t = ThemeManager.Find("crimson");
        foreach (var c in new[] { Bg, Text, Accent, Ok, WhiteOverlay })
            Assert.Equal(c, ThemeManager.MapFor(t, c));
    }

    [Theory]
    [InlineData("midnight")]
    [InlineData("purple")]
    [InlineData("gold")]
    [InlineData("arctic")]
    public void Accent_family_takes_the_theme_accent(string id)
    {
        var t = ThemeManager.Find(id);
        var mapped = ThemeManager.MapFor(t, Accent);
        var (h, _, _) = ThemeManager.ToHsl(mapped);
        var (th, _, _) = ThemeManager.ToHsl(t.Accent);
        Assert.InRange(Math.Abs(h - th), 0, 2);
    }

    [Fact]
    public void Arctic_white_inverts_neutrals_and_overlays()
    {
        var t = ThemeManager.Find("arctic");
        Assert.True(ThemeManager.ToHsl(ThemeManager.MapFor(t, Bg)).L > 0.9, "background becomes light");
        Assert.True(ThemeManager.ToHsl(ThemeManager.MapFor(t, Text)).L < 0.15, "text becomes dark");
        var overlay = ThemeManager.MapFor(t, WhiteOverlay);
        Assert.Equal(WhiteOverlay.A, overlay.A);
        Assert.True(ThemeManager.ToHsl(overlay).L < 0.1, "white overlays become dark overlays");
    }

    [Fact]
    public void Semantic_colors_keep_their_hue()
    {
        foreach (var t in ThemeManager.Themes)
        {
            var (h, _, _) = ThemeManager.ToHsl(ThemeManager.MapFor(ThemeManager.Resolve(t.Id, "#3B82F6"), Ok));
            Assert.InRange(h, 140, 155);
        }
    }

    [Fact]
    public void Obsidian_is_grey_only()
    {
        var t = ThemeManager.Find("obsidian");
        Assert.True(ThemeManager.ToHsl(ThemeManager.MapFor(t, Accent)).S < 0.05);
        Assert.True(ThemeManager.ToHsl(ThemeManager.MapFor(t, Bg)).S < 0.05);
    }

    [Fact]
    public void Custom_theme_follows_the_chosen_accent()
    {
        var t = ThemeManager.Resolve(ThemeManager.CustomId, "#22C55E");
        Assert.Equal(Color.FromRgb(0x22, 0xC5, 0x5E), t.Accent);
        Assert.Equal(ThemeManager.Find("crimson").Accent, ThemeManager.Resolve(ThemeManager.CustomId, "kein Hex").Accent);
    }

    [Fact]
    public void Hsl_round_trip_is_exact_enough()
    {
        foreach (var c in new[] { Bg, Text, Accent, Ok, Color.FromRgb(0x25, 0x63, 0xEB) })
        {
            var (h, s, l) = ThemeManager.ToHsl(c);
            var back = ThemeManager.FromHsl(h, s, l, 255);
            Assert.InRange(Math.Abs(back.R - c.R) + Math.Abs(back.G - c.G) + Math.Abs(back.B - c.B), 0, 3);
        }
    }

    // ------------------------------------------------------------------ settings

    [Fact]
    public void Settings_defaults_keep_the_previous_behavior()
    {
        var s = new AppSettings();
        Assert.True(s.AutoDetectGame);
        Assert.Equal(AppSettings.DefaultEliteHotkey, s.EliteEmergencyHotkey);
        Assert.True(s.CheckForUpdates);
        Assert.True(s.Notifications);
        Assert.False(s.StartWithWindows);
        Assert.False(s.AutoBoostOnGameStart);
        Assert.False(s.AutoInstallUpdates);
        Assert.False(s.ExitAfterGameEnd);
        Assert.Equal("crimson", s.Theme);
    }

    [Fact]
    public void Auto_boost_without_consent_is_switched_off_on_load()
    {
        var s = new AppSettings { AutoBoostOnGameStart = true, AutoBoostConsentGiven = false }.Sanitize();
        Assert.False(s.AutoBoostOnGameStart);
        var ok = new AppSettings { AutoBoostOnGameStart = true, AutoBoostConsentGiven = true }.Sanitize();
        Assert.True(ok.AutoBoostOnGameStart);
    }

    [Fact]
    public void Auto_install_requires_update_checks_and_bad_accent_is_reset()
    {
        var s = new AppSettings { CheckForUpdates = false, AutoInstallUpdates = true, CustomAccent = "rot", Theme = " Midnight " }.Sanitize();
        Assert.False(s.AutoInstallUpdates);
        Assert.Equal("#FF2038", s.CustomAccent);
        Assert.Equal("midnight", s.Theme);
    }

    [Fact]
    public void Settings_round_trip_through_config_json()
    {
        var cfg = new BoosterConfig();
        cfg.Settings.Theme = "gold";
        cfg.Settings.StartMinimizedToTray = true;
        cfg.Settings.Notifications = false;
        string json = JsonSerializer.Serialize(cfg);
        var back = JsonSerializer.Deserialize<BoosterConfig>(json)!;
        Assert.Equal("gold", back.Settings.Theme);
        Assert.True(back.Settings.StartMinimizedToTray);
        Assert.False(back.Settings.Notifications);
    }
}

/// <summary>Live check of the autostart Run value (own test value name, always removed again).</summary>
public class WindowsAutoStartLiveTests
{
    [Fact]
    public void Run_value_is_written_with_tray_argument_and_removed()
    {
        const string name = "47ZenkaiBooster-Test-" + "AutoStart";
        try
        {
            Assert.True(ZenkaiBooster.UI.WindowsAutoStart.Set(true, true, name));
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                string? v = key?.GetValue(name) as string;
                Assert.NotNull(v);
                Assert.StartsWith("\"", v);
                Assert.EndsWith(" --tray", v);
            }
            Assert.True(ZenkaiBooster.UI.WindowsAutoStart.Set(false, false, name));
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                Assert.Null(key?.GetValue(name));
        }
        finally { ZenkaiBooster.UI.WindowsAutoStart.Set(false, false, name); }
    }
}

/// <summary>Settings logic after the menu rework: dependencies, safety not configurable, old configs load.</summary>
public class SettingsDependencyTests
{
    [Fact]
    public void Auto_boost_requires_automatic_detection()
    {
        var s = new AppSettings { AutoDetectGame = false, AutoBoostOnGameStart = true, AutoBoostConsentGiven = true }.Sanitize();
        Assert.False(s.AutoBoostOnGameStart);
    }

    [Fact]
    public void Safety_functions_are_not_settings()
    {
        var names = typeof(AppSettings).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(names, n => n.Contains("Restore", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Watchdog", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Recovery", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Config_written_by_2_3_0_with_removed_options_still_loads()
    {
        const string json = "{\"Settings\":{\"AutoRestoreOnGameEnd\":false,\"UpdateNotifications\":false,\"Theme\":\"gold\",\"Notifications\":false}}";
        var cfg = JsonSerializer.Deserialize<BoosterConfig>(json)!;
        Assert.Equal("gold", cfg.Settings.Theme);
        Assert.False(cfg.Settings.Notifications);
    }

    [Theory]
    [InlineData("Ctrl+Alt+Shift+E", AppSettings.DefaultEliteHotkey)]   // Strg + Alt = AltGr → corrected to the default
    [InlineData("Ctrl+Shift+F9", "Ctrl+Shift+F9")]
    [InlineData("kaputt", AppSettings.DefaultEliteHotkey)]
    [InlineData("", AppSettings.DefaultEliteHotkey)]
    public void Elite_hotkey_is_validated(string stored, string expected)
    {
        var s = new AppSettings { EliteEmergencyHotkey = stored }.Sanitize();
        Assert.Equal(expected, s.EliteEmergencyHotkey);
    }

    [Fact]
    public void Default_elite_hotkey_does_not_use_ctrl_alt()
    {
        Assert.True(ZenkaiBooster.Overlay.HotkeyGesture.TryParse(AppSettings.DefaultEliteHotkey, out var g));
        Assert.False(g.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control) && g.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Alt));
    }
}
