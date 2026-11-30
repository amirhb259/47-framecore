using System.Globalization;
using System.IO;
using FrameCore.Core;

namespace FrameCore.Overlay;

/// <summary>One connected monitor (physical pixels, effective DPI scale, refresh rate).</summary>
public sealed record DisplayMonitor(
    IntPtr Handle,
    string Device,
    int Number,
    PxRect Bounds,
    PxRect WorkArea,
    bool IsPrimary,
    double DpiScale,
    int RefreshHz,
    string? Name)
{
    /// <summary>German label, e.g. "Bildschirm 2 · 2560 × 1440 · 165 Hz · 125 % (Hauptbildschirm)".</summary>
    public string Label
    {
        get
        {
            var de = CultureInfo.GetCultureInfo("de-DE");
            string s = $"Bildschirm {Number} · {Bounds.Width} × {Bounds.Height}";
            if (RefreshHz > 1) s += $" · {RefreshHz} Hz";
            s += " · " + (DpiScale * 100).ToString("F0", de) + " %";
            if (IsPrimary) s += " (Hauptbildschirm)";
            return s;
        }
    }
}

public static class DisplayMonitors
{
    /// <summary>All monitors, numbered by position (left to right, top to bottom). Never throws.</summary>
    public static IReadOnlyList<DisplayMonitor> Enumerate()
    {
        var raw = new List<(IntPtr h, OverlayNative.MONITORINFOEX info)>();
        try
        {
            OverlayNative.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref OverlayNative.RECT _, IntPtr _) =>
            {
                var info = new OverlayNative.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<OverlayNative.MONITORINFOEX>() };
                if (OverlayNative.GetMonitorInfo(h, ref info)) raw.Add((h, info));
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Warn("Overlay", "Bildschirme konnten nicht ermittelt werden.", ex);
        }

        var ordered = raw.OrderBy(r => r.info.rcMonitor.Left).ThenBy(r => r.info.rcMonitor.Top).ToList();
        var list = new List<DisplayMonitor>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var (h, info) = ordered[i];
            list.Add(new DisplayMonitor(h, info.szDevice ?? "", i + 1, OverlayNative.ToPx(info.rcMonitor),
                OverlayNative.ToPx(info.rcWork), (info.dwFlags & 1) != 0, ReadScale(h), ReadRefresh(info.szDevice),
                ReadName(info.szDevice)));
        }
        return list;
    }

    public static DisplayMonitor? FromWindow(IntPtr hwnd, IReadOnlyList<DisplayMonitor> monitors)
    {
        if (hwnd == IntPtr.Zero || monitors.Count == 0) return null;
        IntPtr h = OverlayNative.MonitorFromWindow(hwnd, OverlayNative.MONITOR_DEFAULTTONEAREST);
        return monitors.FirstOrDefault(m => m.Handle == h);
    }

    private static double ReadScale(IntPtr h)
    {
        try
        {
            if (OverlayNative.GetDpiForMonitor(h, OverlayNative.MDT_EFFECTIVE_DPI, out uint x, out _) == 0 && x > 0)
                return x / 96.0;
        }
        catch (Exception ex) { Log.Debug("Overlay", "GetDpiForMonitor: " + ex.Message); }
        return 1.0;
    }

    private static int ReadRefresh(string? device)
    {
        if (string.IsNullOrEmpty(device)) return 0;
        try
        {
            var dm = new OverlayNative.DEVMODE { dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf<OverlayNative.DEVMODE>() };
            return OverlayNative.EnumDisplaySettings(device, OverlayNative.ENUM_CURRENT_SETTINGS, ref dm) ? (int)dm.dmDisplayFrequency : 0;
        }
        catch { return 0; }
    }

    private static string? ReadName(string? device)
    {
        if (string.IsNullOrEmpty(device)) return null;
        try
        {
            var dd = new OverlayNative.DISPLAY_DEVICE { cb = System.Runtime.InteropServices.Marshal.SizeOf<OverlayNative.DISPLAY_DEVICE>() };
            if (OverlayNative.EnumDisplayDevices(device, 0, ref dd, 0) && !string.IsNullOrWhiteSpace(dd.DeviceString))
                return dd.DeviceString.Trim();
        }
        catch { /* name is cosmetic */ }
        return null;
    }
}

