using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using ZenkaiBooster.Core;
using ZenkaiBooster.UI;

namespace ZenkaiBooster.ViewModels;

/// <summary>One theme card in the settings (preview colors computed with the theme's own color transform).</summary>
public sealed class ThemeOption : ObservableObject
{
    private bool _isSelected;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    private Brush _bg = Brushes.Black, _surface = Brushes.Black, _accent = Brushes.Red, _text = Brushes.White, _muted = Brushes.Gray;
    public Brush Background { get => _bg; set => SetField(ref _bg, value); }
    public Brush Surface { get => _surface; set => SetField(ref _surface, value); }
    public Brush Accent { get => _accent; set => SetField(ref _accent, value); }
    public Brush Text { get => _text; set => SetField(ref _text, value); }
    public Brush Muted { get => _muted; set => SetField(ref _muted, value); }
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }
}

/// <summary>
/// Settings menu (gear icon, top right). Every toggle is persisted to config.json at once and takes effect immediately –
/// or, where that is impossible (detection on/off), the caption says when.
/// </summary>
public sealed partial class MainViewModel
{
    private const string DetectionOffStatus = "Automatische Spielerkennung ist aus – „Jetzt suchen“ startet sie.";
    public static readonly IReadOnlyList<string> AccentPresets = new[]
    {
        "#FF2038", "#F97316", "#EAB308", "#22C55E", "#14B8A6", "#06B6D4", "#3B82F6", "#6366F1", "#A855F7", "#EC4899"
    };

    private bool _isSettingsOpen;
    private RelayCommand? _openSettingsCommand, _closeSettingsCommand, _searchNowCommand, _resetSettingsCommand,
        _selectThemeCommand, _selectAccentCommand, _openOverlaySettingsCommand;
    private bool _resetArmed;
    private bool _autoBoostTriedForCurrentGame;

    private AppSettings S => _cfg.Settings;

    public ObservableCollection<ThemeOption> ThemeOptions { get; } = new();
    public IReadOnlyList<string> AccentPresetList => AccentPresets;

    public bool IsSettingsOpen { get => _isSettingsOpen; set { if (SetField(ref _isSettingsOpen, value) && !value) ResetArmed = false; } }
    public RelayCommand OpenSettingsCommand => _openSettingsCommand ??= new RelayCommand(() => IsSettingsOpen = true);
    public RelayCommand CloseSettingsCommand => _closeSettingsCommand ??= new RelayCommand(() => IsSettingsOpen = false);

    private void InitializeSettings()
    {
        // themes
        foreach (var t in ThemeManager.Themes)
        {
            var def = ThemeManager.Resolve(t.Id, S.CustomAccent);
            ThemeOptions.Add(new ThemeOption
            {
                Id = t.Id, Name = t.Name, Description = t.Description,
                Background = PreviewBrush(def, 0x09, 0x09, 0x0B), Surface = PreviewBrush(def, 0x18, 0x18, 0x1C),
                Accent = new SolidColorBrush(def.Accent), Text = PreviewBrush(def, 0xF4, 0xF4, 0xF5),
                Muted = PreviewBrush(def, 0x52, 0x52, 0x5B),
                IsSelected = t.Id == ThemeManager.Current.Id,
            });
        }

        // the selection frame follows every theme change (also ones not made through this menu)
        ThemeManager.Changed += () =>
        {
            foreach (var o in ThemeOptions) o.IsSelected = o.Id == ThemeManager.Current.Id;
            OnPropertyChanged(nameof(SelectedThemeId));
            OnPropertyChanged(nameof(IsCustomTheme));
        };

        // updates
        Update.AutomaticChecks = S.CheckForUpdates;
        Update.NotifyOnUpdate = S.UpdateNotifications;
        Update.InstallAutomatically = S.AutoInstallUpdates;
        Update.AutoInstallBlocked = () => State is AppState.Boosting or AppState.Restoring || IsBusy;
        Update.UpdateFound += version => ShowToast($"Update {version} verfügbar", "Details über das Update-Symbol oben rechts.", isError: false);

        // the Run value carries the exe path – rewrite it when the app moved (e.g. per-user ↔ all-users install)
        if (S.StartWithWindows) WindowsAutoStart.Set(true, S.StartMinimizedToTray);
    }

