// =====================================================================================
//  Intel backend of the driver FPS limiter: IGCL ctlGetSet3DFeature with CTL_3D_FEATURE_FRAME_LIMIT (= 2), global
//  setting of the adapter (ApplicationName = NULL, as in the IGCL frame-limit sample). Layouts from
//  intel/drivers.gpu.control-library (master) include/igcl_api.h – no #pragma pack, natural MSVC x64 alignment:
//    ctl_3d_feature_getset_t { uint32 Size; uint8 Version; ctl_3d_feature_t FeatureType; char* ApplicationName;
//      int8 ApplicationNameLength; bool bSet; ctl_property_value_type_t ValueType; ctl_property_t Value;
//      int32 CustomValueSize; void* pCustomValue; }                         → 56 bytes, Value at 32
//    ctl_property_t (union): largest members ctl_property_int_t { bool Enable; int32 Value; } → 8 bytes, align 4
//    ctl_3d_feature_caps_t { uint32 Size; uint8 Version; uint32 NumSupportedFeatures; ctl_3d_feature_details_t* }
//                                                                         → 24 bytes
//    ctl_3d_feature_details_t { FeatureType; ValueType; ctl_property_info_t Value (union, 24 bytes, align 8 because of
//      ctl_property_info_enum_t's uint64); int32 CustomValueSize; void* pCustomValue; bool PerAppSupport;
//      int64 ConflictingFeatures; int16 FeatureMiscSupport; int16 Reserved, Reserved1, Reserved2 } → 72 bytes
//    ctl_property_info_int_t { bool DefaultEnable; ctl_property_range_info_int_t { int32 min, max, step, default } }
//    CTL_PROPERTY_VALUE_TYPE_INT32 = 2; CTL_3D_FEATURE_MISC_FLAG_LIVE_CHANGE = bit 4.
//  The struct sizes are checked at run time against these numbers; any mismatch disables the backend (no native call).
//  Caps are queried with the two-call pattern of Samples/3D_Feature_Samples (count first, then the array).
//  ReadVrrEnabled returns null: IGCL's adaptive-sync features are custom structures whose state semantics are not
//  needed here and are not verified.
// =====================================================================================
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal static class IgclLimiterLayout
{
    public const int FeatureFrameLimit = 2;     // CTL_3D_FEATURE_FRAME_LIMIT
    public const int ValueTypeInt32 = 2;        // CTL_PROPERTY_VALUE_TYPE_INT32
    public const int MiscFlagLiveChange = 1 << 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyInt
    {
        public byte Enable;   // bool
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FeatureGetSet
    {
        public uint Size;
        public byte Version;
        public int FeatureType;
        public IntPtr ApplicationName;
        public sbyte ApplicationNameLength;
        public byte bSet;
        public int ValueType;
        public PropertyInt Value;          // ctl_property_t union, IntType member (8 bytes)
        public int CustomValueSize;
        public IntPtr pCustomValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FeatureCaps
    {
        public uint Size;
        public byte Version;
        public uint NumSupportedFeatures;
        public IntPtr pFeatureDetails;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    public struct FeatureDetails
    {
        [FieldOffset(0)] public int FeatureType;
        [FieldOffset(4)] public int ValueType;
        [FieldOffset(8)] public byte IntDefaultEnable;     // ctl_property_info_int_t.DefaultEnable
        [FieldOffset(12)] public int IntMin;               // RangeInfo.min_possible_value
        [FieldOffset(16)] public int IntMax;
        [FieldOffset(20)] public int IntStep;
        [FieldOffset(24)] public int IntDefault;
        [FieldOffset(32)] public int CustomValueSize;
        [FieldOffset(40)] public IntPtr pCustomValue;
        [FieldOffset(48)] public byte PerAppSupport;
        [FieldOffset(56)] public long ConflictingFeatures;
        [FieldOffset(64)] public short FeatureMiscSupport;
    }

    public const int GetSetSize = 56;
    public const int GetSetValueOffset = 32;
    public const int CapsSize = 24;
    public const int DetailsSize = 72;

    /// <summary>True when the managed layouts match igcl_api.h on this platform (x64).</summary>
    public static bool LayoutsMatch()
    {
        try
        {
            return IntPtr.Size == 8
                   && Marshal.SizeOf<FeatureGetSet>() == GetSetSize
                   && (int)Marshal.OffsetOf<FeatureGetSet>(nameof(FeatureGetSet.Value)) == GetSetValueOffset
                   && Marshal.SizeOf<FeatureCaps>() == CapsSize
                   && Marshal.SizeOf<FeatureDetails>() == DetailsSize;
        }
        catch { return false; }
    }
}

internal readonly record struct IgclFrameLimitCaps(int Min, int Max, bool PerApp, bool LiveChange);
internal readonly record struct IgclFrameLimitValue(bool Enabled, int Value);

internal sealed unsafe partial class IgclSession
{
    private delegate* unmanaged[Cdecl]<IntPtr, IgclLimiterLayout.FeatureGetSet*, int> _getSet3D;
    private delegate* unmanaged[Cdecl]<IntPtr, IgclLimiterLayout.FeatureCaps*, int> _caps3D;
    private bool _exports3DTried;

    /// <summary>Caller holds _gate.</summary>
    private bool Ensure3DExports()
    {
        if (_exports3DTried) return _getSet3D != null && _caps3D != null;
        _exports3DTried = true;
        if (_lib == IntPtr.Zero || !IgclLimiterLayout.LayoutsMatch()) return false;
        if (NativeLibrary.TryGetExport(_lib, "ctlGetSet3DFeature", out var pGetSet)) _getSet3D = (delegate* unmanaged[Cdecl]<IntPtr, IgclLimiterLayout.FeatureGetSet*, int>)pGetSet;
        if (NativeLibrary.TryGetExport(_lib, "ctlGetSupported3DCapabilities", out var pCaps)) _caps3D = (delegate* unmanaged[Cdecl]<IntPtr, IgclLimiterLayout.FeatureCaps*, int>)pCaps;
        return _getSet3D != null && _caps3D != null;
    }

    /// <summary>Frame-limit capability of the device; null when the feature is not offered (or not as INT32).</summary>
    public IgclFrameLimitCaps? GetFrameLimitCaps(int index)
    {
        lock (_gate)
        {
            if (_disposed || _api == IntPtr.Zero || index < 0 || index >= _devices.Length || !Ensure3DExports()) return null;
            try
            {
                var caps = new IgclLimiterLayout.FeatureCaps { Size = (uint)sizeof(IgclLimiterLayout.FeatureCaps), Version = 0 };
                int r = _caps3D(_devices[index], &caps);
                if (r != 0 || caps.NumSupportedFeatures == 0 || caps.NumSupportedFeatures > 64)
                {
                    Log.Debug(Src, $"ctlGetSupported3DCapabilities: 0x{r:X8}, {caps.NumSupportedFeatures} Features");
                    return null;
                }
                uint count = caps.NumSupportedFeatures;
                var details = new IgclLimiterLayout.FeatureDetails[count]; // zeroed: pCustomValue = NULL for every entry
                fixed (IgclLimiterLayout.FeatureDetails* pd = details)
                {
                    caps.pFeatureDetails = (IntPtr)pd;
                    r = _caps3D(_devices[index], &caps);
                }
                if (r != 0) { Log.Debug(Src, $"ctlGetSupported3DCapabilities (Liste): 0x{r:X8}"); return null; }
                int n = (int)Math.Min(count, caps.NumSupportedFeatures);
                for (int i = 0; i < n; i++)
                {
                    ref var d = ref details[i];
                    if (d.FeatureType != IgclLimiterLayout.FeatureFrameLimit) continue;
                    if (d.ValueType != IgclLimiterLayout.ValueTypeInt32) { Log.Info(Src, $"Frame-Limit hat unerwarteten Werttyp {d.ValueType}"); return null; }
                    if (d.IntMin < 0 || d.IntMax <= 0 || d.IntMax < d.IntMin || d.IntMax > 10000)
                    { Log.Info(Src, $"Frame-Limit-Bereich unplausibel ({d.IntMin}..{d.IntMax})"); return null; }
                    return new IgclFrameLimitCaps(Math.Max(1, d.IntMin), d.IntMax, d.PerAppSupport != 0,
                        (d.FeatureMiscSupport & IgclLimiterLayout.MiscFlagLiveChange) != 0);
                }
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "IGCL-3D-Fähigkeiten nicht lesbar", ex);
                return null;
            }
        }
    }

    /// <summary>Reads the frame limit: global when <paramref name="appName"/> is null, else for that exe name.</summary>
    public IgclFrameLimitValue? GetFrameLimit(int index, string? appName)
    {
        lock (_gate)
        {
            if (_disposed || _api == IntPtr.Zero || index < 0 || index >= _devices.Length || !Ensure3DExports()) return null;
            try
            {
                var f = NewGetSet(set: false);
                int r;
                if (appName != null)
                {
                    if (appName.Length == 0 || appName.Length > 120) return null;
                    byte[] name = System.Text.Encoding.ASCII.GetBytes(appName + "\0");
                    fixed (byte* pn = name)
                    {
                        f.ApplicationName = (IntPtr)pn;
                        f.ApplicationNameLength = (sbyte)appName.Length;
                        r = _getSet3D(_devices[index], &f);
                    }
                }
                else r = _getSet3D(_devices[index], &f);
                if (r != 0) { Log.Debug(Src, $"ctlGetSet3DFeature(Frame-Limit lesen) 0x{r:X8}"); return null; }
                return new IgclFrameLimitValue(f.Value.Enable != 0, f.Value.Value);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "IGCL-Frame-Limit nicht lesbar", ex);
                return null;
            }
        }
    }

    /// <summary>Sets the GLOBAL frame limit of the device and verifies it by read-back.</summary>
    public bool SetGlobalFrameLimit(int index, bool enable, int value)
    {
        lock (_gate)
        {
            if (_disposed || _api == IntPtr.Zero || index < 0 || index >= _devices.Length || !Ensure3DExports()) return false;
            try
            {
                var f = NewGetSet(set: true);
                f.Value = new IgclLimiterLayout.PropertyInt { Enable = enable ? (byte)1 : (byte)0, Value = value };
                int r = _getSet3D(_devices[index], &f);
                if (r != 0) { Log.Warn(Src, $"ctlGetSet3DFeature(Frame-Limit setzen) 0x{r:X8}"); return false; }
                var g = NewGetSet(set: false);
                r = _getSet3D(_devices[index], &g);
                if (r != 0) { Log.Warn(Src, $"ctlGetSet3DFeature(Frame-Limit Kontrolle) 0x{r:X8}"); return false; }
                bool enabledNow = g.Value.Enable != 0;
                return enabledNow == enable && (!enable || g.Value.Value == value);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "IGCL-Frame-Limit konnte nicht gesetzt werden", ex);
                return false;
            }
        }
    }

    private static IgclLimiterLayout.FeatureGetSet NewGetSet(bool set) => new()
    {
        Size = (uint)sizeof(IgclLimiterLayout.FeatureGetSet),
        Version = 0,
        FeatureType = IgclLimiterLayout.FeatureFrameLimit,
        ApplicationName = IntPtr.Zero,
        ApplicationNameLength = 0,
        bSet = set ? (byte)1 : (byte)0,
        ValueType = IgclLimiterLayout.ValueTypeInt32,
        CustomValueSize = 0,
        pCustomValue = IntPtr.Zero,
    };
}

