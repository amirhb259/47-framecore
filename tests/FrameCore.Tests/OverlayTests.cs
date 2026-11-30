using System.Text.Json;
using System.Windows.Input;
using Xunit;
using FrameCore.Core;
using FrameCore.Overlay;

namespace FrameCore.Tests;

public class OverlayPlacementTests
{
    private static readonly PxRect Fhd = new(0, 0, 1920, 1080);
    private static readonly PxRect Qhd = new(1920, 0, 1920 + 2560, 1440);

    [Theory]
    [InlineData(OverlayAnchor.TopLeft, 16, 16, 16, 16)]
    [InlineData(OverlayAnchor.TopRight, 16, 16, 1920 - 200 - 16, 16)]
    [InlineData(OverlayAnchor.BottomLeft, 16, 16, 16, 1080 - 100 - 16)]
    [InlineData(OverlayAnchor.BottomRight, 0, 0, 1720, 980)]
    [InlineData(OverlayAnchor.Center, 0, 0, 860, 490)]
    [InlineData(OverlayAnchor.TopCenter, 0, 10, 860, 10)]
    public void Compute_places_relative_to_anchor(OverlayAnchor anchor, double ox, double oy, int ex, int ey)
    {
        var (x, y) = OverlayPlacement.Compute(Fhd, 200, 100, anchor, ox, oy, 1.0);
        Assert.Equal((ex, ey), (x, y));
    }

    [Fact]
    public void Compute_scales_offsets_with_monitor_dpi_and_uses_monitor_origin()
    {
        // 150 % scaling on a second monitor: 16 DIP = 24 px from its own right edge.
        var (x, y) = OverlayPlacement.Compute(Qhd, 300, 150, OverlayAnchor.TopRight, 16, 16, 1.5);
        Assert.Equal(Qhd.Right - 300 - 24, x);
        Assert.Equal(24, y);
    }

    [Fact]
    public void Compute_clamps_inside_monitor()
    {
        var (x, y) = OverlayPlacement.Compute(Fhd, 200, 100, OverlayAnchor.TopLeft, -500, 5000, 1.0);
        Assert.Equal(0, x);
        Assert.Equal(980, y);
    }

    [Fact]
    public void Resolution_change_keeps_distance_to_the_anchored_corner()
    {
        // Saved bottom-right at 1080p …
        var (anchor, ox, oy) = OverlayPlacement.FromPosition(Fhd, 1700, 950, 200, 100, 1.0);
        Assert.Equal(OverlayAnchor.BottomRight, anchor);
        // … stays 20/30 px from the bottom-right corner at 1440p.
        var (x, y) = OverlayPlacement.Compute(new PxRect(0, 0, 2560, 1440), 200, 100, anchor, ox, oy, 1.0);
        Assert.Equal((2560 - 200 - 20, 1440 - 100 - 30), (x, y));
    }

    [Theory]
    [InlineData(10, 10, OverlayAnchor.TopLeft)]
    [InlineData(900, 20, OverlayAnchor.TopCenter)]
    [InlineData(1700, 500, OverlayAnchor.MiddleRight)]
    [InlineData(20, 970, OverlayAnchor.BottomLeft)]
    public void FromPosition_picks_the_third_containing_the_centre(int x, int y, OverlayAnchor expected)
    {
        var (anchor, _, _) = OverlayPlacement.FromPosition(Fhd, x, y, 200, 100, 1.0);
        Assert.Equal(expected, anchor);
    }

    [Fact]
    public void FromPosition_and_Compute_round_trip_at_fractional_scaling()
    {
        var mon = new PxRect(-1280, 0, 0, 1024);
        var (a, ox, oy) = OverlayPlacement.FromPosition(mon, -1100, 37, 240, 130, 1.25);
        var (x, y) = OverlayPlacement.Compute(mon, 240, 130, a, ox, oy, 1.25);
        Assert.Equal((-1100, 37), (x, y));
    }

    [Fact]
    public void Snap_pulls_to_edges_and_centre_within_distance_only()
    {
        Assert.Equal((0, 0), OverlayPlacement.Snap(Fhd, 9, 11, 200, 100, 14));
        Assert.Equal((1720, 980), OverlayPlacement.Snap(Fhd, 1709, 975, 200, 100, 14));
        Assert.Equal((860, 300), OverlayPlacement.Snap(Fhd, 855, 300, 200, 100, 14));   // horizontal centre
        Assert.Equal((300, 300), OverlayPlacement.Snap(Fhd, 300, 300, 200, 100, 14));   // far from everything
        Assert.Equal((9, 11), OverlayPlacement.Snap(Fhd, 9, 11, 200, 100, 0));           // disabled
    }

