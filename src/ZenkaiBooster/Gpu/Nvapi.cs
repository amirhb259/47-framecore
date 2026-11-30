// =====================================================================================
//  NVIDIA NVAPI (nvapi64.dll, installed with every NVIDIA display driver in System32) – Driver Settings (DRS) only.
//  nvapi64.dll exports a single function, nvapi_QueryInterface(NvU32 id), that returns the entry point for a function id;
//  the ids are the public table in NVIDIA/nvapi (main) nvapi_interface.h:
//    NvAPI_Initialize 0x0150E828                 NvAPI_DRS_CreateSession 0x0694D52E
//    NvAPI_DRS_DestroySession 0xDAD9CFF8         NvAPI_DRS_LoadSettings 0x375DBD6B
//    NvAPI_DRS_SaveSettings 0xFCBC7E14           NvAPI_DRS_GetCurrentGlobalProfile 0x617BFF9F
//    NvAPI_DRS_GetProfileInfo 0x61CD6FD6         NvAPI_DRS_FindProfileByName 0x7E4A9A0B
//    NvAPI_DRS_FindApplicationByName 0xEEE566B2  NvAPI_DRS_GetSetting 0x73BF8338
//    NvAPI_DRS_SetSetting 0x577DD202             NvAPI_DRS_DeleteProfileSetting 0xE4A26362
//  Structures (nvapi.h, NVAPI_UNICODE_STRING_MAX = 2048 NvU16, NVAPI_BINARY_DATA_MAX = 4096,
//  MAKE_NVAPI_VERSION(t, v) = sizeof(t) | v << 16 from nvapi_lite_common.h):
//    NVDRS_SETTING_V1 (#pragma pack(4)): version, settingName[2048], settingId, settingType, settingLocation,
//      isCurrentPredefined, isPredefinedValid, union predefined (max NVDRS_BINARY_SETTING = 4 + 4096), union current
//      → 12320 bytes, u32CurrentValue at offset 8220, NVDRS_SETTING_VER = 0x13020
//    NVDRS_APPLICATION_V1..V4: 12296 / 16392 / 16396 / 20492 bytes (V4 = current NVDRS_APPLICATION_VER)
//    NVDRS_PROFILE_V1: version, profileName[2048], gpuSupport (32 bit-field NvU32), isPredefined, numOfApps,
//      numOfSettings → 4116 bytes
//  NvAPI_Status (nvapi_lite_common.h): OK 0, ERROR -1, INCOMPATIBLE_STRUCT_VERSION -9, INVALID_USER_PRIVILEGE -137,
//  SETTING_NOT_FOUND -160, PROFILE_NOT_FOUND -163, EXECUTABLE_NOT_FOUND -166, EXECUTABLE_PATH_IS_AMBIGUOUS -182.
//  NVAPI_INTERFACE is __cdecl (irrelevant on x64). NvAPI is initialized once per process and never unloaded.
// =====================================================================================
using System.IO;
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal static unsafe class NvapiLayout
{
    public const int UnicodeStringMax = 2048;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct DrsSetting
    {
        public uint Version;
        public fixed ushort SettingName[UnicodeStringMax];
        public uint SettingId;
        public int SettingType;          // NVDRS_SETTING_TYPE
        public int SettingLocation;      // NVDRS_SETTING_LOCATION
        public uint IsCurrentPredefined;
        public uint IsPredefinedValid;
        public uint PredefinedU32;       // first member of the predefined-value union
        public fixed byte PredefinedRest[4096];
        public uint CurrentU32;          // u32CurrentValue
        public fixed byte CurrentRest[4096];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct DrsApplicationV4
    {
        public uint Version;
        public uint IsPredefined;
        public fixed ushort AppName[UnicodeStringMax];
        public fixed ushort UserFriendlyName[UnicodeStringMax];
        public fixed ushort Launcher[UnicodeStringMax];
        public fixed ushort FileInFolder[UnicodeStringMax];
        public uint Flags;               // isMetro:1, isCommandLine:1, reserved:30
        public fixed ushort CommandLine[UnicodeStringMax];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct DrsProfile
    {
        public uint Version;
        public fixed ushort ProfileName[UnicodeStringMax];
        public uint GpuSupport;
        public uint IsPredefined;
        public uint NumOfApps;
        public uint NumOfSettings;
    }

    public static uint MakeVersion(int size, int ver) => (uint)size | ((uint)ver << 16);

    public const int SettingSize = 12320;
    public const int ProfileSize = 4116;
    /// <summary>sizeof(NVDRS_APPLICATION_V1..V4).</summary>
    public static readonly int[] ApplicationSizes = { 12296, 16392, 16396, 20492 };

    public const int DwordType = 0;          // NVDRS_DWORD_TYPE
    public const int LocationCurrent = 0;    // NVDRS_CURRENT_PROFILE_LOCATION

    // NvAPI_Status
    public const int Ok = 0;
    public const int IncompatibleStructVersion = -9;
    public const int InvalidUserPrivilege = -137;
    public const int SettingNotFound = -160;
    public const int ProfileNotFound = -163;
    public const int ExecutableNotFound = -166;
    public const int ExecutablePathIsAmbiguous = -182;

    /// <summary>Copies <paramref name="s"/> NUL-terminated into a NvAPI_UnicodeString buffer; false when it does not fit.</summary>
    public static bool Write(ushort* dst, string s)
    {
        if (s.Length >= UnicodeStringMax) return false;
        for (int i = 0; i < s.Length; i++) dst[i] = s[i];
        dst[s.Length] = 0;
        return true;
    }

    public static string Read(ushort* src)
    {
        int len = 0;
        while (len < UnicodeStringMax && src[len] != 0) len++;
        return new string((char*)src, 0, len);
    }
}

internal readonly record struct NvDwordSetting(uint Value, bool InProfile, bool IsPredefined);

/// <summary>Process-wide NVAPI entry points (lazy; nothing is loaded before first use).</summary>
internal static unsafe class NvapiRuntime
{
    private const string Src = "NVAPI";
    private const string DllName = "nvapi64.dll";

    // nvapi_interface.h
    private const uint Id_Initialize = 0x0150E828;
    private const uint Id_DRS_CreateSession = 0x0694D52E;
    private const uint Id_DRS_DestroySession = 0xDAD9CFF8;
    private const uint Id_DRS_LoadSettings = 0x375DBD6B;
    private const uint Id_DRS_SaveSettings = 0xFCBC7E14;
    private const uint Id_DRS_GetCurrentGlobalProfile = 0x617BFF9F;
    private const uint Id_DRS_GetProfileInfo = 0x61CD6FD6;
    private const uint Id_DRS_FindProfileByName = 0x7E4A9A0B;
    private const uint Id_DRS_FindApplicationByName = 0xEEE566B2;
    private const uint Id_DRS_GetSetting = 0x73BF8338;
    private const uint Id_DRS_SetSetting = 0x577DD202;
    private const uint Id_DRS_DeleteProfileSetting = 0xE4A26362;

    /// <summary>Serializes every DRS session of this process (held for the lifetime of a <see cref="NvDrsSession"/>).</summary>
    internal static readonly object Gate = new();

    private static bool _tried;
    private static string? _error;
    private static IntPtr _lib;

    internal static delegate* unmanaged[Cdecl]<IntPtr*, int> CreateSession;
    internal static delegate* unmanaged[Cdecl]<IntPtr, int> DestroySession;
    internal static delegate* unmanaged[Cdecl]<IntPtr, int> LoadSettings;
    internal static delegate* unmanaged[Cdecl]<IntPtr, int> SaveSettings;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, int> GetCurrentGlobalProfile;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, NvapiLayout.DrsProfile*, int> GetProfileInfo;
    internal static delegate* unmanaged[Cdecl]<IntPtr, ushort*, IntPtr*, int> FindProfileByName;
    internal static delegate* unmanaged[Cdecl]<IntPtr, ushort*, IntPtr*, void*, int> FindApplicationByName;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, NvapiLayout.DrsSetting*, int> GetSetting;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, NvapiLayout.DrsSetting*, int> SetSetting;
    internal static delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, int> DeleteProfileSetting;

    public static bool IsLibraryPresent()
    {
        try { return File.Exists(Path.Combine(Environment.SystemDirectory, DllName)); }
        catch { return false; }
    }

    /// <summary>Loads nvapi64.dll from System32 and calls NvAPI_Initialize once. Caller holds <see cref="Gate"/>.</summary>
    internal static bool EnsureInitialized(out string? error)
    {
        if (_tried) { error = _error; return _error == null; }
        _tried = true;
        try
        {
            _error = Initialize();
        }
        catch (Exception ex)
        {
            _error = "NVAPI-Initialisierung fehlgeschlagen: " + ex.Message;
        }
        if (_error != null) Log.Info(Src, _error);
        error = _error;
        return _error == null;
    }

    private static string? Initialize()
    {
        if (!NativeLibrary.TryLoad(DllName, typeof(NvapiRuntime).Assembly, DllImportSearchPath.System32, out _lib) || _lib == IntPtr.Zero)
        {
            _lib = IntPtr.Zero;
            return "nvapi64.dll nicht gefunden (kein NVIDIA-Treiber installiert)";
        }
        if (!NativeLibrary.TryGetExport(_lib, "nvapi_QueryInterface", out var pQuery))
            return "nvapi64.dll exportiert nvapi_QueryInterface nicht";
        var query = (delegate* unmanaged[Cdecl]<uint, void*>)pQuery;

        void* init = query(Id_Initialize);
        void* create = query(Id_DRS_CreateSession), destroy = query(Id_DRS_DestroySession), load = query(Id_DRS_LoadSettings),
            save = query(Id_DRS_SaveSettings), global = query(Id_DRS_GetCurrentGlobalProfile), info = query(Id_DRS_GetProfileInfo),
            findProfile = query(Id_DRS_FindProfileByName), findApp = query(Id_DRS_FindApplicationByName),
            get = query(Id_DRS_GetSetting), set = query(Id_DRS_SetSetting), del = query(Id_DRS_DeleteProfileSetting);
        if (init == null || create == null || destroy == null || load == null || save == null || global == null || info == null ||
            findProfile == null || findApp == null || get == null || set == null || del == null)
            return "NVAPI-Treibereinstellungen (DRS) werden von diesem Treiber nicht angeboten";

        int r = ((delegate* unmanaged[Cdecl]<int>)init)();
        if (r != NvapiLayout.Ok) return $"NvAPI_Initialize fehlgeschlagen (NvAPI_Status {r})";

        CreateSession = (delegate* unmanaged[Cdecl]<IntPtr*, int>)create;
        DestroySession = (delegate* unmanaged[Cdecl]<IntPtr, int>)destroy;
        LoadSettings = (delegate* unmanaged[Cdecl]<IntPtr, int>)load;
        SaveSettings = (delegate* unmanaged[Cdecl]<IntPtr, int>)save;
        GetCurrentGlobalProfile = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, int>)global;
        GetProfileInfo = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, NvapiLayout.DrsProfile*, int>)info;
        FindProfileByName = (delegate* unmanaged[Cdecl]<IntPtr, ushort*, IntPtr*, int>)findProfile;
        FindApplicationByName = (delegate* unmanaged[Cdecl]<IntPtr, ushort*, IntPtr*, void*, int>)findApp;
        GetSetting = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, NvapiLayout.DrsSetting*, int>)get;
        SetSetting = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, NvapiLayout.DrsSetting*, int>)set;
        DeleteProfileSetting = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, uint, int>)del;
        Log.Info(Src, "NVAPI initialisiert (Treibereinstellungen)");
        return null;
    }
}