    private static SolidColorBrush PreviewBrush(ThemeDefinition def, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(ThemeManager.MapFor(def, Color.FromRgb(r, g, b)));
        brush.Freeze();
        return brush;
    }

    private void SaveSettings(string? what = null)
    {
        _cfg.Save();
        if (what != null) Log.Info(Src, "Einstellung geändert: " + what);
    }

    // ================================================================== start & tray
    public bool StartWithWindows
    {
        get => S.StartWithWindows;
        set
        {
            if (S.StartWithWindows == value) return;
            if (!WindowsAutoStart.Set(value, S.StartMinimizedToTray))
            {
                ShowToast("Autostart nicht änderbar", "Windows hat den Eintrag verweigert – Details im Log.", isError: true);
                OnPropertyChanged();
                return;
            }
            S.StartWithWindows = value;
            SaveSettings($"Autostart {(value ? "an" : "aus")}");
            OnPropertyChanged();
        }
    }

    public bool StartMinimizedToTray
    {
        get => S.StartMinimizedToTray;
        set
        {
            if (S.StartMinimizedToTray == value) return;
            S.StartMinimizedToTray = value;
            if (S.StartWithWindows) WindowsAutoStart.Set(true, value);
            SaveSettings($"Start im Infobereich {(value ? "an" : "aus")}");
            OnPropertyChanged();
            TrayModeChanged?.Invoke(value);
        }
    }

    /// <summary>The window shows/hides the tray icon accordingly.</summary>
    public event Action<bool>? TrayModeChanged;

    // ================================================================== game
    public bool AutoDetectGame
    {
        get => S.AutoDetectGame;
        set
        {
            if (S.AutoDetectGame == value) return;
            S.AutoDetectGame = value;
            SaveSettings($"Automatische Spielerkennung {(value ? "an" : "aus")}");
            OnPropertyChanged();
            if (value) StartGameSearch();
        }
    }

    public RelayCommand SearchNowCommand => _searchNowCommand ??= new RelayCommand(StartGameSearch);

    private void StartGameSearch()
    {
        if (_detector is null) return;
        _detector.Start();
        if (State == AppState.Searching) StatusText = SearchingStatus;
        if (_detector.Current is { } current && _game is null) HandleGameStarted(current);
    }

    public bool AutoBoostOnGameStart
    {
        get => S.AutoBoostOnGameStart;
        set
        {
            if (S.AutoBoostOnGameStart == value) return;
            if (value && !S.AutoBoostConsentGiven)
            {
                // Same consent as START – once, for all automatic boosts. Windows still asks for admin approval each time.
                var owner = Application.Current?.MainWindow;
                if (owner is null || !WarningDialog.Confirm(owner, _cfg))
                {
                    OnPropertyChanged();
                    return;
                }
                S.AutoBoostConsentGiven = true;
            }
            S.AutoBoostOnGameStart = value;
            SaveSettings($"Automatischer Boost {(value ? "an" : "aus")}");
            OnPropertyChanged();
            if (value) Post(TryAutoBoost);
        }
    }

    /// <summary>
    /// Starts the boost once per game instance when enabled and nanos world is ready (called from RefreshCommands). The
    /// normal start flow runs – including the administrator prompt; the ELITE SYSTEM MODE is never started automatically.
    /// </summary>
    private void TryAutoBoost()
    {
        if (!S.AutoBoostOnGameStart || !S.AutoBoostConsentGiven || _autoBoostTriedForCurrentGame) return;
        if (IsShutdown || IsBusy || State != AppState.Ready || _session is not null || _boostBlockedByUpdate) return;
        if (_game is not { IsReadyForBoost: true } || IsPreflightRunning) return;
        _autoBoostTriedForCurrentGame = true;
        AddLog("Automatischer Boost (Einstellung) – nanos world ist bereit.");
        _ = StartBoostAsync(skipConsent: true);
    }