    [Fact]
    public void Best_monitor_is_the_one_with_the_largest_overlap()
    {
        var mons = new[] { Fhd, Qhd };
        Assert.Equal(1, OverlayPlacement.IndexOfBestMonitor(mons, PxRect.FromSize(1850, 100, 300, 100)));
        Assert.Equal(0, OverlayPlacement.IndexOfBestMonitor(mons, PxRect.FromSize(1700, 100, 300, 100)));
        Assert.Equal(-1, OverlayPlacement.IndexOfBestMonitor(mons, PxRect.FromSize(-500, -500, 100, 100)));
    }
}

public class OverlaySettingsTests
{
    [Fact]
    public void Sanitize_clamps_ranges_and_repairs_invalid_values()
    {
        var s = new OverlaySettings
        {
            Scale = 9, FontSize = 1, BackgroundOpacity = -5, BorderThickness = double.NaN, CornerRadius = 99,
            RefreshIntervalMs = 5, TextColor = "nope", AccentColor = "#abc", BackgroundColor = "#FF112233",
            ToggleHotkey = "Q", EditHotkey = "Ctrl+Alt+E", MonitorDevice = "  ",
            Metrics = new() { OverlayMetric.Fps, OverlayMetric.Fps, (OverlayMetric)999 }
        }.Sanitize();

        Assert.Equal(OverlaySettings.MaxScale, s.Scale);
        Assert.Equal(OverlaySettings.MinFontSize, s.FontSize);
        Assert.Equal(0, s.BackgroundOpacity);
        Assert.Equal(1, s.BorderThickness);
        Assert.Equal(24, s.CornerRadius);
        Assert.Equal(OverlaySettings.MinRefreshMs, s.RefreshIntervalMs);
        Assert.Equal("#F4F4F5", s.TextColor);
        Assert.Equal("#AABBCC", s.AccentColor);
        Assert.Equal("#112233", s.BackgroundColor);
        Assert.Equal("Ctrl+Shift+F10", s.ToggleHotkey);   // a bare letter would swallow typing
        Assert.Equal("Ctrl+Shift+F11", s.EditHotkey);     // Ctrl+Alt = AltGr on German keyboards
        Assert.Null(s.MonitorDevice);
        Assert.Equal(new[] { OverlayMetric.Fps }, s.Metrics);
    }

    [Fact]
    public void Settings_round_trip_through_config_json_with_readable_enums()
    {
        var cfg = new BoosterConfig();
        cfg.Overlay.Anchor = OverlayAnchor.BottomRight;
        cfg.Overlay.Orientation = OverlayOrientation.Horizontal;
        cfg.Overlay.Metrics = new() { OverlayMetric.Fps, OverlayMetric.VramUsage };
        string json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
        Assert.Contains("\"BottomRight\"", json);
        Assert.Contains("\"VramUsage\"", json);

        var back = JsonSerializer.Deserialize<BoosterConfig>(json)!;
        Assert.Equal(OverlayAnchor.BottomRight, back.Overlay.Anchor);
        Assert.Equal(OverlayOrientation.Horizontal, back.Overlay.Orientation);
        Assert.Equal(new[] { OverlayMetric.Fps, OverlayMetric.VramUsage }, back.Overlay.Metrics);
    }

    [Fact]
    public void Old_config_without_overlay_section_gets_defaults()
    {
        var back = JsonSerializer.Deserialize<BoosterConfig>("{\"EnableOverlay\": false}")!;
        Assert.False(back.EnableOverlay);
        Assert.NotNull(back.Overlay);
        Assert.Contains(OverlayMetric.Fps, back.Overlay.Metrics);
    }

    [Fact]
    public void Clone_is_independent()
    {
        var a = new OverlaySettings();
        var b = a.Clone();
        b.Metrics.Clear();
        b.Scale = 1.7;
        Assert.NotEmpty(a.Metrics);
        Assert.Equal(1.0, a.Scale);
    }
}

