// =====================================================================================
//  NVIDIA backend of the driver FPS limiter: NVAPI DRS setting FRL_FPS_ID = 0x10835002 ("Frame Rate Limiter", the NVIDIA
//  Control Panel "Max Frame Rate" – NvApiDriverSettings.h of NVIDIA/nvapi, EValues_FRL_FPS: 0 = disabled, max 0x3FF).
//  Target profile: the game's application profile (NvAPI_DRS_FindApplicationByName on the exe name); when the driver has
//  none, the current global profile (what the driver applies to every program without an own profile). Nothing but this
//  one DWORD setting is ever written.
//  Whether a game that is already running picks the new value up live is NOT guaranteed by NVAPI; the caller (A/B/A
//  experiment) verifies the effect by measuring the frame rate.
//  ReadVrrEnabled returns null: NvAPI_Disp_GetVRRInfo reports per display id (needs display↔adapter mapping through
//  NV_GPU_DISPLAYIDS, whose version macros are irregular, and the LUID mapping API is deprecated since R520), and its bits
//  distinguish "active" / "requested" / "possible" without a documented "G-SYNC enabled in the control panel" meaning –
//  so the state is not reported reliably enough (never guess).
// =====================================================================================
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

/// <summary>Journal payload of <see cref="ChangeKinds.NvDrsFrameLimit"/>.</summary>
internal sealed record NvDrsJournalData(string ProfileName, bool AppScope, string AppName, bool Existed, uint OriginalValue, uint AppliedValue)
{
    public Dictionary<string, string> ToData() => new()
    {
        ["profileName"] = ProfileName,
        ["scope"] = AppScope ? "app" : "global",
        ["appName"] = AppName,
        ["existed"] = FrameLimiterShared.Str(Existed),
        ["originalValue"] = FrameLimiterShared.Str(OriginalValue),
        ["appliedValue"] = FrameLimiterShared.Str(AppliedValue),
    };

    /// <summary>Parses and validates (replay guard). Null + reason when the entry is not one this app can have written.</summary>
    public static NvDrsJournalData? TryParse(JournalEntry entry, out string? reason)
    {
        reason = null;
        string profile = entry.Get("profileName");
        if (profile.Length == 0 || profile.Length >= NvapiLayout.UnicodeStringMax || profile.IndexOf('\0') >= 0) { reason = "ungültiger 'profileName'"; return null; }
        string scope = entry.Get("scope");
        if (scope is not ("app" or "global")) { reason = "ungültiger 'scope'"; return null; }
        string app = entry.Get("appName");
        if (app.Length > 0 && FrameLimiterShared.NormalizeExeName(app) != app) { reason = "ungültiger 'appName'"; return null; }
        if (!FrameLimiterShared.TryBool(entry.Get("existed"), out bool existed)) { reason = "ohne gültiges 'existed'"; return null; }
        if (!FrameLimiterShared.TryUInt(entry.Get("originalValue"), out uint original) || original > NvidiaFrameLimiter.FrlFpsMax)
        { reason = "ungültiger 'originalValue'"; return null; }
        FrameLimiterShared.TryUInt(entry.Get("appliedValue", "0"), out uint applied);
        return new NvDrsJournalData(profile, scope == "app", app, existed, original, applied);
    }
}

internal sealed class NvidiaFrameLimiter : IFrameLimiter
{
    private const string Src = "FrameLimiter";

    /// <summary>FRL_FPS_ID (NvApiDriverSettings.h) – "Frame Rate Limiter" / NVIDIA Control Panel "Max Frame Rate".</summary>
    internal const uint FrlFpsId = 0x10835002;
    /// <summary>FRL_FPS_MAX (NvApiDriverSettings.h); FRL_FPS_DISABLED = 0.</summary>
    internal const uint FrlFpsMax = 0x3FF;

    private readonly record struct Target(IntPtr Profile, bool AppScope, string ProfileName);

    /// <summary>Resolves the profile the driver applies to the game. Null + German reason when that is not possible.</summary>
    private static Target? ResolveTarget(NvDrsSession s, string exe, out string? reason)
    {
        reason = null;
        int r = s.FindApplicationProfile(exe, out IntPtr profile);
        bool app = r == NvapiLayout.Ok;
        if (!app)
        {
            if (r == NvapiLayout.ExecutablePathIsAmbiguous)
            {
                reason = $"„{exe}“ passt auf mehrere NVIDIA-Programmprofile – das richtige ist nicht eindeutig.";
                return null;
            }
            if (r != NvapiLayout.ExecutableNotFound)
            {
                reason = $"NVIDIA-Programmprofil für „{exe}“ nicht lesbar (NvAPI_Status {r}).";
                return null;
            }
            r = s.GetGlobalProfile(out profile);
            if (r != NvapiLayout.Ok)
            {
                reason = $"Globales NVIDIA-Profil nicht lesbar (NvAPI_Status {r}).";
                return null;
            }
        }
        string? name = s.GetProfileName(profile);
        if (name == null)
        {
            reason = "Name des NVIDIA-Profils nicht lesbar.";
            return null;
        }
        return new Target(profile, app, name);
    }