/// <summary>Journal payload of <see cref="ChangeKinds.IgclFrameLimit"/>.</summary>
internal sealed record IgclFrameLimitJournalData(uint DeviceId, string GpuName, long Luid, bool WasEnabled, int OriginalValue, int AppliedFps)
{
    public Dictionary<string, string> ToData() => new()
    {
        ["deviceId"] = DeviceId.ToString("X4", System.Globalization.CultureInfo.InvariantCulture),
        ["gpuName"] = GpuName,
        ["luid"] = Luid.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["wasEnabled"] = FrameLimiterShared.Str(WasEnabled),
        ["originalValue"] = FrameLimiterShared.Str(OriginalValue),
        ["appliedFps"] = FrameLimiterShared.Str(AppliedFps),
    };

    public static IgclFrameLimitJournalData? TryParse(JournalEntry entry, out string? reason)
    {
        reason = null;
        if (!uint.TryParse(entry.Get("deviceId"), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint deviceId) || deviceId == 0)
        { reason = "ungültige 'deviceId'"; return null; }
        long.TryParse(entry.Get("luid", "0"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long luid);
        if (!FrameLimiterShared.TryBool(entry.Get("wasEnabled"), out bool wasEnabled)) { reason = "ohne gültiges 'wasEnabled'"; return null; }
        if (!FrameLimiterShared.TryInt(entry.Get("originalValue"), out int original) || original < 0 || original > FrameLimiterShared.AbsoluteMaxFps)
        { reason = "ungültiger 'originalValue'"; return null; }
        if (wasEnabled && original == 0) { reason = "aktives Limit ohne Wert"; return null; }
        FrameLimiterShared.TryInt(entry.Get("appliedFps", "0"), out int applied);
        return new IgclFrameLimitJournalData(deviceId, entry.Get("gpuName"), luid, wasEnabled, original, applied);
    }
}

internal static class IgclGpuMatch
{
    /// <summary>Device for the game adapter (LUID, else unique PCI device id); null adapter → the only device, if exactly one.</summary>
    public static int Resolve(IgclSession s, GpuAdapter? adapter)
    {
        if (adapter != null) return s.Match(adapter);
        return s.Gpus.Count == 1 ? 0 : -1;
    }

