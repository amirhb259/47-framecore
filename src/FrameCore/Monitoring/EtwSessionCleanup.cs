using Microsoft.Diagnostics.Tracing.Session;
using FrameCore.Adaptive;
using FrameCore.Core;

namespace FrameCore.Monitoring;

/// <summary>
/// Stops real-time ETW sessions of this app that outlived their process. ETW sessions belong to the system, not to the
/// process that created them: after a crash or kill (no Dispose → no StopOnDispose) a session keeps its providers
/// enabled – for the kernel session that means context-switch/DPC/ISR tracing – until reboot. Sessions are not
/// journaled, so the watchdog, the startup crash recovery and <c>--restore-all</c> call this explicitly.
/// Needs administrator rights (otherwise a no-op). Never throws.
/// </summary>
public static class EtwSessionCleanup
{
    private const string Src = "ETW";

    /// <summary>Frame capture session (<see cref="FrameMonitor"/>).</summary>
    public const string FrameSessionName = FrameMonitor.SessionName;

    /// <summary>Kernel scheduler analysis session of the Adaptive Core Engine.</summary>
    public const string KernelSessionName = KernelSchedulerMonitor.SessionName;

    /// <summary>
    /// Stops every stale session of this app: the frame session and – through
    /// <see cref="KernelSchedulerMonitor.StopStaleSessions"/> – the kernel session including its "NT Kernel Logger"
    /// fallback (only when its owner marker proves a dead instance started it). Must only be called when no live
    /// session of this app exists: by the watchdog after the parent died (and no other instance runs), at startup
    /// before monitoring starts, or by the uninstaller's <c>--restore-all</c>.
    /// </summary>
    public static void StopStaleSessions()
    {
        if (!Elevation.IsElevated) return;
        StopSession(FrameSessionName);
        // Sessions of the product before the rebranding (crash of an older version) – only while no older instance runs.
        if (!Mutex.TryOpenExisting(LegacyIdentity.InstanceMutexName, out var legacyApp))
        {
            StopSession(LegacyIdentity.FrameSessionName);
            StopSession(LegacyIdentity.KernelSessionName);
        }
        else legacyApp.Dispose();
        try
        {
            KernelSchedulerMonitor.StopStaleSessions();
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Kernel-ETW-Session konnte nicht geprüft/beendet werden: " + ex.Message);
        }
        // Belt and braces: by name as well, in case the kernel monitor's own cleanup could not run.
        StopSession(KernelSessionName);
    }

    /// <summary>Stops the named session if it exists. True when a session was stopped. Never throws.</summary>
    public static bool StopSession(string sessionName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sessionName) || !Elevation.IsElevated) return false;
            if (!TraceEventSession.GetActiveSessionNames().Contains(sessionName)) return false;
            using var stale = TraceEventSession.GetActiveSession(sessionName);
            if (stale == null) return false;
            stale.Stop(noThrow: true);
            Log.Info(Src, $"Verwaiste ETW-Session '{sessionName}' beendet");
            return true;
        }
        catch (Exception ex)
        {
            // Not fatal: creating a TraceEventSession with the same name restarts an existing one anyway.
            Log.Debug(Src, $"ETW-Session '{sessionName}' konnte nicht geprüft/beendet werden: {ex.Message}");
            return false;
        }
    }
}
