using System.Windows;
using System.Windows.Input;
using ZenkaiBooster.Core;
using ZenkaiBooster.Engine;
using ZenkaiBooster.Overlay;
using ZenkaiBooster.UI;

namespace ZenkaiBooster.ViewModels;

/// <summary>ELITE SYSTEM MODE: activation with explicit confirmation, status, deactivation and emergency hotkey.</summary>
public sealed partial class MainViewModel
{
    /// <summary>System-wide emergency stop of the Elite mode (RegisterHotKey, no keyboard hook) – Einstellungen → Spiel & Boost.</summary>
    public HotkeyGesture EliteEmergencyGesture =>
        HotkeyGesture.TryParse(_cfg.Settings.EliteEmergencyHotkey, out var g) ? g : new HotkeyGesture(ModifierKeys.Control | ModifierKeys.Shift, Key.F12);

    private RelayCommand? _eliteCommand;
    private GlobalHotkeys? _eliteHotkeys;
    private bool _eliteActive;
    private bool _eliteBusy;
    private string _eliteStatusText = "Aus";
    private string _eliteDetailText = "Tiefgreifende Systemoptimierung – nur nach ausdrücklicher Bestätigung, jederzeit umkehrbar. Notabschaltung per Tastenkürzel (Einstellungen → Spiel & Boost).";

    public RelayCommand EliteCommand => _eliteCommand ??= new RelayCommand(() => _ = ToggleEliteAsync(),
        () => State == AppState.Boosting && !IsBusy && !_eliteBusy && _session is not null);

    public bool EliteActive
    {
        get => _eliteActive;
        private set
        {
            if (_eliteActive == value) return;
            _eliteActive = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EliteButtonText));
        }
    }

    public string EliteButtonText => _eliteActive ? "Beenden" : "Aktivieren";

    /// <summary>Full explanation / last reason (tooltip of the compact Elite row).</summary>
    public string EliteDetailText
    {
        get => _eliteDetailText;
        private set { if (_eliteDetailText != value) { _eliteDetailText = value; OnPropertyChanged(); } }
    }

    public string EliteStatusText
    {
        get => _eliteStatusText;
        private set { if (_eliteStatusText != value) { _eliteStatusText = value; OnPropertyChanged(); } }
    }

    private async Task ToggleEliteAsync()
    {
        var session = _session;
        if (session is null || _eliteBusy) return;
        _eliteBusy = true;
        EliteCommand.RaiseCanExecuteChanged();
        try
        {
            if (session.EliteActive)
            {
                await Task.Run(() => session.DeactivateElite("Elite-Modus vom Benutzer ausgeschaltet.")).ConfigureAwait(true);
                AddLog("ELITE SYSTEM MODE ausgeschaltet – Elite-Änderungen zurückgenommen.");
                return;
            }

            EliteStatusText = "Prüfe System …";
            var readiness = await Task.Run(session.ProbeElite).ConfigureAwait(true);
            if (!readiness.CanActivate)
            {
                string why = readiness.BlockReason ?? "Auf diesem System ist keine Elite-Maßnahme anwendbar.";
                EliteStatusText = "Nicht verfügbar";
                EliteDetailText = why;
                AddLog("ELITE SYSTEM MODE nicht aktivierbar: " + why);
                return;
            }

            var owner = Application.Current?.MainWindow;
            if (owner is null || !WarningDialog.ConfirmElite(owner, readiness, EliteEmergencyGesture.DisplayText))
            {
                EliteStatusText = "Aus";
                return;
            }
            // The modal dialog pumps messages: the boost may have ended or the session changed meanwhile.
            if (!ReferenceEquals(_session, session) || State != AppState.Boosting || !session.ActivateElite())
            {
                EliteStatusText = "Aus";
                return;
            }
            int n = readiness.Measures.Count(m => m.Available);
            AddLog($"ELITE SYSTEM MODE aktiviert – {n} Maßnahme(n) werden per A/B/A geprüft. Notabschaltung: {EliteEmergencyGesture.DisplayText}.");
        }
        catch (Exception ex)
        {
            Log.Error("UI", "Elite-Modus konnte nicht umgeschaltet werden", ex);
            EliteStatusText = "Fehler";
            EliteDetailText = ex.Message;
        }
        finally
        {
            _eliteBusy = false;
            EliteCommand.RaiseCanExecuteChanged();
        }
    }

    private void OnEliteChanged(bool active)
    {
        void Apply()
        {
            EliteActive = active;
            if (active)
            {
                EliteStatusText = "Aktiv · Notabschaltung " + EliteEmergencyGesture.DisplayText;
                EliteDetailText = "Elite-Maßnahmen werden einzeln per A/B/A gemessen und nur bei messbarem Vorteil behalten. " +
                                  $"Notabschaltung: {EliteEmergencyGesture.DisplayText}.";
                RegisterEliteHotkey();
            }
            else
            {
                EliteStatusText = "Aus";
                DisposeEliteHotkey();
            }
            EliteCommand.RaiseCanExecuteChanged();
        }
        if (_dispatcher.CheckAccess()) Apply();
        else _dispatcher.BeginInvoke(Apply);
    }

    private void RegisterEliteHotkey()
    {
        try
        {
            _eliteHotkeys ??= new GlobalHotkeys();
            if (!_eliteHotkeys.TryRegister(EliteEmergencyGesture, EliteEmergencyStop, out string? error))
                AddLog($"Notabschaltung {EliteEmergencyGesture.DisplayText} nicht registrierbar ({error}) – Elite-Modus über die Schaltfläche beenden.");
        }
        catch (Exception ex) { Log.Warn("UI", "Elite-Notabschaltung nicht registrierbar", ex); }
    }

    private void EliteEmergencyStop()
    {
        var session = _session;
        if (session is null || !session.EliteActive) return;
        Log.Warn("UI", "ELITE-NOTABSCHALTUNG per Tastenkürzel ausgelöst.");
        _ = Task.Run(() => session.DeactivateElite("Notabschaltung per Tastenkürzel."));
        AddLog("ELITE-NOTABSCHALTUNG – alle Elite-Änderungen werden sofort zurückgenommen.");
    }

    private void DisposeEliteHotkey()
    {
        try { _eliteHotkeys?.Dispose(); } catch (Exception ex) { Log.Debug("UI", "Elite-Hotkey: " + ex.Message); }
        _eliteHotkeys = null;
    }
}