    /// <summary>Re-identifies a journaled device: LUID (same boot) with matching device id, else the unique device id.</summary>
    public static int ResolveJournaled(IReadOnlyList<IgclGpuInfo> gpus, uint deviceId, long luid, string name)
    {
        var byLuid = gpus.FirstOrDefault(g => luid != 0 && g.Luid == luid && g.DeviceId == deviceId);
        if (byLuid != null) return byLuid.Index;
        var byId = gpus.Where(g => g.DeviceId == deviceId).ToList();
        if (byId.Count == 1) return byId[0].Index;
        var byName = byId.Where(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count == 1 ? byName[0].Index : -1;
    }
}

internal sealed class IntelFrameLimiter : IFrameLimiter
{
    private const string Src = "FrameLimiter";
    private const string SourceName = "Intel Grafiksoftware: Frame-Limit";

    private static string? CheckPreconditions(GpuAdapter? gameAdapter)
    {
        if (gameAdapter is { } a && a.VendorId != Dxgi.VendorIntel) return "Das Spiel läuft nicht auf einer Intel-Grafikkarte.";
        if (!IgclLimiterLayout.LayoutsMatch()) return "Die Intel-Treiberschnittstelle wird auf dieser Plattform nicht unterstützt.";
        if (!IgclSession.IsLibraryPresent()) return "Intel-Treiberschnittstelle (IGCL) nicht gefunden – Intel-Grafiktreiber installiert?";
        return null;
    }

