using FrameCore.Core;

namespace FrameCore.ViewModels;

/// <summary>
/// First-launch onboarding: shown instead of the dashboard while <see cref="AppSettings.IsOnboardingPending"/> (very first
/// start of this Windows user, until „47 FRAMECORE STARTEN“ is clicked) and on request from Einstellungen → Allgemein.
/// While it is open no optimization runs: START, fixes, the automatic boost and the elevated auto-start are held back
/// (game detection and the read-only system check keep running, so the dashboard is current afterwards).
/// </summary>
public sealed partial class MainViewModel
{
    private OnboardingViewModel? _onboarding;
    private RelayCommand? _showOnboardingCommand;
    private bool _onboardingIsPreview;

    /// <summary>The open onboarding, null when closed.</summary>
    public OnboardingViewModel? Onboarding
    {
        get => _onboarding;
        private set
        {
            if (!SetField(ref _onboarding, value)) return;
            OnPropertyChanged(nameof(IsOnboardingOpen));
            ShowOnboardingCommand.RaiseCanExecuteChanged();
            // closed: anything held back (automatic boost on an already running game) may continue now
            if (value is null) RefreshCommands();
        }
    }

    public bool IsOnboardingOpen => _onboarding is not null;

    /// <summary>Einstellungen → Allgemein → „Einführung erneut anzeigen“ (not during a boost: the dashboard and STOP must
    /// stay reachable while changes are active).</summary>
    public RelayCommand ShowOnboardingCommand => _showOnboardingCommand ??= new RelayCommand(() =>
    {
        IsSettingsOpen = false;
        OpenOnboarding(S.IsOnboardingPending ? OnboardingMode.FirstRun : OnboardingMode.Review);
    }, () => !IsOnboardingOpen && !HasActiveSession && State is not (AppState.Boosting or AppState.Restoring));

    /// <summary>Called once from the constructor: the very first start shows the onboarding instead of the dashboard.</summary>
    private void OpenOnboardingIfPending()
    {
        if (!S.IsOnboardingPending) return;
        Log.Info(Src, "Erster Start – Einführung wird angezeigt.");
        OpenOnboarding(OnboardingMode.FirstRun);
    }

    private void OpenOnboarding(OnboardingMode mode, bool preview = false)
    {
        if (IsOnboardingOpen || IsShutdown) return;
        _onboardingIsPreview = preview;
        Onboarding = new OnboardingViewModel(mode, CompleteOnboarding, CloseOnboarding, OpenUrl);
    }

    /// <summary>„47 FRAMECORE STARTEN“: persists the completion (first run; atomic config write) and shows the dashboard.</summary>
    private void CompleteOnboarding()
    {
        if (_onboarding is null) return;
        if (_onboardingIsPreview)
        {
            AddLog("Design-Vorschau – Abschluss der Einführung wird nicht gespeichert.");
        }
        else if (S.OnboardingCompleted != true)
        {
            S.OnboardingCompleted = true;
            if (_cfg.Save())
            {
                Log.Info(Src, "Einführung abgeschlossen.");
            }
            else
            {
                // The dashboard opens anyway; the next start shows the onboarding again because config.json still says so.
                Log.Warn(Src, "Einführung abgeschlossen, aber config.json konnte nicht gespeichert werden.");
                ShowToast("Einstellung nicht gespeichert", "Der Abschluss der Einführung konnte nicht gespeichert werden – Details im Log.", isError: true);
            }
        }
        Onboarding = null;
    }

    private void CloseOnboarding() => Onboarding = null;

    /// <summary>START / fixes / automatic boosts are held back while the onboarding is open.</summary>
    private bool BlockedByOnboarding(string what)
    {
        if (!IsOnboardingOpen) return false;
        AddLog($"{what} nicht ausgeführt – die Einführung ist noch geöffnet.");
        return true;
    }

#if DEBUG
    /// <summary>DEBUG design preview / screenshots: opens the onboarding on the given page; finishing never saves.</summary>
    internal void OpenOnboardingPreview(int page, bool expandCards, OnboardingMode mode)
    {
        OpenOnboarding(mode, preview: true);
        if (_onboarding is null) return;
        _onboardingIsPreview = true; // also when the real first-run onboarding was already open: the preview never saves
        _onboarding.JumpToPageForPreview(page);
        if (!expandCards) return;
        foreach (var r in _onboarding.Requirements) r.IsExpanded = true;
        if (_onboarding.Diagnostics.Count > 0) _onboarding.Diagnostics[0].IsExpanded = true;
    }
#endif
}