/// <summary>How the game presents its image – decides whether an external overlay can be shown on top of it.</summary>
public enum GameDisplayMode
{
    Unknown,
    Windowed,
    /// <summary>Borderless window covering the monitor ("Randloses Vollbild"): composed by DWM, overlays work.</summary>
    Borderless,
    /// <summary>
    /// Full screen with Windows "Vollbildoptimierungen" (the default since Windows 10 1803, and always for DirectX 12): the
    /// game runs a flip-model swap chain that DWM can compose, so a top-most overlay is shown on top of it.
    /// </summary>
    OptimizedFullscreen,
    /// <summary>
    /// True exclusive full screen (full-screen optimizations switched off for the game or globally): the game owns the
    /// display output; no external window can be shown on top without hooking the game – the overlay moves to another
    /// monitor or stays hidden.
    /// </summary>
    ExclusiveFullscreen
}

/// <summary>
/// Whether Windows "Vollbildoptimierungen" are switched off for the game – the only case in which an exclusive-full-screen
/// game is not composed by DWM. Read-only registry access (nothing is ever changed):
/// <list type="bullet">
/// <item>per program: <c>AppCompatFlags\Layers</c> value for the exe path containing <c>DISABLEDXMAXIMIZEDWINDOWEDMODE</c>
/// (Eigenschaften → Kompatibilität → „Vollbildoptimierungen deaktivieren“), HKCU and HKLM;</item>
/// <item>globally: <c>HKCU\System\GameConfigStore\GameDVR_FSEBehaviorMode</c> = 2.</item>
/// </list>
/// </summary>
public static class FullscreenOptimizations
{
    private const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    private const string GameConfigKey = @"System\GameConfigStore";
    public const string DisableFlag = "DISABLEDXMAXIMIZEDWINDOWEDMODE";

    /// <summary>True: switched off (true exclusive full screen possible), false: on, null: unknown.</summary>
    public static bool? AreDisabledFor(string? exePath)
    {
        try
        {
            using (var gameConfig = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(GameConfigKey))
                if (IsGloballyDisabled(gameConfig?.GetValue("GameDVR_FSEBehaviorMode") as int?)) return true;
            if (string.IsNullOrWhiteSpace(exePath)) return null;
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey(LayersKey);
                if (key is null) continue;
                foreach (string name in key.GetValueNames())
                    if (string.Equals(name, exePath, StringComparison.OrdinalIgnoreCase) && LayersDisable(key.GetValue(name) as string))
                        return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            Log.Debug("Overlay", "Vollbildoptimierungen nicht lesbar: " + ex.Message);
            return null;
        }
    }

    /// <summary>Layers value of a program, e.g. "~ DISABLEDXMAXIMIZEDWINDOWEDMODE HIGHDPIAWARE" (unit-tested).</summary>
    public static bool LayersDisable(string? layers) =>
        layers is not null && layers.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(t => string.Equals(t, DisableFlag, StringComparison.OrdinalIgnoreCase));

    public static bool IsGloballyDisabled(int? fseBehaviorMode) => fseBehaviorMode == 2;
}

public sealed record GameWindowState(
    IntPtr Hwnd,
    PxRect Bounds,
    bool IsForeground,
    bool IsMinimized,
    bool HasFrame,
    int NotificationState);