    public LimiterCapability Probe(GpuAdapter? gameAdapter, string gameExeName)
    {
        try
        {
            string? reason = CheckPreconditions(gameAdapter);
            if (reason != null) return LimiterCapability.Unsupported(LimiterVendor.Intel, reason);
            using var s = IgclSession.Open(out string? error);
            if (s == null) return LimiterCapability.Unsupported(LimiterVendor.Intel, $"Intel-Treiberschnittstelle nicht verfügbar ({error}).");
            int idx = IgclGpuMatch.Resolve(s, gameAdapter);
            if (idx < 0) return LimiterCapability.Unsupported(LimiterVendor.Intel, "Die Spiel-GPU ist in der Intel-Treiberschnittstelle nicht zu finden.");
            var caps = s.GetFrameLimitCaps(idx);
            if (caps == null) return LimiterCapability.Unsupported(LimiterVendor.Intel, "Diese Intel-GPU bzw. dieser Treiber bietet kein Frame-Limit an.");
            var global = s.GetFrameLimit(idx, null);
            if (global == null) return LimiterCapability.Unsupported(LimiterVendor.Intel, "Das Intel-Frame-Limit ist nicht lesbar.");
            // A per-game limit set by the user overrides the global one this app changes – the change would not reach the game.
            string? exe = FrameLimiterShared.NormalizeExeName(gameExeName);
            if (exe != null && caps.Value.PerApp && s.GetFrameLimit(idx, exe) is { Enabled: true } own && !global.Value.Enabled)
                return LimiterCapability.Unsupported(LimiterVendor.Intel,
                    $"Für „{exe}“ ist in der Intel-Grafiksoftware bereits ein eigenes Frame-Limit ({own.Value} FPS) gesetzt.");
            return new LimiterCapability(LimiterVendor.Intel, true, null, caps.Value.Min, caps.Value.Max, PerApplication: false)
            {
                ReportedLiveChange = caps.Value.LiveChange,
            };
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Intel-FPS-Limit: Prüfung fehlgeschlagen", ex);
            return LimiterCapability.Unsupported(LimiterVendor.Intel, "Prüfung des Intel-FPS-Limits fehlgeschlagen.");
        }
    }