/// <summary>
/// One DRS session (CreateSession + LoadSettings … DestroySession). Holds <see cref="NvapiRuntime.Gate"/> for its whole
/// lifetime, so it must be disposed on the opening thread (always used with <c>using</c>). Methods return NvAPI_Status.
/// </summary>
internal sealed unsafe class NvDrsSession : IDisposable
{
    private const string Src = "NVAPI";
    private IntPtr _session;
    private bool _disposed;

    private NvDrsSession() { }

    public static NvDrsSession? Open(out string? error)
    {
        error = null;
        Monitor.Enter(NvapiRuntime.Gate);
        var s = new NvDrsSession();
        try
        {
            if (!NvapiRuntime.EnsureInitialized(out error)) { s.Dispose(); return null; }
            IntPtr h = IntPtr.Zero;
            int r = NvapiRuntime.CreateSession(&h);
            if (r != NvapiLayout.Ok || h == IntPtr.Zero) { error = $"NvAPI_DRS_CreateSession fehlgeschlagen (NvAPI_Status {r})"; s.Dispose(); return null; }
            s._session = h;
            r = NvapiRuntime.LoadSettings(h);
            if (r != NvapiLayout.Ok) { error = $"NvAPI_DRS_LoadSettings fehlgeschlagen (NvAPI_Status {r})"; s.Dispose(); return null; }
            return s;
        }
        catch (Exception ex)
        {
            error = "NVAPI-Sitzung fehlgeschlagen: " + ex.Message;
            s.Dispose();
            return null;
        }
    }

