namespace ZenkaiBooster.Core;

/// <summary>
/// User preferences of the settings menu, persisted per Windows user in config.json (property <c>Settings</c>).
/// Defaults keep the previous behavior. The ELITE SYSTEM MODE has no auto setting on purpose – it is only ever switched on
/// through its own confirmation dialog.
/// </summary>
public sealed class AppSettings
{
    /// <summary>Start with Windows (HKCU Run entry, no admin rights needed).</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>Start hidden in the notification area (system tray) instead of showing the window.</summary>
    public bool StartMinimizedToTray { get; set; }

    /// <summary>Search for nanos world automatically after start. Off: the search runs only on "Jetzt suchen".</summary>
    public bool AutoDetectGame { get; set; } = true;

    /// <summary>
    /// Start the boost automatically when nanos world is ready. Enabling it requires one consent (same dialog as START);
    /// Windows still asks for administrator approval (UAC) on every start.
    /// </summary>
    public bool AutoBoostOnGameStart { get; set; }

    /// <summary>The user confirmed the start consent for automatic boosts.</summary>
    public bool AutoBoostConsentGiven { get; set; }

    /// <summary>End the boost and restore all changes when the game exits (recommended).</summary>
    public bool AutoRestoreOnGameEnd { get; set; } = true;

    /// <summary>Close 47 ZENKAI BOOSTER after the game exited and everything was restored.</summary>
    public bool ExitAfterGameEnd { get; set; }

    /// <summary>Check GitHub for updates periodically.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Show a notification when an update is available.</summary>
    public bool UpdateNotifications { get; set; } = true;

    /// <summary>Install signed updates automatically (never during a boost).</summary>
    public bool AutoInstallUpdates { get; set; }

    /// <summary>In-app notifications (toasts). Errors are always shown.</summary>
    public bool Notifications { get; set; } = true;

    /// <summary>Theme id (see UI.ThemeManager.Themes).</summary>
    public string Theme { get; set; } = "crimson";

    /// <summary>Accent of the Custom theme (#RRGGBB).</summary>
    public string CustomAccent { get; set; } = "#FF2038";

    public AppSettings Sanitize()
    {
        Theme = string.IsNullOrWhiteSpace(Theme) ? "crimson" : Theme.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(CustomAccent) || CustomAccent.Trim().TrimStart('#').Length != 6) CustomAccent = "#FF2038";
        if (!AutoBoostConsentGiven) AutoBoostOnGameStart = false;
        if (!CheckForUpdates) AutoInstallUpdates = false;
        return this;
    }
}

public sealed partial class BoosterConfig
{
    public AppSettings Settings { get; set; } = new();
}
