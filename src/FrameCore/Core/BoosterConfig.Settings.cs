namespace FrameCore.Core;

/// <summary>
/// User preferences of the settings menu, persisted per Windows user in config.json (property <c>Settings</c>).
/// Safety functions are deliberately NOT settings: restore at game end, crash recovery, watchdog and reboot recovery are
/// always active.
/// Defaults keep the previous behavior. The ELITE SYSTEM MODE has no setting of its own: it is part of the unified boost and
/// covered by the consent in the single start dialog.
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

    /// <summary>Close 47 FRAMECORE after the game exited and everything was restored.</summary>
    public bool ExitAfterGameEnd { get; set; }

    /// <summary>Check GitHub for updates periodically.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Install signed updates automatically (never during a boost).</summary>
    public bool AutoInstallUpdates { get; set; }

    /// <summary>In-app notifications (toasts). Errors are always shown.</summary>
    public bool Notifications { get; set; } = true;

    /// <summary>
    /// System-wide emergency stop of the whole boost (RegisterHotKey format, e.g. "Ctrl+Shift+F12"): ends every optimization
    /// and restores all changes. The JSON name is the one of versions ≤ 2.6 ("EliteEmergencyHotkey", when the key only
    /// stopped the ELITE part) – existing configs keep their key, and an older version still reads it after a downgrade.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("EliteEmergencyHotkey")]
    public string EmergencyStopHotkey { get; set; } = DefaultEmergencyHotkey;

    public const string DefaultEmergencyHotkey = "Ctrl+Shift+F12";

    /// <summary>Theme id (see UI.ThemeManager.Themes).</summary>
    public string Theme { get; set; } = "crimson";

    /// <summary>Accent of the Custom theme (#RRGGBB).</summary>
    public string CustomAccent { get; set; } = "#FF2038";

    /// <summary>
    /// First-launch onboarding. <c>false</c>: not finished yet – shown instead of the dashboard on every start until the user
    /// clicks „47 FRAMECORE STARTEN“ (closing the app earlier keeps it <c>false</c>). <c>true</c>: finished.
    /// <c>null</c> (property missing): the config was written by a version without the onboarding, i.e. an existing
    /// installation – never forced by an update. Only <see cref="BoosterConfig.CreateForFirstRun"/> writes <c>false</c>,
    /// when the very first config.json of this Windows user is created.
    /// </summary>
    public bool? OnboardingCompleted { get; set; }

    /// <summary>The onboarding has to be shown instead of the dashboard (first launch, not finished yet).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsOnboardingPending => OnboardingCompleted == false;

    public AppSettings Sanitize()
    {
        Theme = string.IsNullOrWhiteSpace(Theme) ? "crimson" : Theme.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(CustomAccent) || CustomAccent.Trim().TrimStart('#').Length != 6) CustomAccent = "#FF2038";
        // dependencies: an automatic boost needs consent and the automatic game detection that triggers it
        if (!AutoBoostConsentGiven || !AutoDetectGame) AutoBoostOnGameStart = false;
        if (!FrameCore.Overlay.HotkeyGesture.TryParse(EmergencyStopHotkey, out _)) EmergencyStopHotkey = DefaultEmergencyHotkey;
        if (!CheckForUpdates) AutoInstallUpdates = false;
        return this;
    }
}

public sealed partial class BoosterConfig
{
    public AppSettings Settings { get; set; } = new();
}
