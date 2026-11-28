// =====================================================================================
//  Restore handlers owned by the GPU module: AdlxChill and the generic RegistryValue.
//  Both are idempotent, never throw and work in a fresh process (watchdog) from entry.Data alone.
// =====================================================================================
using System.Globalization;
using Microsoft.Win32;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

/// <summary>
/// Data: "gpuIndex" (ADLX GPU list index), "wasEnabled"; optional "uniqueId" / "deviceId" (hex) / "gpuName"
/// to re-identify the GPU if the ADLX list order changed. Initializes ADLX on demand (shared runtime).
/// </summary>
internal sealed class AdlxChillRestoreHandler : IRestoreHandler
{
    private const string Src = "GPU";
    public string Kind => ChangeKinds.AdlxChill;

    public bool Restore(JournalEntry entry)
    {
        try
        {
            // Journal replay guard (the journal is user-writable): the app only ever disables Chill, so the only state it
            // can restore is "enabled" – and only on an adapter ADLX reports right now (ResolveGpu below).
            string? rejected = Optimization.RestoreGuards.CheckChillEntry(entry);
            if (rejected is not null)
            {
                Log.Warn(Src, $"AdlxChill-Eintrag {entry.Id} abgelehnt: {rejected} – verworfen, nichts geändert");
                return true;
            }
            bool wasEnabled = true;
            int.TryParse(entry.Get("gpuIndex", "-1"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int gpuIndex);

            if (!AdlxRuntime.IsLibraryPresent())
            {
                // AMD driver removed: the setting no longer exists, nothing can be restored
                Log.Warn(Src, "Radeon Chill kann nicht wiederhergestellt werden: amdadlx64.dll fehlt (Treiber entfernt?)");
                return true;
            }

            using var session = AdlxSession.Open(out string? error);
            if (session == null)
            {
                Log.Warn(Src, $"Radeon Chill: ADLX nicht verfügbar ({error}) – erneuter Versuch später");
                return false;
            }

            int index = ResolveGpu(session.Gpus, entry, gpuIndex);
            if (index < 0)
            {
                Log.Warn(Src, $"Radeon Chill: GPU {gpuIndex} ('{entry.Get("gpuName")}') nicht mehr vorhanden – nichts wiederherzustellen");
                return true;
            }

            var state = session.GetChill(index);
            if (state == null) { Log.Warn(Src, "Radeon-Chill-Status nicht lesbar – erneuter Versuch später"); return false; }
            if (!state.Value.Supported) { Log.Info(Src, "Radeon Chill wird nicht mehr unterstützt – nichts wiederherzustellen"); return true; }
            if (state.Value.Enabled == wasEnabled)
            {
                Log.Info(Src, $"Radeon Chill ist bereits {(wasEnabled ? "aktiv" : "inaktiv")} (GPU {index})");
                return true;
            }
            if (!session.SetChill(index, wasEnabled))
            {
                Log.Warn(Src, $"Radeon Chill konnte nicht auf {(wasEnabled ? "aktiv" : "inaktiv")} zurückgesetzt werden");
                return false;
            }
            Log.Info(Src, $"Radeon Chill wiederhergestellt: {(wasEnabled ? "aktiviert" : "deaktiviert")} (GPU {index} {session.Gpus[index].Name})");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Radeon Chill: Wiederherstellung fehlgeschlagen", ex);
            return false;
        }
    }

    private static int ResolveGpu(IReadOnlyList<AdlxGpuInfo> gpus, JournalEntry entry, int gpuIndex)
    {
        bool hasUid = int.TryParse(entry.Get("uniqueId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int uid);
        uint.TryParse(entry.Get("deviceId"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint deviceId);

        bool Matches(AdlxGpuInfo g) =>
            (!hasUid || g.UniqueId == uid) && (deviceId == 0 || g.DeviceId == deviceId);

        if (gpuIndex >= 0 && gpuIndex < gpus.Count && Matches(gpus[gpuIndex])) return gpuIndex;
        var byId = gpus.FirstOrDefault(Matches);
        if (byId != null && (hasUid || deviceId != 0)) return byId.Index;
        // entry without identity data: trust the index
        if (!hasUid && deviceId == 0 && gpuIndex >= 0 && gpuIndex < gpus.Count) return gpuIndex;
        return -1;
    }
}

/// <summary>
/// Registry value restore. Data: "hive", "keyPath", "valueName", "existed", "originalValue", "valueKind"
/// (RegistryValueKind name). originalValue encoding: String/ExpandString as is; DWord/QWord decimal (signed or
/// unsigned) or 0x-hex; MultiString entries separated by '\0'; Binary as Base64 (hex accepted as fallback).
/// <para>
/// Security: the journal lives in the user-writable %LOCALAPPDATA% and is replayed with administrator rights
/// (crash recovery, watchdog, "--restore-all" from the uninstaller). A generic "write any value" handler would let
/// un-elevated code plant e.g. an HKLM IFEO debugger. Only the per-user Windows graphics preference key – the only
/// registry location this app ever changes – is therefore accepted (HKCU, string values); every other entry is
/// dropped with a warning and never written.
/// </para>
/// </summary>
internal sealed class RegistryValueRestoreHandler : IRestoreHandler
{
    private const string Src = "Registry";
    public string Kind => ChangeKinds.RegistryValue;

    /// <summary>The only key a RegistryValue entry may target (HKCU, REG_SZ values named after an exe path).</summary>
    private static readonly string AllowedKeyPath = GpuPreferenceStore.KeyPath;

    public bool Restore(JournalEntry entry)
    {
        string hiveName = entry.Get("hive");
        string keyPath = entry.Get("keyPath");
        string valueName = entry.Get("valueName");
        try
        {
            if (!(hiveName.Equals("HKCU", StringComparison.OrdinalIgnoreCase) || hiveName.Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase)))
            {
                Log.Warn(Src, $"RegistryValue-Eintrag {entry.Id}: Hive '{hiveName}' ist nicht erlaubt (nur HKCU) – verworfen, nichts geschrieben");
                return true;
            }
            const RegistryHive hive = RegistryHive.CurrentUser;
            string normalizedKey = keyPath.Trim().Trim('\\');
            if (!string.Equals(normalizedKey, AllowedKeyPath, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(valueName) || valueName.IndexOf('\0') >= 0)
            {
                Log.Warn(Src, $"RegistryValue-Eintrag {entry.Id}: Ziel '{keyPath}\\{valueName}' wird von dieser App nie geändert – verworfen, nichts geschrieben");
                return true;
            }
            keyPath = AllowedKeyPath;

            bool existed = string.Equals(entry.Get("existed"), "true", StringComparison.OrdinalIgnoreCase);
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

            if (!existed)
            {
                using var key = baseKey.OpenSubKey(keyPath, writable: true);
                if (key == null || key.GetValue(valueName) == null)
                {
                    Log.Info(Src, $"{hiveName}\\{keyPath}\\{valueName} existiert nicht (mehr) – nichts zu tun");
                    return true;
                }
                key.DeleteValue(valueName, throwOnMissingValue: false);
                Log.Info(Src, $"{hiveName}\\{keyPath}\\{valueName} entfernt (war ursprünglich nicht vorhanden)");
                return true;
            }

            if (!Enum.TryParse(entry.Get("valueKind", nameof(RegistryValueKind.String)), true, out RegistryValueKind kind)
                || kind is RegistryValueKind.Unknown or RegistryValueKind.None)
                kind = RegistryValueKind.String;
            if (kind != RegistryValueKind.String)
            {
                Log.Warn(Src, $"RegistryValue-Eintrag {entry.Id}: Werttyp {kind} ist für {keyPath} nicht zulässig – verworfen, nichts geschrieben");
                return true;
            }
            string? invalid = Optimization.RestoreGuards.CheckGpuPreferenceValue(valueName, entry.Get("originalValue"));
            if (invalid is not null)
            {
                Log.Warn(Src, $"RegistryValue-Eintrag {entry.Id}: {invalid} – verworfen, nichts geschrieben");
                return true;
            }
            object value = Decode(entry.Get("originalValue"), kind);

            using (var key = baseKey.CreateSubKey(keyPath, writable: true))
            {
                if (key == null) { Log.Warn(Src, $"{hiveName}\\{keyPath} konnte nicht geöffnet werden"); return false; }
                key.SetValue(valueName, value, kind);
            }
            Log.Info(Src, $"{hiveName}\\{keyPath}\\{valueName} wiederhergestellt ({kind})");
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            Log.Error(Src, $"RegistryValue-Eintrag {entry.Id}: Originalwert nicht dekodierbar – verworfen", ex);
            return true; // can never succeed; keeping it would block every future restore
        }
        catch (Exception ex)
        {
            Log.Error(Src, $"{hiveName}\\{keyPath}\\{valueName} konnte nicht wiederhergestellt werden", ex);
            return false;
        }
    }

    private static object Decode(string raw, RegistryValueKind kind)
    {
        switch (kind)
        {
            case RegistryValueKind.DWord:
                return unchecked((int)ParseInteger(raw, 32));
            case RegistryValueKind.QWord:
                return unchecked((long)ParseInteger(raw, 64));
            case RegistryValueKind.MultiString:
                return raw.Length == 0 ? Array.Empty<string>() : raw.Split('\0');
            case RegistryValueKind.Binary:
                if (raw.Length == 0) return Array.Empty<byte>();
                try { return Convert.FromBase64String(raw); }
                catch (FormatException) { return Convert.FromHexString(raw.Replace("-", "").Replace(" ", "")); }
            default:
                return raw;
        }
    }

    private static ulong ParseInteger(string raw, int bits)
    {
        raw = raw.Trim();
        ulong v;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            v = ulong.Parse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        else if (raw.StartsWith('-'))
            v = unchecked((ulong)long.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture));
        else
            v = ulong.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture);
        return bits == 32 ? v & 0xFFFFFFFFUL : v;
    }
}