    public ExistingDriverLimit? ReadExisting(GpuAdapter? gameAdapter, string gameExeName)
    {
        try
        {
            if (CheckPreconditions(gameAdapter) != null) return null;
            using var s = IgclSession.Open(out _);
            if (s == null) return null;
            int idx = IgclGpuMatch.Resolve(s, gameAdapter);
            if (idx < 0 || s.GetFrameLimitCaps(idx) is not { } caps) return null;
            string? exe = FrameLimiterShared.NormalizeExeName(gameExeName);
            if (exe != null && caps.PerApp && s.GetFrameLimit(idx, exe) is { Enabled: true } own && own.Value > 0)
                return new ExistingDriverLimit(true, own.Value, $"{SourceName} („{exe}“)");
            var global = s.GetFrameLimit(idx, null);
            if (global == null) return null;
            return global.Value.Enabled && global.Value.Value > 0
                ? new ExistingDriverLimit(true, global.Value.Value, SourceName + " (global)")
                : new ExistingDriverLimit(false, null, SourceName + " (global)");
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Intel-FPS-Limit: bestehendes Limit nicht lesbar", ex);
            return null;
        }
    }

    /// <summary>Not implemented for IGCL (see file header) → null.</summary>
    public bool? ReadVrrEnabled(GpuAdapter? gameAdapter) => null;

    public bool Apply(int fps, GpuAdapter? gameAdapter, string gameExeName, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        entryIds = Array.Empty<string>();
        try
        {
            if (journal == null) { Log.Warn(Src, "Intel-FPS-Limit ohne Journal aufgerufen"); return false; }
            string? reason = CheckPreconditions(gameAdapter);
            if (reason != null) { Log.Info(Src, "Intel-FPS-Limit: " + reason); return false; }

            JournalEntry? entry;
            bool ok;
            using (var s = IgclSession.Open(out string? error))
            {
                if (s == null) { Log.Info(Src, $"Intel-FPS-Limit: IGCL nicht verfügbar ({error})"); return false; }
                int idx = IgclGpuMatch.Resolve(s, gameAdapter);
                if (idx < 0) { Log.Info(Src, "Intel-FPS-Limit: Spiel-GPU nicht in IGCL gefunden"); return false; }
                var info = s.Gpus[idx];
                if (s.GetFrameLimitCaps(idx) is not { } caps) { Log.Info(Src, $"Intel-FPS-Limit: {info.Name} bietet kein Frame-Limit"); return false; }
                if (fps < caps.Min || fps > caps.Max) { Log.Warn(Src, $"Intel-FPS-Limit: {fps} FPS liegt außerhalb von {caps.Min}..{caps.Max}"); return false; }
                var orig = s.GetFrameLimit(idx, null);
                if (orig == null) { Log.Warn(Src, "Intel-FPS-Limit: Ausgangswert nicht lesbar"); return false; }
                if (orig.Value.Value < 0 || orig.Value.Value > FrameLimiterShared.AbsoluteMaxFps || (orig.Value.Enabled && orig.Value.Value == 0))
                { Log.Warn(Src, $"Intel-FPS-Limit: unerwarteter Ausgangswert {orig.Value.Value} – keine Änderung"); return false; }

                var payload = new IgclFrameLimitJournalData(info.DeviceId, info.Name, info.Luid, orig.Value.Enabled, orig.Value.Value, fps);
                entry = FrameLimiterShared.Record(journal, ChangeKinds.IgclFrameLimit, $"Intel FPS-Limit {fps} FPS ({info.Name})", payload.ToData());
                if (entry == null) return false;

                ok = s.SetGlobalFrameLimit(idx, true, fps);
                if (ok)
                    Log.Info(Src, $"Intel-FPS-Limit gesetzt: {fps} FPS global auf {info.Name} (vorher {(orig.Value.Enabled ? $"{orig.Value.Value} FPS" : "aus")})");
            }
            if (!ok)
            {
                Log.Warn(Src, $"Intel-FPS-Limit {fps} FPS nicht bestätigt – wird zurückgenommen");
                FrameLimiterShared.RollBack(journal, entry!, new IgclFrameLimitRestoreHandler());
                return false;
            }
            entryIds = new[] { entry!.Id };
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Intel-FPS-Limit konnte nicht gesetzt werden", ex);
            return false;
        }
    }

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() => new IRestoreHandler[] { new IgclFrameLimitRestoreHandler() };
}

/// <summary>Restores the global IGCL frame limit (enabled flag + value). Idempotent, never throws, opens IGCL on demand.</summary>
internal sealed class IgclFrameLimitRestoreHandler : IRestoreHandler
{
    private const string Src = "FrameLimiter";
    private readonly Func<bool> _libraryPresent;