    public bool AutoRestoreOnGameEnd
    {
        get => S.AutoRestoreOnGameEnd;
        set { if (S.AutoRestoreOnGameEnd != value) { S.AutoRestoreOnGameEnd = value; SaveSettings($"Wiederherstellung bei Spielende {(value ? "an" : "aus")}"); OnPropertyChanged(); } }
    }

    public bool ExitAfterGameEnd
    {
        get => S.ExitAfterGameEnd;
        set { if (S.ExitAfterGameEnd != value) { S.ExitAfterGameEnd = value; SaveSettings($"Beenden nach Spielende {(value ? "an" : "aus")}"); OnPropertyChanged(); } }
    }

    /// <summary>
    /// Game exited during a boost. A crash is always restored (safety); a normal exit follows the setting. Afterwards the
    /// app closes when "Automatisch beenden" is on.
    /// </summary>
    private async Task HandleBoostGameExitAsync(bool crash)
    {
        _autoBoostTriedForCurrentGame = false;
        if (crash || S.AutoRestoreOnGameEnd)
        {
            await StopBoostAsync(gameExited: true).ConfigureAwait(true);
            ExitAfterGameEndIfEnabled();
            return;
        }
        AddLog("nanos world beendet – der Boost bleibt laut Einstellung aktiv. „Boost beenden“ setzt alles zurück.");
        ShowToast("Boost bleibt aktiv", "Automatische Wiederherstellung bei Spielende ist ausgeschaltet.", isError: false);
    }

    private void ExitAfterGameEndIfEnabled()
    {
        _autoBoostTriedForCurrentGame = false;
        if (!S.ExitAfterGameEnd || IsShutdown || _session is not null) return;
        AddLog("nanos world beendet – 47 ZENKAI BOOSTER wird laut Einstellung geschlossen.");
        Post(() => Application.Current?.MainWindow?.Close());
    }

    // ================================================================== updates & notifications
    public bool CheckForUpdates
    {
        get => S.CheckForUpdates;
        set
        {
            if (S.CheckForUpdates == value) return;
            S.CheckForUpdates = value;
            Update.AutomaticChecks = value;
            if (!value && S.AutoInstallUpdates) { S.AutoInstallUpdates = false; Update.InstallAutomatically = false; OnPropertyChanged(nameof(AutoInstallUpdates)); }
            SaveSettings($"Automatische Update-Prüfung {(value ? "an" : "aus")}");
            OnPropertyChanged();
        }
    }

    public bool UpdateNotifications
    {
        get => S.UpdateNotifications;
        set { if (S.UpdateNotifications != value) { S.UpdateNotifications = value; Update.NotifyOnUpdate = value; SaveSettings($"Update-Hinweise {(value ? "an" : "aus")}"); OnPropertyChanged(); } }
    }

    public bool AutoInstallUpdates
    {
        get => S.AutoInstallUpdates;
        set
        {
            if (S.AutoInstallUpdates == value) return;
            S.AutoInstallUpdates = value;
            Update.InstallAutomatically = value;
            if (value && !S.CheckForUpdates) { S.CheckForUpdates = true; Update.AutomaticChecks = true; OnPropertyChanged(nameof(CheckForUpdates)); }
            SaveSettings($"Updates automatisch installieren {(value ? "an" : "aus")}");
            OnPropertyChanged();
        }
    }

    public bool Notifications
    {
        get => S.Notifications;
        set { if (S.Notifications != value) { S.Notifications = value; SaveSettings($"Benachrichtigungen {(value ? "an" : "aus")}"); OnPropertyChanged(); } }
    }

    // ================================================================== overlay
    public string OverlayHotkeysText =>
        $"Overlay ein/aus: {GestureText(_cfg.Overlay.ToggleHotkey)} · Bearbeiten: {GestureText(_cfg.Overlay.EditHotkey)}";

