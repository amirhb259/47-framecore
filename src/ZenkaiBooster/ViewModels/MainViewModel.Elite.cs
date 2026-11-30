using System.Windows.Input;
using ZenkaiBooster.Core;
using ZenkaiBooster.Overlay;

namespace ZenkaiBooster.ViewModels;

/// <summary>
/// ELITE SYSTEM MODE in the unified boost: there is no separate activation any more – the session includes it automatically
/// (consent in the single start dialog) when this PC qualifies. This part shows its state and owns the emergency hotkey.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>System-wide emergency stop of the Elite mode (RegisterHotKey, no keyboard hook) – Einstellungen → Spiel & Boost.</summary>
    public HotkeyGesture EliteEmergencyGesture =>
        HotkeyGesture.TryParse(_cfg.Settings.EliteEmergencyHotkey, out var g) ? g : new HotkeyGesture(ModifierKeys.Control | ModifierKeys.Shift, Key.F12);

    private GlobalHotkeys? _eliteHotkeys;
    private bool _eliteActive;
    private string _eliteStatusText = "Wird beim Start geprüft";
    private string _eliteDetailText = "Tiefere Systemoptimierung – wird beim Boost automatisch einbezogen, wenn dieser PC profitiert. " +
                                      "Notabschaltung per Tastenkürzel (Einstellungen → Spiel & Boost).";

    public bool EliteActive
    {
        get => _eliteActive;
        private set
        {
            if (_eliteActive == value) return;
            _eliteActive = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Full explanation / last reason (tooltip).</summary>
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

    private void OnEliteChanged(bool active)
    {
        void Apply()
        {
            bool wasActive = EliteActive;
            EliteActive = active;
            if (active)
            {
                EliteStatusText = "Aktiv";
                EliteDetailText = "Elite-Maßnahmen werden einzeln per A/B/A gemessen und nur bei messbarem Vorteil behalten. " +
                                  $"Notabschaltung: {EliteEmergencyGesture.DisplayText}.";
                RegisterEliteHotkey();
            }
            else
            {
                EliteStatusText = wasActive ? "Abgeschaltet" : "Nicht einbezogen";
                DisposeEliteHotkey();
            }
        }
        if (_dispatcher.CheckAccess()) Apply();
        else _dispatcher.BeginInvoke(Apply);
    }

    /// <summary>Resets the Elite display for a new boost / after the boost.</summary>
    private void ResetEliteDisplay()
    {
        DisposeEliteHotkey();
        EliteActive = false;
        EliteStatusText = "Wird beim Start geprüft";
    }

    private void RegisterEliteHotkey()
    {
        try
        {
            _eliteHotkeys ??= new GlobalHotkeys();
            if (!_eliteHotkeys.TryRegister(EliteEmergencyGesture, EliteEmergencyStop, out string? error))
                AddLog($"Notabschaltung {EliteEmergencyGesture.DisplayText} nicht registrierbar ({error}) – STOP setzt alles zurück.");
        }
        catch (Exception ex) { Log.Warn("UI", "Elite-Notabschaltung nicht registrierbar", ex); }
    }

    private void EliteEmergencyStop()
    {
        var session = _session;
        if (session is null || !session.EliteActive) return;
        Log.Warn("UI", "ELITE-NOTABSCHALTUNG per Tastenkürzel ausgelöst.");
        _ = Task.Run(() => session.DeactivateElite("Notabschaltung per Tastenkürzel."));
        AddLog("ELITE-NOTABSCHALTUNG – alle Elite-Änderungen werden sofort zurückgenommen; der übrige Boost läuft weiter.");
    }

    private void DisposeEliteHotkey()
    {
        try { _eliteHotkeys?.Dispose(); } catch (Exception ex) { Log.Debug("UI", "Elite-Hotkey: " + ex.Message); }
        _eliteHotkeys = null;
    }
}
