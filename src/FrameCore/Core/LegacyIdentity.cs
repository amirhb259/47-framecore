using System.IO;

namespace FrameCore.Core;

/// <summary>
/// Names of the product before the rebranding (≤ 2.5.0 "47 ZENKAI BOOSTER"). They are still needed so existing
/// installations migrate safely: older update helpers, Windows entries (Run/RunOnce), ETW sessions and the data folder of an
/// older version must keep working or be cleaned up. Never used for new artifacts.
/// </summary>
public static class LegacyIdentity
{
    public const string ProductName = "47 ZENKAI BOOSTER";
    public const string DataDirName = "47ZenkaiBooster";
    /// <summary>Compatibility launcher next to 47FrameCore.exe (older update helpers, Run/RunOnce entries start this name).</summary>
    public const string ExeName = "47ZenkaiBooster.exe";
    public const string ProcessName = "47ZenkaiBooster";
    public const string InstanceMutexName = @"Local\47ZenkaiBooster.App";
    public const string RunValueName = "47ZenkaiBooster";
    public const string RunOnceValueName = "47ZenkaiBoosterRecovery";
    public const string FrameSessionName = "47ZenkaiBooster-Frames";
    public const string KernelSessionName = "47ZenkaiBooster-Kernel";
    public const string GitHubRepo = "47-zenkai-booster";
    /// <summary>Installer asset name older clients (≤ 2.5.0) require in the signed manifest.</summary>
    public const string InstallerAssetName = "47ZenkaiBooster-Setup-x64.exe";

    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataDirName);

    /// <summary>Files copied from the old data folder (only when missing in the new one – never overwritten).</summary>
    internal static readonly string[] CopiedFiles =
    {
        "config.json", "update-version-floor.json", "gpu_preference_backup.json", "update-cache.json"
    };

    private const string MigratedMarker = "migrated-from-47ZenkaiBooster.txt";

    /// <summary>
    /// One-time migration of the old data folder into <see cref="AppPaths.DataDir"/>: settings, the update downgrade floor
    /// and the GPU preference backup are copied when missing; pending journal entries are moved entry by entry (written to
    /// the new journal before they are removed from the old one – a crash in between leaves an entry in both, which is
    /// harmless because restore handlers are idempotent). Session CSVs are copied. The old folder itself stays (an older
    /// update helper may still be using its rollback copy and health marker). Runs only non-elevated: an elevated process
    /// never reads from a user-writable folder of an older product. Never throws.
    /// </summary>
    /// <param name="openJournal">(path, guard root) → journal; the guard root makes elevated writes junction-safe.</param>
    public static void MigrateDataDir(Func<string, string, IChangeJournal> openJournal) =>
        MigrateDataDir(DataDir, AppPaths.DataDir, Elevation.IsElevated, openJournal);

    internal static void MigrateDataDir(string legacyDir, string newDir, bool elevated, Func<string, string, IChangeJournal> openJournal)
    {
        try
        {
            if (!Directory.Exists(legacyDir)) return;
            if (IsReparsePoint(legacyDir) || IsReparsePoint(newDir))
            {
                Log.Warn("Migration", "Datenordner ist eine Verknüpfung – keine automatische Übernahme.");
                return;
            }

            // Journal: on every start while the old one still has entries (e.g. an older version crashed). Also elevated
            // (e.g. --restore-all of an admin uninstall): both journals are written through the junction guard, each pinned
            // against its own data folder. Entries go to the new journal first, then leave the old one.
            if (elevated)
            {
                using var pin = DataDirGuard.Pin(legacyDir, legacyDir, log: true);
                if (pin is null) return;
            }
            int moved = MoveJournalEntries(Path.Combine(legacyDir, "journal.json"), legacyDir, openJournal,
                Path.Combine(newDir, "journal.json"), newDir);
            if (moved > 0) Log.Warn("Migration", $"{moved} offene Änderung(en) aus dem alten Journal übernommen – sie werden wiederhergestellt.");

            // Files are copied non-elevated only: an elevated process never copies from a user-writable folder.
            if (elevated) return;
            Directory.CreateDirectory(newDir);
            if (File.Exists(Path.Combine(newDir, MigratedMarker))) return;

            int copied = 0;
            foreach (string name in CopiedFiles)
            {
                string src = Path.Combine(legacyDir, name), dst = Path.Combine(newDir, name);
                if (!File.Exists(src) || File.Exists(dst) || IsReparsePoint(src)) continue;
                File.Copy(src, dst, overwrite: false);
                copied++;
            }
            string oldSessions = Path.Combine(legacyDir, "sessions");
            if (Directory.Exists(oldSessions) && !IsReparsePoint(oldSessions))
            {
                string newSessions = Path.Combine(newDir, "sessions");
                Directory.CreateDirectory(newSessions);
                foreach (string f in Directory.EnumerateFiles(oldSessions, "session-*.csv"))
                {
                    string dst = Path.Combine(newSessions, Path.GetFileName(f));
                    if (!File.Exists(dst) && !IsReparsePoint(f)) { File.Copy(f, dst); copied++; }
                }
            }
            File.WriteAllText(Path.Combine(newDir, MigratedMarker),
                $"Übernommen aus {legacyDir} am {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({copied} Datei(en)).");
            Log.Info("Migration", $"Daten aus „{ProductName}“ übernommen: {copied} Datei(en) – Einstellungen bleiben erhalten.");
        }
        catch (Exception ex)
        {
            Log.Warn("Migration", "Übernahme des alten Datenordners unvollständig – wird beim nächsten Start erneut versucht", ex);
        }
    }

    private static int MoveJournalEntries(string legacyJournalPath, string legacyRoot, Func<string, string, IChangeJournal> openJournal,
        string newJournalPath, string newRoot)
    {
        if (!File.Exists(legacyJournalPath) || IsReparsePoint(legacyJournalPath)) return 0;
        IChangeJournal legacy = openJournal(legacyJournalPath, legacyRoot);
        if (!legacy.HasPendingEntries) return 0;
        IChangeJournal target = openJournal(newJournalPath, newRoot);
        int n = 0;
        foreach (var e in legacy.Entries.ToList())
        {
            target.Record(e.Kind, e.Description, new Dictionary<string, string>(e.Data)); // write-ahead into the new journal first
            legacy.Remove(e.Id);
            n++;
        }
        return n;
    }

    private static bool IsReparsePoint(string path)
    {
        try { return File.Exists(path) || Directory.Exists(path) ? (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 : false; }
        catch { return true; }
    }

    /// <summary>Removes the Run (autostart) and RunOnce (reboot recovery) values of the old product name. Never throws.</summary>
    public static void RemoveLegacyWindowsEntries(out bool hadAutostart)
    {
        hadAutostart = false;
        try
        {
            using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (run?.GetValue(RunValueName) != null)
            {
                hadAutostart = true;
                run.DeleteValue(RunValueName, throwOnMissingValue: false);
                Log.Info("Migration", "Alter Autostart-Eintrag entfernt.");
            }
        }
        catch (Exception ex) { Log.Debug("Migration", "Alter Autostart-Eintrag nicht entfernbar: " + ex.Message); }
        try
        {
            using var once = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce", writable: true);
            if (once?.GetValue(RunOnceValueName) != null)
            {
                once.DeleteValue(RunOnceValueName, throwOnMissingValue: false);
                Log.Info("Migration", "Alter Wiederherstellungs-Eintrag (RunOnce) entfernt – offene Änderungen stehen im neuen Journal.");
            }
        }
        catch (Exception ex) { Log.Debug("Migration", "Alter RunOnce-Eintrag nicht entfernbar: " + ex.Message); }
    }
}
