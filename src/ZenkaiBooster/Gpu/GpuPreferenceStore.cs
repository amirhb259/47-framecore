// =====================================================================================
//  Windows per-app graphics preference:
//    <user hive>\Software\Microsoft\DirectX\UserGpuPreferences, REG_SZ value named exactly like the exe path,
//    data "key=value;key=value;" e.g. "GpuPreference=2;" or "AppStatus=0;".
//  <user hive> = HKCU, or HKU\<SID> of the interactive desktop user when this elevated process runs under a
//  different account (over-the-shoulder UAC) – see InteractiveUser. Reads and writes always use the same hive.
//  SetHighPerformance is a persistent, user-requested fix (same as Settings → System → Display → Graphics).
//  The original string is backed up once per (hive, exe path) into AppPaths.GpuPreferenceBackupPath as a JSON map
//  key → original string (null = value did not exist). Key = exePath for HKCU, "SID|exePath" for another user's hive.
// =====================================================================================
using System.Globalization;
using System.Text.Json;
using Microsoft.Win32;
using ZenkaiBooster.Core;
using System.IO;

namespace ZenkaiBooster.Gpu;

internal static class GpuPreferenceStore
{
    private const string Src = "GPU";
    public const string KeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string PrefToken = "GpuPreference";

    private static readonly object FileLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    // ---------------------------------------------------------------- parsing
    /// <summary>Splits "a=1;b=2;" into ordered (key, value) tokens. Tokens without '=' are kept with value null.</summary>
    internal static List<(string Key, string? Value)> Parse(string? data)
    {
        var list = new List<(string, string?)>();
        if (string.IsNullOrEmpty(data)) return list;
        foreach (var raw in data.Split(';'))
        {
            var t = raw.Trim();
            if (t.Length == 0) continue;
            int eq = t.IndexOf('=');
            if (eq < 0) list.Add((t, null));
            else list.Add((t[..eq].Trim(), t[(eq + 1)..].Trim()));
        }
        return list;
    }

    internal static string Format(IEnumerable<(string Key, string? Value)> tokens) =>
        string.Concat(tokens.Select(t => t.Value == null ? t.Key + ";" : $"{t.Key}={t.Value};"));