    private static string? CheckPreconditions(GpuAdapter? gameAdapter, string gameExeName, out string? exe)
    {
        exe = FrameLimiterShared.NormalizeExeName(gameExeName);
        if (gameAdapter is { } a && a.VendorId != Dxgi.VendorNvidia) return "Das Spiel läuft nicht auf einer NVIDIA-Grafikkarte.";
        if (exe == null) return "Kein gültiger Programmname des Spiels (*.exe) bekannt.";
        if (!NvapiRuntime.IsLibraryPresent()) return "NVIDIA-Treiberschnittstelle (NVAPI) nicht gefunden – NVIDIA-Treiber installiert?";
        return null;
    }

    private static string Describe(Target t) =>
        t.AppScope ? $"NVIDIA-Systemsteuerung: Max. Bildrate (Programmprofil „{t.ProfileName}“)"
                   : $"NVIDIA-Systemsteuerung: Max. Bildrate (globales Profil „{t.ProfileName}“)";

    public LimiterCapability Probe(GpuAdapter? gameAdapter, string gameExeName)
    {
        try
        {
            string? reason = CheckPreconditions(gameAdapter, gameExeName, out string? exe);
            if (reason != null) return LimiterCapability.Unsupported(LimiterVendor.Nvidia, reason);
            using var s = NvDrsSession.Open(out string? error);
            if (s == null) return LimiterCapability.Unsupported(LimiterVendor.Nvidia, $"NVIDIA-Treibereinstellungen nicht verfügbar ({error}).");
            var target = ResolveTarget(s, exe!, out reason);
            if (target == null) return LimiterCapability.Unsupported(LimiterVendor.Nvidia, reason!);
            int r = s.GetDword(target.Value.Profile, FrlFpsId, out _);
            if (r != NvapiLayout.Ok && r != NvapiLayout.SettingNotFound)
                return LimiterCapability.Unsupported(LimiterVendor.Nvidia, $"Die Einstellung „Max. Bildrate“ ist nicht lesbar (NvAPI_Status {r}).");
            return new LimiterCapability(LimiterVendor.Nvidia, true, null, 1, (int)FrlFpsMax, PerApplication: target.Value.AppScope);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "NVIDIA-FPS-Limit: Prüfung fehlgeschlagen", ex);
            return LimiterCapability.Unsupported(LimiterVendor.Nvidia, "Prüfung des NVIDIA-FPS-Limits fehlgeschlagen.");
        }
    }

    public ExistingDriverLimit? ReadExisting(GpuAdapter? gameAdapter, string gameExeName)
    {
        try
        {
            if (CheckPreconditions(gameAdapter, gameExeName, out string? exe) != null) return null;
            using var s = NvDrsSession.Open(out _);
            if (s == null) return null;
            var target = ResolveTarget(s, exe!, out _);
            if (target == null) return null;
            var t = target.Value;
            int r = s.GetDword(t.Profile, FrlFpsId, out var v);
            if (r == NvapiLayout.SettingNotFound && t.AppScope)
            {
                // Not in the application profile: the global profile's value applies.
                if (s.GetGlobalProfile(out IntPtr global) == NvapiLayout.Ok && s.GetProfileName(global) is { } gName)
                {
                    t = new Target(global, false, gName);
                    r = s.GetDword(global, FrlFpsId, out v);
                }
            }
            if (r == NvapiLayout.SettingNotFound) return new ExistingDriverLimit(false, null, Describe(t));
            if (r != NvapiLayout.Ok) return null;
            return v.Value > 0 ? new ExistingDriverLimit(true, (int)v.Value, Describe(t)) : new ExistingDriverLimit(false, null, Describe(t));
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "NVIDIA-FPS-Limit: bestehendes Limit nicht lesbar", ex);
            return null;
        }
    }

    /// <summary>Not reported reliably by NVAPI (see file header) → always null.</summary>
    public bool? ReadVrrEnabled(GpuAdapter? gameAdapter) => null;

    public bool Apply(int fps, GpuAdapter? gameAdapter, string gameExeName, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        entryIds = Array.Empty<string>();
        try
        {
            if (journal == null) { Log.Warn(Src, "NVIDIA-FPS-Limit ohne Journal aufgerufen"); return false; }
            if (fps < 1 || fps > FrlFpsMax) { Log.Warn(Src, $"NVIDIA-FPS-Limit: {fps} FPS liegt außerhalb von 1..{FrlFpsMax}"); return false; }
            string? reason = CheckPreconditions(gameAdapter, gameExeName, out string? exe);
            if (reason != null) { Log.Info(Src, "NVIDIA-FPS-Limit: " + reason); return false; }

            JournalEntry? entry;
            bool ok;
            string profileName;
            using (var s = NvDrsSession.Open(out string? error))
            {
                if (s == null) { Log.Info(Src, $"NVIDIA-FPS-Limit: Treibereinstellungen nicht verfügbar ({error})"); return false; }
                var target = ResolveTarget(s, exe!, out reason);
                if (target == null) { Log.Info(Src, "NVIDIA-FPS-Limit: " + reason); return false; }
                var t = target.Value;
                profileName = t.ProfileName;

                int r = s.GetDword(t.Profile, FrlFpsId, out var orig);
                bool existed;
                uint original;
                if (r == NvapiLayout.Ok) { existed = orig.InProfile && !orig.IsPredefined; original = orig.Value; }
                else if (r == NvapiLayout.SettingNotFound) { existed = false; original = 0; }
                else { Log.Warn(Src, $"NVIDIA-FPS-Limit: Ausgangswert nicht lesbar (NvAPI_Status {r})"); return false; }
                if (original > FrlFpsMax) { Log.Warn(Src, $"NVIDIA-FPS-Limit: unerwarteter Ausgangswert {original} – keine Änderung"); return false; }

                var payload = new NvDrsJournalData(t.ProfileName, t.AppScope, exe!, existed, original, (uint)fps);
                entry = FrameLimiterShared.Record(journal, ChangeKinds.NvDrsFrameLimit,
                    $"NVIDIA FPS-Limit {fps} FPS (Profil „{t.ProfileName}“)", payload.ToData());
                if (entry == null) return false;

                r = s.SetDword(t.Profile, FrlFpsId, (uint)fps);
                if (r == NvapiLayout.Ok) r = s.Save();
                ok = r == NvapiLayout.Ok;
                if (!ok)
                    Log.Warn(Src, r == NvapiLayout.InvalidUserPrivilege
                        ? "NVIDIA-FPS-Limit: Administratorrechte erforderlich"
                        : $"NVIDIA-FPS-Limit konnte nicht gespeichert werden (NvAPI_Status {r})");
                else
                    Log.Info(Src, $"NVIDIA-FPS-Limit gespeichert: {fps} FPS im {(t.AppScope ? "Programmprofil" : "globalen Profil")} „{t.ProfileName}“ " +
                                  $"(vorher {(existed ? $"{original} (Benutzerwert)" : "nicht gesetzt/vordefiniert")})");
            }

            // Read-back in a fresh session: proves the value was persisted by the driver.
            if (ok) ok = VerifyPersisted(profileName, (uint)fps);
            if (!ok)
            {
                FrameLimiterShared.RollBack(journal, entry!, new NvDrsFrameLimitRestoreHandler());
                return false;
            }
            entryIds = new[] { entry!.Id };
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "NVIDIA-FPS-Limit konnte nicht gesetzt werden", ex);
            return false;
        }
    }

    private static bool VerifyPersisted(string profileName, uint expected)
    {
        using var s = NvDrsSession.Open(out string? error);
        if (s == null) { Log.Warn(Src, $"NVIDIA-FPS-Limit: Kontrolle nicht möglich ({error})"); return false; }
        if (s.FindProfileByName(profileName, out IntPtr profile) != NvapiLayout.Ok) { Log.Warn(Src, "NVIDIA-FPS-Limit: Profil bei der Kontrolle nicht gefunden"); return false; }
        int r = s.GetDword(profile, FrlFpsId, out var v);
        if (r == NvapiLayout.Ok && v.Value == expected && v.InProfile) return true;
        Log.Warn(Src, $"NVIDIA-FPS-Limit nicht bestätigt (NvAPI_Status {r}, gelesen {v.Value}, erwartet {expected})");
        return false;
    }

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() => new IRestoreHandler[] { new NvDrsFrameLimitRestoreHandler() };
}