    /// <summary>Profile the driver applies to <paramref name="exeName"/>; EXECUTABLE_NOT_FOUND when none.</summary>
    public int FindApplicationProfile(string exeName, out IntPtr profile)
    {
        profile = IntPtr.Zero;
        ushort* name = stackalloc ushort[NvapiLayout.UnicodeStringMax];
        if (!NvapiLayout.Write(name, exeName)) return NvapiLayout.ExecutableNotFound;
        // NVDRS_APPLICATION_V4 is the largest version; older drivers reject it with INCOMPATIBLE_STRUCT_VERSION → try older.
        var app = (NvapiLayout.DrsApplicationV4*)NativeMemory.AllocZeroed((nuint)sizeof(NvapiLayout.DrsApplicationV4));
        try
        {
            int r = NvapiLayout.IncompatibleStructVersion;
            for (int v = NvapiLayout.ApplicationSizes.Length; v >= 1 && r == NvapiLayout.IncompatibleStructVersion; v--)
            {
                NativeMemory.Clear(app, (nuint)sizeof(NvapiLayout.DrsApplicationV4));
                app->Version = NvapiLayout.MakeVersion(NvapiLayout.ApplicationSizes[v - 1], v);
                IntPtr p = IntPtr.Zero;
                r = NvapiRuntime.FindApplicationByName(_session, name, &p, app);
                if (r == NvapiLayout.Ok) profile = p;
            }
            return r == NvapiLayout.Ok && profile == IntPtr.Zero ? NvapiLayout.ExecutableNotFound : r;
        }
        finally { NativeMemory.Free(app); }
    }

