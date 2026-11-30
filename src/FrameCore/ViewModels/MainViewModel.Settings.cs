using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FrameCore.Core;
using FrameCore.Overlay;
using FrameCore.UI;

namespace FrameCore.ViewModels;

/// <summary>One theme card in the settings (preview colors computed with the theme's own color transform).</summary>
public sealed class ThemeOption : ObservableObject
{
    private bool _isSelected;
    private Brush _bg = Brushes.Black, _surface = Brushes.Black, _accent = Brushes.Red, _text = Brushes.White, _muted = Brushes.Gray;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public Brush Background { get => _bg; set => SetField(ref _bg, value); }
    public Brush Surface { get => _surface; set => SetField(ref _surface, value); }
    public Brush Accent { get => _accent; set => SetField(ref _accent, value); }
    public Brush Text { get => _text; set => SetField(ref _text, value); }
    public Brush Muted { get => _muted; set => SetField(ref _muted, value); }
    public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }
}

/// <summary>
/// Settings menu (gear icon): Allgemein · Spiel &amp; Boost · Darstellung · Overlay · Updates · Rechtliches. Every option is persisted to
/// config.json at once and takes effect immediately. Dependencies are enforced here and in <see cref="AppSettings.Sanitize"/>
/// (automatic boost ⇒ automatic detection; automatic installation ⇒ automatic update checks). Safety functions are not
/// options: restore at game end, crash recovery, watchdog and reboot recovery always run.
/// </summary>
public sealed partial class MainViewModel
{
    private const string DetectionOffStatus = "Automatische Spielerkennung ist aus – „Jetzt suchen“ startet sie.";
    public const string TabGeneral = "general", TabGame = "game", TabAppearance = "appearance", TabOverlay = "overlay", TabUpdates = "updates";

    public static readonly IReadOnlyList<string> AccentPresets = new[]
    {
        "#FF2038", "#F97316", "#EAB308", "#22C55E", "#14B8A6", "#06B6D4", "#3B82F6", "#6366F1", "#A855F7", "#EC4899"
    };

    private bool _isSettingsOpen;
    private string _settingsTab = TabGeneral;
    private RelayCommand? _openSettingsCommand, _closeSettingsCommand, _searchNowCommand, _resetSettingsCommand,
        _selectThemeCommand, _selectAccentCommand, _openOverlaySettingsCommand, _selectSettingsTabCommand,
        _captureEmergencyHotkeyCommand, _checkUpdatesNowCommand;
    private bool _resetArmed;
    private bool _autoBoostTriedForCurrentGame;
    private bool _capturingEmergencyHotkey;
    private string _emergencyHotkeyHint = "";

    private AppSettings S => _cfg.Settings;