    internal static GpuPreference ParsePreference(string? data)
    {
        foreach (var (key, value) in Parse(data))
        {
            if (!string.Equals(key, PrefToken, StringComparison.OrdinalIgnoreCase)) continue;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n is >= 0 and <= 2)
                return (GpuPreference)n;
            return GpuPreference.NotSet;
        }
        return GpuPreference.NotSet;
    }

    /// <summary>Returns the data with GpuPreference set to <paramref name="pref"/>, keeping every other token and their order.</summary>
    internal static string WithPreference(string? data, int pref)
    {
        var tokens = Parse(data);
        bool found = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (!string.Equals(tokens[i].Key, PrefToken, StringComparison.OrdinalIgnoreCase)) continue;
            if (found) { tokens.RemoveAt(i--); continue; } // drop duplicates
            tokens[i] = (PrefToken, pref.ToString(CultureInfo.InvariantCulture));
            found = true;
        }
        if (!found) tokens.Add((PrefToken, pref.ToString(CultureInfo.InvariantCulture)));
        return Format(tokens);
    }

    // ---------------------------------------------------------------- target hive
    /// <summary>
    /// Registry hive the preference is read from / written to. Sid == null → HKCU of this process (normal case,
    /// always when not elevated). Sid != null → HKEY_USERS\&lt;Sid&gt; of the interactive desktop user, used when this
    /// elevated process runs under another account (over-the-shoulder UAC) and HKCU would be the wrong user.
    /// </summary>
    private readonly record struct Hive(string? Sid)
    {
        public string Label => Sid == null ? "HKCU" : @"HKU\" + Sid;

        /// <summary>Backup-map key: plain exe path for HKCU (compatible with older backups), "SID|path" otherwise.</summary>
        public string BackupKey(string exePath) => Sid == null ? exePath : Sid + "|" + exePath;
    }

    private static string? _lastLoggedSid;

    private static Hive ResolveHive()
    {
        if (!Elevation.IsElevated) return new Hive(null); // not elevated: HKCU is the desktop user's hive
        string? sid = InteractiveUser.GetForeignInteractiveSid(); // null: same user or unknown → HKCU
        if (sid != null && !string.Equals(Volatile.Read(ref _lastLoggedSid), sid, StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _lastLoggedSid, sid);
            Log.Info(Src, $@"Erhöhte Instanz läuft unter einem anderen Konto als der Desktop-Benutzer – GPU-Präferenz wird in HKU\{sid} gelesen/geschrieben");
        }
        return new Hive(sid);
    }

    /// <summary>Opens the UserGpuPreferences key in <paramref name="hive"/>. Null when it does not exist (and !create).</summary>
    private static RegistryKey? OpenPrefsKey(Hive hive, bool writable, bool create)
    {
        if (hive.Sid == null)
            return create ? Registry.CurrentUser.CreateSubKey(KeyPath, writable: true)
                          : Registry.CurrentUser.OpenSubKey(KeyPath, writable);

        // The interactive user is logged on, so the hive is loaded. If it is not, refuse instead of falling back to
        // the elevated account's HKCU (that would silently change the wrong user's setting).
        using var userRoot = Registry.Users.OpenSubKey(hive.Sid, writable: false)
                             ?? throw new IOException($"Registry-Hive des Desktop-Benutzers ({hive.Label}) ist nicht geladen");
        return create ? userRoot.CreateSubKey(KeyPath, writable: true) : userRoot.OpenSubKey(KeyPath, writable);
    }

    // ---------------------------------------------------------------- registry
    private static bool TryReadValue(Hive hive, string exePath, out string? data, out bool existed)
    {
        data = null; existed = false;
        try
        {
            using var key = OpenPrefsKey(hive, writable: false, create: false);
            if (key == null) return true;
            object? v = key.GetValue(exePath, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (v == null) return true;
            existed = true;
            data = v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, $"GPU-Präferenz für '{exePath}' konnte nicht gelesen werden ({hive.Label})", ex);
            return false;
        }
    }

    public static GpuPreference Get(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return GpuPreference.NotSet;
        return TryReadValue(ResolveHive(), exePath, out var data, out bool existed) && existed ? ParsePreference(data) : GpuPreference.NotSet;
    }

    private static void WriteValue(Hive hive, string exePath, string data)
    {
        using var key = OpenPrefsKey(hive, writable: true, create: true)
                        ?? throw new IOException($"UserGpuPreferences-Schlüssel ({hive.Label}) konnte nicht geöffnet werden");
        key.SetValue(exePath, data, RegistryValueKind.String);
    }

    private static void DeleteValue(Hive hive, string exePath)
    {
        using var key = OpenPrefsKey(hive, writable: true, create: false);
        key?.DeleteValue(exePath, throwOnMissingValue: false);
    }

    // ---------------------------------------------------------------- backup file
    private static Dictionary<string, string?> LoadBackup()
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string path = AppPaths.GpuPreferenceBackupPath;
        if (!File.Exists(path)) return map;
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string?>>(File.ReadAllText(path));
            if (loaded != null)
                foreach (var kv in loaded) map[kv.Key] = kv.Value;
        }
        catch (Exception ex)
        {
            // keep the unreadable file for manual inspection instead of silently overwriting it
            string corrupt = path + ".corrupt-" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            try
            {
                using var pin = DataDirGuard.Pin(Path.GetDirectoryName(path)!);
                if (pin != null) File.Move(path, corrupt);
            }
            catch { /* ignore */ }
            Log.Warn(Src, $"GPU-Präferenz-Sicherung unlesbar – umbenannt nach '{corrupt}'", ex);
        }
        return map;
    }

    private static void SaveBackup(Dictionary<string, string?> map)
    {
        string path = AppPaths.GpuPreferenceBackupPath;
        // Junction guard for the user-writable data dir (creates it if needed); delete/write/rename stay inside it.
        using var pin = DataDirGuard.Pin(Path.GetDirectoryName(path)!)
                        ?? throw new IOException("Datenordner ist kein gewöhnlicher Ordner – GPU-Sicherung nicht geschrieben.");
        if (map.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        string tmp = path + ".tmp";
        using (var fs = DataDirGuard.OpenWrite(pin, tmp, FileMode.Create, FileShare.None, writeThrough: true))
        using (var sw = new StreamWriter(fs))
            sw.Write(JsonSerializer.Serialize(map, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }

    // ---------------------------------------------------------------- public operations
    public static bool SetHighPerformance(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !Path.IsPathFullyQualified(exePath))
        {
            Log.Warn(Src, $"Ungültiger Programmpfad für GPU-Präferenz: '{exePath}'");
            return false;
        }
        lock (FileLock)
        {
            try
            {
                var hive = ResolveHive();
                string backupKey = hive.BackupKey(exePath);
                if (!TryReadValue(hive, exePath, out var original, out bool existed)) return false;
                if (existed && ParsePreference(original) == GpuPreference.HighPerformance)
                {
                    Log.Info(Src, $"GPU-Präferenz für '{exePath}' ({hive.Label}) ist bereits 'Hohe Leistung'");
                    return true;
                }

                var backup = LoadBackup();
                bool addedBackup = false;
                if (!backup.ContainsKey(backupKey))
                {
                    backup[backupKey] = existed ? original ?? "" : null;
                    SaveBackup(backup); // backup is on disk BEFORE the registry is changed
                    addedBackup = true;
                }

                string newData = WithPreference(existed ? original : null, (int)GpuPreference.HighPerformance);
                try
                {
                    WriteValue(hive, exePath, newData);
                }
                catch
                {
                    if (addedBackup)
                    {
                        backup.Remove(backupKey);
                        try { SaveBackup(backup); } catch (Exception ex2) { Log.Warn(Src, "Sicherung konnte nicht zurückgenommen werden", ex2); }
                    }
                    throw;
                }
                Log.Info(Src, $"GPU-Präferenz für '{exePath}' ({hive.Label}) auf 'Hohe Leistung' gesetzt: '{(existed ? original : "(nicht vorhanden)")}' → '{newData}' (wirksam nach Neustart des Spiels)");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Src, $"GPU-Präferenz für '{exePath}' konnte nicht gesetzt werden", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// Restores every backed-up original (all programs, all hives), e.g. on uninstall. True when nothing is left in the
    /// backup (also when there was nothing to restore); failed entries are kept for a later attempt.
    /// </summary>
    public static bool RevertAll()
    {
        List<string> paths;
        lock (FileLock)
        {
            try
            {
                paths = LoadBackup().Keys
                    .Select(k => { int sep = k.IndexOf('|'); return sep > 0 ? k[(sep + 1)..] : k; })
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                Log.Error(Src, "GPU-Präferenz-Sicherung konnte nicht gelesen werden", ex);
                return false;
            }
        }
        bool allOk = true;
        foreach (var path in paths)
            allOk &= Revert(path);
        return allOk;
    }

    /// <summary>
    /// Restores every backed-up original for <paramref name="exePath"/> into the hive it was taken from
    /// (HKCU and/or HKU\&lt;SID&gt;). False when no backup exists or any restore failed (failed entries are kept).
    /// </summary>
    public static bool Revert(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        lock (FileLock)
        {
            try
            {
                var backup = LoadBackup();
                var targets = new List<(string Key, Hive Hive)>();
                foreach (var key in backup.Keys)
                {
                    if (string.Equals(key, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        targets.Add((key, new Hive(null)));
                        continue;
                    }
                    int sep = key.IndexOf('|'); // '|' cannot occur in a Windows path
                    if (sep > 0 && string.Equals(key[(sep + 1)..], exePath, StringComparison.OrdinalIgnoreCase))
                        targets.Add((key, new Hive(key[..sep])));
                }
                if (targets.Count == 0)
                {
                    Log.Warn(Src, $"Keine Sicherung der GPU-Präferenz für '{exePath}' vorhanden");
                    return false;
                }

                bool allOk = true;
                foreach (var (key, hive) in targets)
                {
                    try
                    {
                        string? original = backup[key];
                        if (original == null)
                        {
                            DeleteValue(hive, exePath);
                            Log.Info(Src, $"GPU-Präferenz für '{exePath}' ({hive.Label}) entfernt (war vorher nicht gesetzt)");
                        }
                        else
                        {
                            WriteValue(hive, exePath, original);
                            Log.Info(Src, $"GPU-Präferenz für '{exePath}' ({hive.Label}) wiederhergestellt: '{original}'");
                        }
                        backup.Remove(key);
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        Log.Error(Src, $"GPU-Präferenz für '{exePath}' ({hive.Label}) konnte nicht zurückgesetzt werden", ex);
                    }
                }
                SaveBackup(backup);
                return allOk;
            }
            catch (Exception ex)
            {
                Log.Error(Src, $"GPU-Präferenz für '{exePath}' konnte nicht zurückgesetzt werden", ex);
                return false;
            }
        }
    }
}