    public int GetGlobalProfile(out IntPtr profile)
    {
        IntPtr p = IntPtr.Zero;
        int r = NvapiRuntime.GetCurrentGlobalProfile(_session, &p);
        profile = p;
        return r == NvapiLayout.Ok && p == IntPtr.Zero ? NvapiLayout.ProfileNotFound : r;
    }

    public int FindProfileByName(string profileName, out IntPtr profile)
    {
        profile = IntPtr.Zero;
        ushort* name = stackalloc ushort[NvapiLayout.UnicodeStringMax];
        if (!NvapiLayout.Write(name, profileName)) return NvapiLayout.ProfileNotFound;
        IntPtr p = IntPtr.Zero;
        int r = NvapiRuntime.FindProfileByName(_session, name, &p);
        profile = p;
        return r == NvapiLayout.Ok && p == IntPtr.Zero ? NvapiLayout.ProfileNotFound : r;
    }

    public string? GetProfileName(IntPtr profile)
    {
        var info = (NvapiLayout.DrsProfile*)NativeMemory.AllocZeroed((nuint)sizeof(NvapiLayout.DrsProfile));
        try
        {
            info->Version = NvapiLayout.MakeVersion(NvapiLayout.ProfileSize, 1);
            int r = NvapiRuntime.GetProfileInfo(_session, profile, info);
            if (r != NvapiLayout.Ok) { Log.Debug(Src, $"NvAPI_DRS_GetProfileInfo fehlgeschlagen (NvAPI_Status {r})"); return null; }
            string name = NvapiLayout.Read(info->ProfileName);
            return name.Length == 0 ? null : name;
        }
        finally { NativeMemory.Free(info); }
    }

    /// <summary>
    /// Reads a DWORD setting. InProfile = the value is stored in this profile (location CURRENT), IsPredefined = it is
    /// NVIDIA's predefined value rather than a user value. SETTING_NOT_FOUND when neither the profile nor its parents have it.
    /// </summary>
    public int GetDword(IntPtr profile, uint settingId, out NvDwordSetting value)
    {
        value = default;
        var s = (NvapiLayout.DrsSetting*)NativeMemory.AllocZeroed((nuint)sizeof(NvapiLayout.DrsSetting));
        try
        {
            s->Version = NvapiLayout.MakeVersion(NvapiLayout.SettingSize, 1);
            int r = NvapiRuntime.GetSetting(_session, profile, settingId, s);
            if (r != NvapiLayout.Ok) return r;
            if (s->SettingType != NvapiLayout.DwordType || s->SettingId != settingId) return NvapiLayout.IncompatibleStructVersion;
            value = new NvDwordSetting(s->CurrentU32, s->SettingLocation == NvapiLayout.LocationCurrent, s->IsCurrentPredefined != 0);
            return r;
        }
        finally { NativeMemory.Free(s); }
    }

    public int SetDword(IntPtr profile, uint settingId, uint value)
    {
        var s = (NvapiLayout.DrsSetting*)NativeMemory.AllocZeroed((nuint)sizeof(NvapiLayout.DrsSetting));
        try
        {
            s->Version = NvapiLayout.MakeVersion(NvapiLayout.SettingSize, 1);
            s->SettingId = settingId;
            s->SettingType = NvapiLayout.DwordType;
            s->CurrentU32 = value;
            return NvapiRuntime.SetSetting(_session, profile, s);
        }
        finally { NativeMemory.Free(s); }
    }

    public int Delete(IntPtr profile, uint settingId) => NvapiRuntime.DeleteProfileSetting(_session, profile, settingId);

    public int Save() => NvapiRuntime.SaveSettings(_session);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_session != IntPtr.Zero)
            {
                int r = NvapiRuntime.DestroySession(_session);
                if (r != NvapiLayout.Ok) Log.Debug(Src, $"NvAPI_DRS_DestroySession meldet NvAPI_Status {r}");
            }
        }
        catch (Exception ex) { Log.Warn(Src, "NvAPI_DRS_DestroySession fehlgeschlagen", ex); }
        finally
        {
            _session = IntPtr.Zero;
            Monitor.Exit(NvapiRuntime.Gate);
        }
    }
}
