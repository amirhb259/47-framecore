using System.Windows.Input;
using FrameCore.Core;
using FrameCore.Overlay;

namespace FrameCore.ViewModels;

/// <summary>
/// Global emergency stop (default Strg + Umschalt + F12, Einstellungen → Spiel &amp; Boost): ends the whole boost – every
/// optimization, every running experiment, ELITE, limiter – and restores all changes through the same path as STOP.
/// <list type="bullet">
/// <item>System-wide via RegisterHotKey (documented Win32 API, no keyboard hook, nothing injected): works while playing,
/// with the window minimized or in the notification area. Registered only while a boost runs.</item>
/// <item>One trigger per boost: further presses are ignored until the restore is finished (latch), so there are no
/// double stops and no race with STOP, game exit or a running start.</item>
/// <item>During the start the start is cancelled (cancellation token) and restored; afterwards the regular stop runs.
/// Experiments end with the session – the restore reverts their changes like every other journaled change.</item>
/// <item>No automatic re-activation: the automatic boost and the elevated auto-start stay off until the user starts a boost
/// again (START or a new app start).</item>
/// </list>
/// </summary>
public sealed partial class MainViewModel
{
    private GlobalHotkeys? _emergencyHotkeys;
    private readonly EmergencyStopGate _emergency = new();
    private CancellationTokenSource? _startCts;
#if DEBUG
    // the emergency stop self-test drives the real hotkey against the design preview's simulated boost
    private static readonly bool PreviewRegistersEmergencyKey = Environment.GetEnvironmentVariable("ZB_UI_EMERGENCY_SELFTEST") == "run";
#else
    private const bool PreviewRegistersEmergencyKey = false;
#endif

    /// <summary>Emergency stop shortcut (falls back to the default when the stored value is invalid).</summary>
    public HotkeyGesture EmergencyGesture =>
        HotkeyGesture.TryParse(_cfg.Settings.EmergencyStopHotkey, out var g) ? g : new HotkeyGesture(ModifierKeys.Control | ModifierKeys.Shift, Key.F12);

    /// <summary>Raised on the UI thread after an emergency stop (title, message) – the window shows it in the notification
    /// area when it is hidden there.</summary>
    public event Action<string, string>? BackgroundNotice;

    /// <summary>The emergency stop is registered exactly while a boost runs (and during its restore, where presses are
    /// ignored). Called from the State setter; idempotent.</summary>
    private void SyncEmergencyHotkey()
    {
        bool want = !IsShutdown && (!_isDesignPreview || PreviewRegistersEmergencyKey) && State is AppState.Boosting or AppState.Restoring;
        if (want == (_emergencyHotkeys is not null)) return;
        if (want) RegisterEmergencyHotkey();
        else DisposeEmergencyHotkey();
    }

    private void RegisterEmergencyHotkey()
    {
        try
        {
            _emergencyHotkeys ??= new GlobalHotkeys();
            if (!_emergencyHotkeys.TryRegister(EmergencyGesture, OnEmergencyHotkey, out string? error))
                AddLog($"Notabschaltung {EmergencyGesture.DisplayText} nicht registrierbar ({error}) – STOP setzt alles zurück.");
            else
                Log.Info(Src, $"Notabschaltung {EmergencyGesture.DisplayText} bereit.");
        }
        catch (Exception ex) { Log.Warn(Src, "Notabschaltung nicht registrierbar", ex); }
    }

    private void DisposeEmergencyHotkey()
    {
        try { _emergencyHotkeys?.Dispose(); } catch (Exception ex) { Log.Debug(Src, "Notabschaltung: " + ex.Message); }
        _emergencyHotkeys = null;
    }

    /// <summary>Shortcut changed in the settings: a running boost switches to the new key at once.</summary>
    private void ReRegisterEmergencyHotkey()
    {
        if (_emergencyHotkeys is null) return;
        DisposeEmergencyHotkey();
        SyncEmergencyHotkey();
    }

    private void OnEmergencyHotkey() => TriggerEmergencyStop("Tastenkürzel");

    /// <summary>Ends the whole boost and restores everything. Returns false when there is nothing to stop or it already
    /// runs. UI thread.</summary>
    internal bool TriggerEmergencyStop(string source)
    {
        if (IsShutdown) return false;
        var action = _emergency.Trigger(boosting: State is AppState.Boosting or AppState.Restoring,
            restoring: State == AppState.Restoring, starting: _startWork is not null);
        if (action == EmergencyAction.Ignore)
        {
            Log.Info(Src, "Notabschaltung: nichts zu tun oder bereits ausgelöst – ignoriert.");
            return false;
        }

        _autoBoostTriedForCurrentGame = true;  // no automatic re-activation after an emergency stop
        _autoStartConsumed = true;             // an elevated relaunch must not start the boost again
        Log.Warn(Src, $"NOTABSCHALTUNG ({source}) – der Boost wird beendet, alle Änderungen werden zurückgesetzt.");
        AddLog($"NOTABSCHALTUNG ({EmergencyGesture.DisplayText}) – alle Optimierungen werden beendet und zurückgesetzt.");

        if (action == EmergencyAction.CancelStart)
        {
            // still starting: cancel the start; StartBoostAsync restores what was applied and ends in the idle state
            try { _startCts?.Cancel(); } catch (ObjectDisposedException) { }
            AddLog("Der Start wird abgebrochen.");
            return true;
        }
        _ = StopBoostAsync(gameExited: false);
        return true;
    }

    /// <summary>Called once the boost has ended (any path): re-arms the latch for the next boost and reports an emergency
    /// stop.</summary>
    private void CompleteEmergencyStopIfRequested(RestoreReport? report)
    {
        if (!_emergency.OnBoostEnded()) return;
        bool ok = report is { Failed: 0 };
        string title = ok ? "Notabschaltung ausgeführt" : "Notabschaltung – Wiederherstellung unvollständig";
        string message = ok
            ? "Der Boost wurde beendet und alle Änderungen wurden zurückgesetzt. Automatische Boosts bleiben aus, bis du wieder START drückst oder 47 FRAMECORE neu startest."
            : "Der Boost wurde beendet. Nicht alle Änderungen ließen sich zurücksetzen – sie werden beim nächsten Start erneut versucht.";
        ShowToast(title, message, isError: !ok);
        // Windows notification while the window is hidden: like the toasts, info only with "Benachrichtigungen" on, errors always
        if (!ok || _cfg.Settings.Notifications) BackgroundNotice?.Invoke(title, message);
    }
}