    private static string GestureText(string raw) =>
        ZenkaiBooster.Overlay.HotkeyGesture.TryParse(raw, out var g) ? g.DisplayText : raw;

    public RelayCommand OpenOverlaySettingsCommand => _openOverlaySettingsCommand ??= new RelayCommand(() =>
    {
        IsSettingsOpen = false;
        OverlayEditor.OpenCommand.Execute(null);
    });

    // ================================================================== theme
    public string SelectedThemeId => ThemeManager.Current.Id;
    public bool IsCustomTheme => ThemeManager.Current.Id == ThemeManager.CustomId;
    public string CustomAccent
    {
        get => S.CustomAccent;
        set
        {
            if (!ThemeManager.TryParse(value, out var c)) { OnPropertyChanged(); return; }
            string norm = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (S.CustomAccent == norm) return;
            S.CustomAccent = norm;
            ApplyTheme(ThemeManager.CustomId);
        }
    }

    public RelayCommand SelectThemeCommand => _selectThemeCommand ??= new RelayCommand(p => { if (p is string id) ApplyTheme(id); });
    public RelayCommand SelectAccentCommand => _selectAccentCommand ??= new RelayCommand(p => { if (p is string hex) CustomAccent = hex; });

    private void ApplyTheme(string id)
    {
        S.Theme = ThemeManager.Find(id).Id;
        ThemeManager.Apply(S.Theme, S.CustomAccent);
        SaveSettings($"Theme {ThemeManager.Current.Name}");
        foreach (var o in ThemeOptions)
        {
            o.IsSelected = o.Id == S.Theme;
            if (o.Id == ThemeManager.CustomId)
            {
                var def = ThemeManager.Resolve(o.Id, S.CustomAccent);
                o.Accent = new SolidColorBrush(def.Accent);
                o.Background = PreviewBrush(def, 0x09, 0x09, 0x0B);
                o.Surface = PreviewBrush(def, 0x18, 0x18, 0x1C);
                o.Text = PreviewBrush(def, 0xF4, 0xF4, 0xF5);
                o.Muted = PreviewBrush(def, 0x52, 0x52, 0x5B);
            }
        }
        OnPropertyChanged(nameof(SelectedThemeId));
        OnPropertyChanged(nameof(IsCustomTheme));
        OnPropertyChanged(nameof(CustomAccent));
    }

    // ================================================================== reset
    public bool ResetArmed { get => _resetArmed; private set => SetField(ref _resetArmed, value); }

    /// <summary>First click arms ("Wirklich zurücksetzen?"), second click resets every setting of this menu.</summary>
    public RelayCommand ResetSettingsCommand => _resetSettingsCommand ??= new RelayCommand(() =>
    {
        if (!ResetArmed) { ResetArmed = true; return; }
        ResetArmed = false;
        bool trayWas = S.StartMinimizedToTray;
        _cfg.Settings = new AppSettings();
        WindowsAutoStart.Set(false, false);
        Update.AutomaticChecks = S.CheckForUpdates;
        Update.NotifyOnUpdate = S.UpdateNotifications;
        Update.InstallAutomatically = S.AutoInstallUpdates;
        ApplyTheme(S.Theme);
        SaveSettings("Alle Einstellungen zurückgesetzt");
        foreach (var name in new[] { nameof(StartWithWindows), nameof(StartMinimizedToTray), nameof(AutoDetectGame),
                     nameof(AutoBoostOnGameStart), nameof(AutoRestoreOnGameEnd), nameof(ExitAfterGameEnd), nameof(CheckForUpdates),
                     nameof(UpdateNotifications), nameof(AutoInstallUpdates), nameof(Notifications) })
            OnPropertyChanged(name);
        if (trayWas) TrayModeChanged?.Invoke(false);
        if (S.AutoDetectGame) StartGameSearch();
        ShowToast("Einstellungen zurückgesetzt", "Alle Einstellungen haben wieder ihre Standardwerte.", isError: false);
    });
}