/// <summary>
/// Restores FRL_FPS in the journaled DRS profile (found again by name): sets the original user value back or deletes the
/// setting (back to absent / NVIDIA's predefined value), then SaveSettings. Idempotent, never throws, no prior
/// initialization needed. Only FRL_FPS_ID is ever touched – the id is compiled in, not taken from the journal.
/// </summary>
internal sealed class NvDrsFrameLimitRestoreHandler : IRestoreHandler
{
    private const string Src = "FrameLimiter";
    private readonly Func<bool> _libraryPresent;

    public NvDrsFrameLimitRestoreHandler() : this(null) { }

    /// <summary>Test seam: <paramref name="libraryPresent"/> replaces the nvapi64.dll presence check.</summary>
    internal NvDrsFrameLimitRestoreHandler(Func<bool>? libraryPresent)
    {
        _libraryPresent = libraryPresent ?? NvapiRuntime.IsLibraryPresent;
    }

    public string Kind => ChangeKinds.NvDrsFrameLimit;

    public bool Restore(JournalEntry entry)
    {
        try
        {
            var d = NvDrsJournalData.TryParse(entry, out string? rejected);
            if (d == null)
            {
                Log.Warn(Src, $"NvDrsFrameLimit-Eintrag {entry.Id} abgelehnt: {rejected} – verworfen, nichts geändert");
                return true;
            }
            if (!_libraryPresent())
            {
                Log.Warn(Src, "NVIDIA-FPS-Limit kann nicht wiederhergestellt werden: nvapi64.dll fehlt (Treiber entfernt?)");
                return true;
            }
            using var s = NvDrsSession.Open(out string? error);
            if (s == null)
            {
                Log.Warn(Src, $"NVIDIA-FPS-Limit: Treibereinstellungen nicht verfügbar ({error}) – erneuter Versuch später");
                return false;
            }
            int r = s.FindProfileByName(d.ProfileName, out IntPtr profile);
            if (r == NvapiLayout.ProfileNotFound)
            {
                Log.Info(Src, $"NVIDIA-Profil „{d.ProfileName}“ existiert nicht mehr – nichts wiederherzustellen");
                return true;
            }
            if (r != NvapiLayout.Ok) { Log.Warn(Src, $"NVIDIA-Profil „{d.ProfileName}“ nicht lesbar (NvAPI_Status {r}) – erneuter Versuch später"); return false; }

            r = s.GetDword(profile, NvidiaFrameLimiter.FrlFpsId, out var cur);
            if (r != NvapiLayout.Ok && r != NvapiLayout.SettingNotFound)
            { Log.Warn(Src, $"NVIDIA-FPS-Limit nicht lesbar (NvAPI_Status {r}) – erneuter Versuch später"); return false; }
            bool userValueNow = r == NvapiLayout.Ok && cur.InProfile && !cur.IsPredefined;

            if (d.Existed)
            {
                if (userValueNow && cur.Value == d.OriginalValue)
                {
                    Log.Info(Src, $"NVIDIA-FPS-Limit ist bereits im ursprünglichen Zustand ({d.OriginalValue}, Profil „{d.ProfileName}“)");
                    return true;
                }
                r = s.SetDword(profile, NvidiaFrameLimiter.FrlFpsId, d.OriginalValue);
            }
            else
            {
                if (!userValueNow)
                {
                    Log.Info(Src, $"NVIDIA-FPS-Limit ist bereits im ursprünglichen Zustand (kein eigener Wert, Profil „{d.ProfileName}“)");
                    return true;
                }
                r = s.Delete(profile, NvidiaFrameLimiter.FrlFpsId);
                if (r == NvapiLayout.SettingNotFound) r = NvapiLayout.Ok;
            }
            if (r == NvapiLayout.Ok) r = s.Save();
            if (r != NvapiLayout.Ok)
            {
                Log.Warn(Src, r == NvapiLayout.InvalidUserPrivilege
                    ? "NVIDIA-FPS-Limit: Wiederherstellung braucht Administratorrechte – erneuter Versuch später"
                    : $"NVIDIA-FPS-Limit konnte nicht zurückgesetzt werden (NvAPI_Status {r}) – erneuter Versuch später");
                return false;
            }
            Log.Info(Src, $"NVIDIA-FPS-Limit wiederhergestellt: {(d.Existed ? $"Wert {d.OriginalValue}" : "eigener Wert entfernt")} (Profil „{d.ProfileName}“)");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "NVIDIA-FPS-Limit: Wiederherstellung fehlgeschlagen", ex);
            return false;
        }
    }
}