public class HotkeyGestureTests
{
    [Theory]
    [InlineData("Ctrl+Shift+F10", ModifierKeys.Control | ModifierKeys.Shift, Key.F10)]
    [InlineData("strg+umschalt+o", ModifierKeys.Control | ModifierKeys.Shift, Key.O)]
    [InlineData("Alt+7", ModifierKeys.Alt, Key.D7)]
    [InlineData("F9", ModifierKeys.None, Key.F9)]
    [InlineData("Win+Num5", ModifierKeys.Windows, Key.NumPad5)]
    public void Parses_valid_gestures(string text, ModifierKeys mods, Key key)
    {
        Assert.True(HotkeyGesture.TryParse(text, out var g));
        Assert.Equal(mods, g.Modifiers);
        Assert.Equal(key, g.Key);
        Assert.True(HotkeyGesture.TryParse(g.ToString(), out var again));
        Assert.Equal(g, again);
    }

    [Theory]
    [InlineData("")]
    [InlineData("O")]
    [InlineData("Shift+O")]
    [InlineData("Ctrl+Alt+E")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+Shift")]
    [InlineData("Ctrl+Escape")]
    public void Rejects_unusable_gestures(string text) => Assert.False(HotkeyGesture.TryParse(text, out _));

    [Fact]
    public void Display_text_is_german()
    {
        HotkeyGesture.TryParse("Ctrl+Shift+F10", out var g);
        Assert.Equal("Strg + Umschalt + F10", g.DisplayText);
        Assert.Equal(HotkeyGesture.MOD_CONTROL | HotkeyGesture.MOD_SHIFT | HotkeyGesture.MOD_NOREPEAT, g.NativeModifiers);
    }
}

public class GameDisplayModeTests
{
    private static readonly PxRect Mon = new(0, 0, 2560, 1440);

    private static GameWindowState Win(PxRect bounds, bool fg = true, bool frame = false, int quns = 5) =>
        new(new IntPtr(1), bounds, fg, false, frame, quns);

    [Fact]
    public void Shell_fullscreen_is_composed_unless_optimizations_are_off()
    {
        var w = Win(Mon, quns: OverlayNative.QUNS_RUNNING_D3D_FULL_SCREEN);
        // Windows default (full-screen optimizations on or unknown): DWM composes the swap chain → overlay works
        Assert.Equal(GameDisplayMode.OptimizedFullscreen, GameWindows.Classify(w, Mon, null));
        Assert.Equal(GameDisplayMode.OptimizedFullscreen, GameWindows.Classify(w, Mon, null, optimizationsDisabled: false));
        // optimizations switched off → true exclusive full screen
        Assert.Equal(GameDisplayMode.ExclusiveFullscreen, GameWindows.Classify(w, Mon, null, optimizationsDisabled: true));
    }

    [Fact]
    public void Frameless_window_covering_the_monitor_is_borderless() =>
        Assert.Equal(GameDisplayMode.Borderless, GameWindows.Classify(Win(Mon, quns: OverlayNative.QUNS_BUSY), Mon, 1));

    [Fact]
    public void Game_setting_fullscreen_wins_for_fullscreen_optimised_swapchains()
    {
        Assert.Equal(GameDisplayMode.OptimizedFullscreen, GameWindows.Classify(Win(Mon, quns: OverlayNative.QUNS_BUSY), Mon, 0));
        Assert.Equal(GameDisplayMode.ExclusiveFullscreen, GameWindows.Classify(Win(Mon, quns: OverlayNative.QUNS_BUSY), Mon, 0, true));
    }

