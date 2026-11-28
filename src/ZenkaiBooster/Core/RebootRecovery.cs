using System.IO;
using Microsoft.Win32;

namespace ZenkaiBooster.Core;

/// <summary>Minimal registry surface for the RunOnce value (injectable for tests). Implementations may throw.</summary>
public interface IRunOnceRegistry
{
    string? GetValue(string name);
    void SetValue(string name, string data);
    void DeleteValue(string name);
}

/// <summary>HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce of the current user.</summary>
public sealed class HkcuRunOnceRegistry : IRunOnceRegistry
{
    public const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";

    public string? GetValue(string name)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public void SetValue(string name, string data)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true)
                                ?? throw new IOException("RunOnce-Schlüssel nicht verfügbar.");
        key.SetValue(name, data, RegistryValueKind.String);
    }

    public void DeleteValue(string name)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>
/// Reboot recovery: while the change journal holds pending entries, HKCU\…\RunOnce carries
/// <c>"47ZenkaiBoosterRecovery" = "&lt;exe&gt;" --restore-all --at-logon</c>. After an unexpected reboot (power loss, bluescreen,
/// forced restart) Windows runs it once at the next logon, which reverts whatever the journal still holds – also when the
/// user does not start the app. The value is removed as soon as the journal becomes empty (complete restore, by the app,
/// its watchdog or the recovery run itself) and re-registered by a recovery run that could not finish.
/// <para>
/// Windows deletes a RunOnce value before running it, so the recovery run never sees its own value. The journal calls
/// <see cref="OnPendingStateChanged"/> under its cross-process file lock on every empty ↔ non-empty transition, so app,
/// watchdog and recovery run cannot interleave register/remove in the wrong order. Never throws.
/// </para>
/// </summary>
public sealed class RebootRecovery
{
    private const string Src = "RebootRecovery";

    /// <summary>Name of the RunOnce value.</summary>
    public const string ValueName = "47ZenkaiBoosterRecovery";

    /// <summary>The existing headless "restore everything" argument of App.xaml.cs.</summary>
    public const string RestoreAllArgument = "--restore-all";

    /// <summary>Marks the run started by Windows at logon: only this run may ask for elevation (UAC) itself.</summary>
    public const string AtLogonArgument = "--at-logon";

    private readonly IRunOnceRegistry _registry;
    private readonly string? _command;
    private readonly object _sync = new();

    /// <param name="registry">RunOnce store (HKCU in production).</param>
    /// <param name="command">Complete command line to register; null/invalid = registration disabled (logged).</param>
    public RebootRecovery(IRunOnceRegistry registry, string? command)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _command = string.IsNullOrWhiteSpace(command) ? null : command;
    }

    /// <summary>The command written to RunOnce (null when no valid self path is known).</summary>
    public string? Command => _command;

    private static readonly Lazy<RebootRecovery> DefaultInstance = new(() =>
        new RebootRecovery(new HkcuRunOnceRegistry(), BuildSelfCommand()));

    /// <summary>Production instance (HKCU, this executable).</summary>
    public static RebootRecovery Default => DefaultInstance.Value;

    /// <summary>
    /// <c>"&lt;exe&gt;" [args] --restore-all --at-logon</c> for a fully qualified program path without quotes; null otherwise
    /// (never registers something Windows would misparse).
    /// </summary>
    public static string? BuildCommand(string? fileName, string? leadingArguments = null)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('"')) return null;
        bool qualified;
        try { qualified = Path.IsPathFullyQualified(fileName); }
        catch (ArgumentException) { qualified = false; }
        if (!qualified) return null;
        string lead = string.IsNullOrWhiteSpace(leadingArguments) ? "" : leadingArguments.Trim() + " ";
        return $"\"{fileName}\" {lead}{RestoreAllArgument} {AtLogonArgument}";
    }

    private static string? BuildSelfCommand()
    {
        try
        {
            // dotnet-hosted debug runs: "dotnet.exe" "<app.dll>" …
            if (!Elevation.TryBuildSelfLaunch("", out string file, out string args)) return null;
            return BuildCommand(file, args);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Journal callback: pending entries exist → register; journal empty → remove.</summary>
    public void OnPendingStateChanged(bool hasPendingEntries) => Sync(hasPendingEntries);

    /// <summary>Brings the RunOnce value in line with the journal state. Idempotent. Returns false on a registry error.</summary>
    public bool Sync(bool hasPendingEntries) => hasPendingEntries ? Register() : Unregister();

    /// <summary>Writes the value unless it is already present with the same command.</summary>
    public bool Register()
    {
        lock (_sync)
        {
            if (_command is null)
            {
                Log.Warn(Src, "Programmpfad unbekannt – Wiederherstellung nach Neustart kann nicht vorgemerkt werden.");
                return false;
            }
            try
            {
                if (string.Equals(_registry.GetValue(ValueName), _command, StringComparison.Ordinal)) return true;
                _registry.SetValue(ValueName, _command);
                Log.Info(Src, "Wiederherstellung nach unerwartetem Neustart vorgemerkt (RunOnce).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "RunOnce-Eintrag konnte nicht geschrieben werden – Wiederherstellung erfolgt beim nächsten App-Start", ex);
                return false;
            }
        }
    }

    /// <summary>Removes the value if present.</summary>
    public bool Unregister()
    {
        lock (_sync)
        {
            try
            {
                if (_registry.GetValue(ValueName) is null) return true;
                _registry.DeleteValue(ValueName);
                Log.Info(Src, "Alle Änderungen zurückgesetzt – Wiederherstellung nach Neustart nicht mehr nötig (RunOnce entfernt).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "RunOnce-Eintrag konnte nicht entfernt werden", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// True when at least one of the remaining entries can only be reverted with administrator rights. Without admin
    /// rights the app can restore: OneDrive relaunch (ProcessClosed, must even run un-elevated), Radeon Chill (ADLX, user
    /// level) and HKCU registry values. Everything else (services, power plan/settings, process changes of elevated
    /// processes) needs elevation. Unknown kinds count as "needs admin" (fail safe: rather one UAC prompt than a change
    /// that stays forever).
    /// </summary>
    public static bool NeedsElevation(IEnumerable<JournalEntry> remaining)
    {
        if (remaining is null) return false;
        foreach (JournalEntry e in remaining)
        {
            if (e is null) continue;
            switch (e.Kind)
            {
                case ChangeKinds.ProcessClosed:
                case ChangeKinds.AdlxChill:
                    continue;
                case ChangeKinds.RegistryValue when string.Equals(e.Get("hive"), "HKCU", StringComparison.OrdinalIgnoreCase):
                    continue;
                default:
                    return true;
            }
        }
        return false;
    }
}
