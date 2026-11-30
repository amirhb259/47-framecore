namespace FrameCore.ViewModels;

/// <summary>What a press of the emergency stop does in the current boost state.</summary>
public enum EmergencyAction
{
    /// <summary>Nothing to stop (no boost), already restoring, or already triggered for this boost.</summary>
    Ignore,
    /// <summary>The boost is still starting: cancel the start; it restores what was applied.</summary>
    CancelStart,
    /// <summary>The boost runs: stop it and restore everything (same path as STOP).</summary>
    Stop
}

/// <summary>
/// State of the global emergency stop, separated from the view model so the rules are unit-tested: one trigger per boost
/// (thread-safe latch – repeated presses, key repeat and races with STOP/game exit never stop twice), no trigger while a
/// restore already runs, and no automatic re-activation afterwards (automatic boost and elevated auto-start stay off until
/// the user starts a boost by hand).
/// </summary>
public sealed class EmergencyStopGate
{
    private int _latch;

    /// <summary>The current boost ends by emergency stop (report it when the restore is done).</summary>
    public bool Requested { get; private set; }

    /// <summary>Set by an emergency stop; only a manual START clears it.</summary>
    public bool AutoBoostSuspended { get; private set; }

    public EmergencyAction Trigger(bool boosting, bool restoring, bool starting)
    {
        if (!boosting || restoring) return EmergencyAction.Ignore;
        if (Interlocked.Exchange(ref _latch, 1) == 1) return EmergencyAction.Ignore;
        Requested = true;
        AutoBoostSuspended = true;
        return starting ? EmergencyAction.CancelStart : EmergencyAction.Stop;
    }

    /// <summary>A new boost starts. A manual start re-enables the automatic boost.</summary>
    public void OnBoostStarting(bool manual)
    {
        if (manual) AutoBoostSuspended = false;
        Requested = false;
        Volatile.Write(ref _latch, 0);
    }

    /// <summary>The boost has ended (any path). Re-arms the latch; true when it ended by emergency stop.</summary>
    public bool OnBoostEnded()
    {
        Volatile.Write(ref _latch, 0);
        bool requested = Requested;
        Requested = false;
        return requested;
    }
}