    [Theory]
    [InlineData("~ DISABLEDXMAXIMIZEDWINDOWEDMODE", true)]
    [InlineData("~ HIGHDPIAWARE disabledxmaximizedwindowedmode RUNASADMIN", true)]
    [InlineData("~ HIGHDPIAWARE", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Full_screen_optimizations_flag_is_read_from_the_compatibility_layers(string? layers, bool disabled) =>
        Assert.Equal(disabled, FullscreenOptimizations.LayersDisable(layers));

    [Theory]
    [InlineData(2, true)]
    [InlineData(0, false)]
    [InlineData(null, false)]
    public void Global_game_dvr_switch_disables_full_screen_optimizations(int? mode, bool disabled) =>
        Assert.Equal(disabled, FullscreenOptimizations.IsGloballyDisabled(mode));

    [Fact]
    public void Framed_or_smaller_window_is_windowed()
    {
        Assert.Equal(GameDisplayMode.Windowed, GameWindows.Classify(Win(new PxRect(100, 100, 1700, 1000)), Mon, 2));
        Assert.Equal(GameDisplayMode.Windowed, GameWindows.Classify(Win(Mon, frame: true), Mon, null));
    }

    [Fact]
    public void Background_game_never_counts_as_exclusive_from_shell_state() =>
        Assert.Equal(GameDisplayMode.Windowed,
            GameWindows.Classify(Win(new PxRect(0, 0, 1280, 720), fg: false, quns: OverlayNative.QUNS_RUNNING_D3D_FULL_SCREEN), Mon, null));

    [Fact]
    public void Unknown_without_window() => Assert.Equal(GameDisplayMode.Unknown, GameWindows.Classify(null, Mon, 0));
}

public class GameVideoSettingsTests
{
    [Fact]
    public void Parses_unreal_game_user_settings()
    {
        var s = GameVideoSettings.Parse(new[]
        {
            "[/Script/Engine.GameUserSettings]",
            "CustomVideoSettings=(Gamma=100,GameMaxFPS=165,RHI=1,FrameGenerationMethod=1,LatencyReductionMethod=1)",
            "FullscreenMode=0",
            "LastConfirmedFullscreenMode=2",
            "FrameRateLimit=0.000000"
        });
        Assert.Equal(0, s.FullscreenMode);
        Assert.True(s.FrameGeneration);
        Assert.Equal(165, s.MaxFps);
    }

    [Fact]
    public void Missing_keys_stay_unknown()
    {
        var s = GameVideoSettings.Parse(new[] { "[Section]", "Foo=1" });
        Assert.Null(s.FullscreenMode);
        Assert.Null(s.FrameGeneration);
        Assert.Null(s.MaxFps);
    }

    [Fact]
    public void Frame_generation_off_and_frame_rate_limit_fallback()
    {
        var s = GameVideoSettings.Parse(new[] { "CustomVideoSettings=(FrameGenerationMethod=0)", "FrameRateLimit=144.000000", "FullscreenMode=1" });
        Assert.False(s.FrameGeneration);
        Assert.Equal(144, s.MaxFps);
        Assert.Equal(1, s.FullscreenMode);
    }
}

public class OverlayDataSourceTests
{
    private static MetricsSnapshot Snap(DateTime t, double fps) => new(t,
        new FrameStats(fps, 1000 / fps, fps * 0.7, fps * 0.6, 20, 500, new[] { 7.0, 7.1 }),
        new CpuTelemetry(40, 20, 90, 1, 20, new[] { 40.0 }, 4800),
        new GpuTelemetry(true, "PDH", "GPU", 95, null, null, null, null, null, 4096, 8192, null, null, null),
        Bottleneck.GpuBound, "");

    [Fact]
    public void Average_is_time_weighted_over_the_session_and_unavailable_values_stay_null()
    {
        MetricsSnapshot? current = null;
        using var src = new OverlayDataSource(() => current, () => true, () => TimeSpan.FromHours(1));
        var settings = new OverlaySettings();
        var t0 = DateTime.Now;
        current = Snap(t0, 100); src.Read(settings, null);
        current = Snap(t0.AddSeconds(1), 100); src.Read(settings, null);
        current = Snap(t0.AddSeconds(4), 200);
        var d = src.Read(settings, true);

        Assert.Equal((100 * 1 + 200 * 3) / 4.0, d.AverageFps!.Value, 6);
        Assert.Equal(200, d.Fps);
        Assert.Equal(4.0, d.VramUsedGb!.Value, 6);
        Assert.Equal(8.0, d.VramTotalGb!.Value, 6);
        Assert.Null(d.GpuTemperatureC);   // not reported → never estimated
        Assert.Null(d.GpuClockMhz);
        Assert.Null(d.CpuTemperatureC);   // metric not enabled → not read
        Assert.True(d.FrameGeneration);
        Assert.False(d.IsSample);
    }

    [Fact]
    public void Old_snapshot_is_flagged_stale()
    {
        var snap = Snap(DateTime.Now.AddSeconds(-30), 120);
        using var src = new OverlayDataSource(() => snap, () => true, () => TimeSpan.FromSeconds(3));
        Assert.True(src.Read(new OverlaySettings(), null).IsStale);
    }

    [Fact]
    public void No_session_gives_empty_values()
    {
        using var src = new OverlayDataSource(() => null, () => false, () => TimeSpan.FromSeconds(3));
        var d = src.Read(new OverlaySettings(), null);
        Assert.Null(d.Fps);
        Assert.False(d.BoostActive);
        Assert.False(d.IsSample);
    }
}