    public ObservableCollection<ThemeOption> ThemeOptions { get; } = new();
    public IReadOnlyList<string> AccentPresetList => AccentPresets;

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set
        {
            if (!SetField(ref _isSettingsOpen, value) || value) return;
            ResetArmed = false;
            CancelSettingsCaptures();
        }
    }

    public RelayCommand OpenSettingsCommand => _openSettingsCommand ??= new RelayCommand(() => IsSettingsOpen = true);
    public RelayCommand CloseSettingsCommand => _closeSettingsCommand ??= new RelayCommand(() => IsSettingsOpen = false);

    /// <summary>Active section (general | game | appearance | overlay | updates | legal).</summary>
    public string SettingsTab
    {
        get => _settingsTab;
        set
        {
            if (value is not (TabGeneral or TabGame or TabAppearance or TabOverlay or TabUpdates or TabLegal)) return;
            if (SetField(ref _settingsTab, value)) CancelSettingsCaptures();
        }
    }

    public RelayCommand SelectSettingsTabCommand => _selectSettingsTabCommand ??= new RelayCommand(p => { if (p is string t) SettingsTab = t; });

    private void InitializeSettings()
    {
        foreach (var t in ThemeManager.Themes)
        {
            var o = new ThemeOption { Id = t.Id, Name = t.Name, Description = t.Description };
            FillPreview(o, ThemeManager.Resolve(t.Id, S.CustomAccent));
            o.IsSelected = t.Id == ThemeManager.Current.Id;
            ThemeOptions.Add(o);
        }
        // the selection frame follows every theme change (also ones not made through this menu)
        ThemeManager.Changed += () =>
        {
            foreach (var o in ThemeOptions) o.IsSelected = o.Id == ThemeManager.Current.Id;
            OnPropertyChanged(nameof(SelectedThemeId));
            OnPropertyChanged(nameof(IsCustomTheme));
        };

        // updates: an automatically found update is announced like every other notice (Allgemein → Benachrichtigungen)
        Update.AutomaticChecks = S.CheckForUpdates;
        Update.NotifyOnUpdate = true;
        Update.InstallAutomatically = S.AutoInstallUpdates;
        Update.AutoInstallBlocked = () => State is AppState.Boosting or AppState.Restoring || IsBusy;
        Update.UpdateFound += version => ShowToast($"Update {version} verfügbar", "Details über das Update-Symbol oben rechts.", isError: false);
        Update.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(UpdateViewModel.StatusText)) OnPropertyChanged(nameof(UpdateStatusText)); };

        // shortcuts: the overlay capture refuses the emergency-stop combination
        OverlayEditor.ReservedHotkey = () => S.EmergencyStopHotkey;

        // the Run value carries the exe path – rewrite it when the app moved (e.g. per-user ↔ all-users install)
        if (S.StartWithWindows) WindowsAutoStart.Set(true, S.StartMinimizedToTray);
    }

    private static void FillPreview(ThemeOption o, ThemeDefinition def)
    {
        o.Background = PreviewBrush(def, 0x09, 0x09, 0x0B);
        o.Surface = PreviewBrush(def, 0x18, 0x18, 0x1C);
        var accent = new SolidColorBrush(def.Accent);
        accent.Freeze();
        o.Accent = accent;
        o.Text = PreviewBrush(def, 0xF4, 0xF4, 0xF5);
        o.Muted = PreviewBrush(def, 0x52, 0x52, 0x5B);
    }

    private static SolidColorBrush PreviewBrush(ThemeDefinition def, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(ThemeManager.MapFor(def, Color.FromRgb(r, g, b)));
        brush.Freeze();
        return brush;
    }

    private void SaveSettings(string what)
    {
        _cfg.Save();
        Log.Info(Src, "Einstellung geändert: " + what);
    }

    private static string OnOff(bool v) => v ? "an" : "aus";

    // ================================================================== Allgemein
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
            SaveSettings($"Mit Windows starten {OnOff(value)}");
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
            if (S.StartWithWindows) WindowsAutoStart.Set(true, value);   // autostart argument follows
            SaveSettings($"Minimiert im Infobereich starten {OnOff(value)}");
            OnPropertyChanged();
            TrayModeChanged?.Invoke(value);
        }
    }

    /// <summary>The window shows/hides the tray icon accordingly.</summary>
    public event Action<bool>? TrayModeChanged;

    public bool Notifications
    {
        get => S.Notifications;
        set { if (S.Notifications != value) { S.Notifications = value; SaveSettings($"Benachrichtigungen {OnOff(value)}"); OnPropertyChanged(); } }
    }

    // ================================================================== Spiel & Boost
    /// <summary>Line under the radar title (matches the detection setting).</summary>
    public string SearchHintText => S.AutoDetectGame
        ? "Starte das Spiel – 47 FRAMECORE erkennt es automatisch."
        : "Starte das Spiel und klicke dann in den Einstellungen auf „Jetzt suchen“.";

    /// <summary>Search status under the radar – what the detection really does (see GameDetector), nothing invented.</summary>
    public string DetectionStatusText => S.AutoDetectGame
        ? $"Prozesserkennung aktiv · prüft alle {Engine.GameDetector.ActivePollMs / 1000} Sekunden"
        : "Automatische Erkennung aus · „Jetzt suchen“ in den Einstellungen";

    public bool AutoDetectGame
    {
        get => S.AutoDetectGame;
        set
        {
            if (S.AutoDetectGame == value) return;
            S.AutoDetectGame = value;
            if (!value && S.AutoBoostOnGameStart)
            {
                // dependency: without automatic detection nothing could trigger the automatic boost
                S.AutoBoostOnGameStart = false;
                OnPropertyChanged(nameof(AutoBoostOnGameStart));
            }
            SaveSettings($"nanos world automatisch erkennen {OnOff(value)}");
            OnPropertyChanged();
            OnPropertyChanged(nameof(DetectionStatusText));
            OnPropertyChanged(nameof(SearchHintText));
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
            if (value && !S.AutoDetectGame) { OnPropertyChanged(); return; }   // UI disables it; belt and braces
            if (value && !S.AutoBoostConsentGiven)
            {
                // Same consent as START – once, for all automatic boosts. Windows still asks for admin approval each time.
                var owner = Application.Current?.MainWindow;
                if (owner is null || !WarningDialog.Confirm(owner, _cfg, out _, EmergencyGesture.DisplayText, offerLimiter: false)) // limiter opt-in never applies to auto-boost
                {
                    OnPropertyChanged();
                    return;
                }
                S.AutoBoostConsentGiven = true;
            }
            S.AutoBoostOnGameStart = value;
            SaveSettings($"Boost bei Spielstart {OnOff(value)}");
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
        if (!S.AutoBoostOnGameStart || !S.AutoBoostConsentGiven || !S.AutoDetectGame || _autoBoostTriedForCurrentGame) return;
        if (IsOnboardingOpen) return; // retried by RefreshCommands once the onboarding is closed
        if (_emergency.AutoBoostSuspended) return; // after an emergency stop only a manual START boosts again
        if (IsShutdown || IsBusy || State != AppState.Ready || _session is not null || _boostBlockedByUpdate) return;
        if (_game is not { IsReadyForBoost: true } || IsPreflightRunning) return;
        _autoBoostTriedForCurrentGame = true;
        AddLog("Boost bei Spielstart (Einstellung) – nanos world ist bereit.");
        _allowLimiter = false; // the driver limiter needs the explicit opt-in of the start dialog – never on auto-boost
        _ = StartBoostAsync(skipConsent: true);
    }

    public bool ExitAfterGameEnd
    {
        get => S.ExitAfterGameEnd;
        set { if (S.ExitAfterGameEnd != value) { S.ExitAfterGameEnd = value; SaveSettings($"Nach Spielende schließen {OnOff(value)}"); OnPropertyChanged(); } }
    }

    /// <summary>Game exited during a boost: everything is always restored (not an option), then the optional close.</summary>
    private async Task HandleBoostGameExitAsync(bool crash)
    {
        _ = crash; // a crash is restored exactly like a normal exit
        _autoBoostTriedForCurrentGame = false;
        await StopBoostAsync(gameExited: true).ConfigureAwait(true);
        ExitAfterGameEndIfEnabled();
    }

    private void ExitAfterGameEndIfEnabled()
    {
        _autoBoostTriedForCurrentGame = false;
        if (!S.ExitAfterGameEnd || IsShutdown || _session is not null) return;
        AddLog("nanos world beendet – 47 FRAMECORE wird laut Einstellung geschlossen.");
        Post(() => Application.Current?.MainWindow?.Close());
    }

    // ---- Elite emergency stop shortcut
    public string EmergencyHotkeyCaptureText => _capturingEmergencyHotkey ? "Tastenkombination drücken …" : EmergencyGesture.DisplayText;
    public bool IsCapturingEmergencyHotkey => _capturingEmergencyHotkey;
    public string EmergencyHotkeyHint { get => _emergencyHotkeyHint; private set => SetField(ref _emergencyHotkeyHint, value); }

    public RelayCommand CaptureEmergencyHotkeyCommand => _captureEmergencyHotkeyCommand ??= new RelayCommand(() =>
    {
        OverlayEditor.CancelHotkeyCapture();
        _capturingEmergencyHotkey = true;
        EmergencyHotkeyHint = "";
        OnPropertyChanged(nameof(EmergencyHotkeyCaptureText));
        OnPropertyChanged(nameof(IsCapturingEmergencyHotkey));
    });

    /// <summary>True while a shortcut is being recorded in the settings (window routes the keys here).</summary>
    public bool IsSettingsCapturing => _capturingEmergencyHotkey || OverlayEditor.IsCapturing;

    /// <summary>Settings-panel key handling while a shortcut is recorded. True = key consumed.</summary>
    public bool HandleSettingsCaptureKey(ModifierKeys modifiers, Key key)
    {
        if (OverlayEditor.IsCapturing) return OverlayEditor.HandleCaptureKey(modifiers, key);
        if (!_capturingEmergencyHotkey) return false;
        if (key == Key.Escape) { CancelSettingsCaptures(); return true; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return true;
        var g = HotkeyGesture.FromKeyEvent(modifiers, key);
        if (g is null)
        {
            EmergencyHotkeyHint = "Bitte Strg, Alt oder Win mit einer Taste kombinieren (oder eine F-Taste). Strg + Alt ist nicht möglich (AltGr).";
            return true;
        }
        string text = g.Value.ToString();
        if (string.Equals(text, _cfg.Overlay.ToggleHotkey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, _cfg.Overlay.EditHotkey, StringComparison.OrdinalIgnoreCase))
        {
            EmergencyHotkeyHint = "Diese Kombination ist bereits für das Overlay vergeben.";
            return true;
        }
        _capturingEmergencyHotkey = false;
        EmergencyHotkeyHint = "";
        S.EmergencyStopHotkey = text;
        SaveSettings($"Notabschaltung {g.Value.DisplayText}");
        ReRegisterEmergencyHotkey();   // a running boost switches to the new key at once
        OnPropertyChanged(nameof(EmergencyHotkeyCaptureText));
        OnPropertyChanged(nameof(EmergencyHotkeyText));
        OnPropertyChanged(nameof(IsCapturingEmergencyHotkey));
        return true;
    }

    private void CancelSettingsCaptures()
    {
        OverlayEditor.CancelHotkeyCapture();
        if (!_capturingEmergencyHotkey) return;
        _capturingEmergencyHotkey = false;
        EmergencyHotkeyHint = "";
        OnPropertyChanged(nameof(EmergencyHotkeyCaptureText));
        OnPropertyChanged(nameof(IsCapturingEmergencyHotkey));
    }

    // ================================================================== Overlay
    public RelayCommand OpenOverlaySettingsCommand => _openOverlaySettingsCommand ??= new RelayCommand(() =>
    {
        IsSettingsOpen = false;
        OverlayEditor.OpenCommand.Execute(null);
    });

    // ================================================================== Updates
    public bool CheckForUpdates
    {
        get => S.CheckForUpdates;
        set
        {
            if (S.CheckForUpdates == value) return;
            S.CheckForUpdates = value;
            Update.AutomaticChecks = value;
            if (!value && S.AutoInstallUpdates)
            {
                // dependency: automatic installation only acts on automatically found updates
                S.AutoInstallUpdates = false;
                Update.InstallAutomatically = false;
                OnPropertyChanged(nameof(AutoInstallUpdates));
            }
            SaveSettings($"Automatisch nach Updates suchen {OnOff(value)}");
            OnPropertyChanged();
        }
    }

    public bool AutoInstallUpdates
    {
        get => S.AutoInstallUpdates;
        set
        {
            if (S.AutoInstallUpdates == value) return;
            if (value && !S.CheckForUpdates) { OnPropertyChanged(); return; }   // UI disables it; belt and braces
            S.AutoInstallUpdates = value;
            Update.InstallAutomatically = value;
            SaveSettings($"Updates automatisch installieren {OnOff(value)}");
            OnPropertyChanged();
        }
    }

    public string UpdateStatusText => string.IsNullOrWhiteSpace(Update.StatusText) ? $"Installiert: {AppInfo.DisplayVersion}" : Update.StatusText;
    public RelayCommand CheckUpdatesNowCommand => _checkUpdatesNowCommand ??= new RelayCommand(() => _ = Update.CheckAsync(userInitiated: true));

    // ================================================================== Darstellung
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
            if (o.Id == ThemeManager.CustomId) FillPreview(o, ThemeManager.Resolve(o.Id, S.CustomAccent));
        OnPropertyChanged(nameof(CustomAccent));
    }

    // ================================================================== reset
    public bool ResetArmed { get => _resetArmed; private set => SetField(ref _resetArmed, value); }

    /// <summary>First click arms ("Wirklich zurücksetzen?"), second click resets every setting of this menu.</summary>
    public RelayCommand ResetSettingsCommand => _resetSettingsCommand ??= new RelayCommand(() =>
    {
        if (!ResetArmed) { ResetArmed = true; return; }
        ResetArmed = false;
        CancelSettingsCaptures();
        bool trayWas = S.StartMinimizedToTray;
        // the onboarding state is not a preference: a reset must neither repeat nor skip it
        _cfg.Settings = new AppSettings { OnboardingCompleted = S.OnboardingCompleted };
        WindowsAutoStart.Set(false, false);
        Update.AutomaticChecks = S.CheckForUpdates;
        Update.InstallAutomatically = S.AutoInstallUpdates;
        ApplyTheme(S.Theme);
        ReRegisterEmergencyHotkey();
        SaveSettings("Alle Einstellungen zurückgesetzt");
        foreach (var name in new[] { nameof(StartWithWindows), nameof(StartMinimizedToTray), nameof(Notifications), nameof(AutoDetectGame),
                     nameof(AutoBoostOnGameStart), nameof(ExitAfterGameEnd), nameof(CheckForUpdates), nameof(AutoInstallUpdates),
                     nameof(EmergencyHotkeyCaptureText), nameof(EmergencyHotkeyText) })
            OnPropertyChanged(name);
        if (trayWas) TrayModeChanged?.Invoke(false);
        if (S.AutoDetectGame) StartGameSearch();
        ShowToast("Einstellungen zurückgesetzt", "Alle Einstellungen haben wieder ihre Standardwerte.", isError: false);
    });
}