    public IgclFrameLimitRestoreHandler() : this(null) { }

    /// <summary>Test seam: <paramref name="libraryPresent"/> replaces the ControlLib.dll presence check.</summary>
    internal IgclFrameLimitRestoreHandler(Func<bool>? libraryPresent)
    {
        _libraryPresent = libraryPresent ?? IgclSession.IsLibraryPresent;
    }

    public string Kind => ChangeKinds.IgclFrameLimit;

    public bool Restore(JournalEntry entry)
    {
        try
        {
            var d = IgclFrameLimitJournalData.TryParse(entry, out string? rejected);
            if (d == null)
            {
                Log.Warn(Src, $"IgclFrameLimit-Eintrag {entry.Id} abgelehnt: {rejected} – verworfen, nichts geändert");
                return true;
            }
            if (!_libraryPresent())
            {
                Log.Warn(Src, "Intel-FPS-Limit kann nicht wiederhergestellt werden: ControlLib.dll fehlt (Treiber entfernt?)");
                return true;
            }
            if (!IgclLimiterLayout.LayoutsMatch()) { Log.Warn(Src, "Intel-FPS-Limit: IGCL-Layout passt nicht – nichts geändert"); return true; }
            using var s = IgclSession.Open(out string? error);
            if (s == null)
            {
                Log.Warn(Src, $"Intel-FPS-Limit: IGCL nicht verfügbar ({error}) – erneuter Versuch später");
                return false;
            }
            int idx = IgclGpuMatch.ResolveJournaled(s.Gpus, d.DeviceId, d.Luid, d.GpuName);
            if (idx < 0)
            {
                Log.Warn(Src, $"Intel-FPS-Limit: GPU '{d.GpuName}' (0x{d.DeviceId:X4}) nicht mehr eindeutig vorhanden – nichts wiederherzustellen");
                return true;
            }
            var cur = s.GetFrameLimit(idx, null);
            if (cur == null)
            {
                if (s.GetFrameLimitCaps(idx) == null) { Log.Info(Src, "Intel-Frame-Limit wird nicht mehr angeboten – nichts wiederherzustellen"); return true; }
                Log.Warn(Src, "Intel-Frame-Limit nicht lesbar – erneuter Versuch später");
                return false;
            }
            if (cur.Value.Enabled == d.WasEnabled && (!d.WasEnabled || cur.Value.Value == d.OriginalValue))
            {
                Log.Info(Src, "Intel-FPS-Limit ist bereits im ursprünglichen Zustand");
                return true;
            }
            if (!s.SetGlobalFrameLimit(idx, d.WasEnabled, d.OriginalValue))
            {
                Log.Warn(Src, "Intel-FPS-Limit konnte nicht zurückgesetzt werden – erneuter Versuch später");
                return false;
            }
            Log.Info(Src, $"Intel-FPS-Limit wiederhergestellt: {(d.WasEnabled ? $"{d.OriginalValue} FPS" : "aus")} ({s.Gpus[idx].Name})");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Intel-FPS-Limit: Wiederherstellung fehlgeschlagen", ex);
            return false;
        }
    }
}