public static class GameWindows
{
    /// <summary>
    /// Main window of the process: visible, unowned, not a tool window, largest area. Zero when the game has no window yet.
    /// </summary>
    public static IntPtr FindMainWindow(int pid)
    {
        if (pid <= 0) return IntPtr.Zero;
        IntPtr best = IntPtr.Zero;
        long bestArea = -1;
        try
        {
            OverlayNative.EnumWindows((hwnd, _) =>
            {
                OverlayNative.GetWindowThreadProcessId(hwnd, out uint owner);
                if (owner != (uint)pid || !OverlayNative.IsWindowVisible(hwnd)) return true;
                if (OverlayNative.GetWindow(hwnd, OverlayNative.GW_OWNER) != IntPtr.Zero) return true;
                if ((OverlayNative.GetExStyle(hwnd) & OverlayNative.WS_EX_TOOLWINDOW) != 0) return true;
                if (!OverlayNative.GetWindowRect(hwnd, out var r)) return true;
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (area > bestArea) { bestArea = area; best = hwnd; }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Debug("Overlay", "EnumWindows: " + ex.Message);
        }
        return best;
    }

    public static GameWindowState? Read(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OverlayNative.IsWindow(hwnd)) return null;
        if (!OverlayNative.GetWindowRect(hwnd, out var r)) return null;
        long style = OverlayNative.GetStyle(hwnd);
        bool hasFrame = (style & OverlayNative.WS_CAPTION) == OverlayNative.WS_CAPTION || (style & OverlayNative.WS_THICKFRAME) != 0;
        int quns = 0;
        try { if (OverlayNative.SHQueryUserNotificationState(out int s) == 0) quns = s; }
        catch { /* shell32 missing on Server Core – treat as unknown */ }
        return new GameWindowState(hwnd, OverlayNative.ToPx(r), OverlayNative.GetForegroundWindow() == hwnd,
            OverlayNative.IsIconic(hwnd), hasFrame, quns);
    }

    /// <summary>
    /// Pure classification (unit-tested). Exclusive full screen is reported by the shell
    /// (<c>SHQueryUserNotificationState</c> = QUNS_RUNNING_D3D_FULL_SCREEN) while the game is in front, or – as a fallback
    /// for full-screen-optimised swap chains that the shell reports as a normal full-screen app – by the game's own
    /// setting. Full screen is only truly exclusive when Windows full-screen optimizations are off for the game
    /// (<paramref name="optimizationsDisabled"/> = true); otherwise (on or unknown – on is the Windows default) DWM composes it
    /// and the overlay works. A frameless window that covers its monitor is borderless; everything else is windowed.
    /// </summary>
    public static GameDisplayMode Classify(GameWindowState? window, PxRect? monitor, int? configuredFullscreenMode,
        bool? optimizationsDisabled = null)
    {
        if (window is null || monitor is null) return GameDisplayMode.Unknown;
        var fullscreen = optimizationsDisabled == true ? GameDisplayMode.ExclusiveFullscreen : GameDisplayMode.OptimizedFullscreen;
        if (window.IsForeground && window.NotificationState == OverlayNative.QUNS_RUNNING_D3D_FULL_SCREEN)
            return fullscreen;
        var m = monitor.Value;
        bool coversMonitor = window.Bounds.Left <= m.Left && window.Bounds.Top <= m.Top &&
                             window.Bounds.Right >= m.Right && window.Bounds.Bottom >= m.Bottom;
        if (coversMonitor && !window.HasFrame)
            return configuredFullscreenMode == 0 ? fullscreen : GameDisplayMode.Borderless;
        return GameDisplayMode.Windowed;
    }
}

/// <summary>
/// Display-relevant settings of nanos world (Unreal Engine GameUserSettings.ini of the current Windows user). Read-only.
/// FullscreenMode: 0 = exclusive full screen, 1 = borderless ("Windowed Fullscreen"), 2 = windowed.
/// </summary>
public sealed record GameVideoSettings(int? FullscreenMode, bool? FrameGeneration, int? MaxFps)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NanosWorld", "Saved", "Config", "Windows", "GameUserSettings.ini");

    public static GameVideoSettings? TryRead(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            if (!File.Exists(path)) return null;
            return Parse(File.ReadAllLines(path));
        }
        catch (Exception ex)
        {
            Log.Debug("Overlay", "GameUserSettings.ini nicht lesbar: " + ex.Message);
            return null;
        }
    }

    /// <summary>Parses the relevant keys (pure, unit-tested).</summary>
    public static GameVideoSettings Parse(IEnumerable<string> lines)
    {
        int? mode = null, maxFps = null;
        bool? frameGen = null;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith("FullscreenMode=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line["FullscreenMode=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                mode = m;
            else if (line.StartsWith("CustomVideoSettings=", StringComparison.OrdinalIgnoreCase))
            {
                if (ReadInner(line, "FrameGenerationMethod") is int fg) frameGen = fg != 0;
                if (ReadInner(line, "GameMaxFPS") is int cap && cap > 0) maxFps = cap;
            }
            else if (line.StartsWith("FrameRateLimit=", StringComparison.OrdinalIgnoreCase) && maxFps is null &&
                     double.TryParse(line["FrameRateLimit=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out double fl) && fl > 0)
                maxFps = (int)Math.Round(fl);
        }
        return new GameVideoSettings(mode, frameGen, maxFps);
    }

    private static int? ReadInner(string line, string key)
    {
        int i = line.IndexOf(key + "=", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        int start = i + key.Length + 1, end = start;
        while (end < line.Length && (char.IsDigit(line[end]) || line[end] == '-')) end++;
        return int.TryParse(line.AsSpan(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;
    }
}
