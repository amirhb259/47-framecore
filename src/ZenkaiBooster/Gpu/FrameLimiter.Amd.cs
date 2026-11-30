// =====================================================================================
//  AMD backend of the driver FPS limiter: ADLX IADLX3DFrameRateTargetControl (FRTC, a global per-GPU setting) and
//  FreeSync state through IADLXDisplayFreeSync.
//  Vtable slots verified against GPUOpen-LibrariesAndSDKs/ADLX (main), SDK/Include:
//    I3DSettings.h  IADLX3DFrameRateTargetControlVtbl: Acquire 0, Release 1, QueryInterface 2, IsSupported 3,
//                   IsEnabled 4, GetFPSRange 5 (ADLX_IntRange*), GetFPS 6, SetEnabled 7 (adlx_bool), SetFPS 8 (adlx_int)
//    ADLXStructures.h ADLX_IntRange { adlx_int minValue, maxValue, step }
//    ISystem.h      IADLXSystemVtbl (no Acquire/Release): GetDisplaysServices 3
//    IDisplays.h    IADLXDisplayServicesVtbl: GetDisplays 4, GetFreeSync 10
//                   IADLXDisplayListVtbl: Size 3, At_DisplayList 11;  IADLXDisplayVtbl: GetGPU 12
//    IDisplaySettings.h IADLXFreeSyncVtbl: IsSupported 3, IsEnabled 4
//  adlx_bool is a 1-byte bool (ADLXDefines.h). Threading / lifetime follow Adlx.cs: every native call under
//  AdlxRuntime.Gate, every acquired interface released in a finally block, ADLX itself held through an AdlxSession.
// =====================================================================================
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal readonly record struct AdlxFrtcState(bool Supported, bool Enabled, int? Fps, int MinFps, int MaxFps, int Step);

internal static class AdlxLimiterVtbl
{
    // IADLX3DFrameRateTargetControl (I3DSettings.h)
    public const int Frtc_IsSupported = 3;
    public const int Frtc_IsEnabled = 4;
    public const int Frtc_GetFPSRange = 5;
    public const int Frtc_GetFPS = 6;
    public const int Frtc_SetEnabled = 7;
    public const int Frtc_SetFPS = 8;

    // IADLXSystem (ISystem.h)
    public const int System_GetDisplaysServices = 3;

    // IADLXDisplayServices (IDisplays.h)
    public const int DisplayServices_GetDisplays = 4;
    public const int DisplayServices_GetFreeSync = 10;

    // IADLXDisplayList (IDisplays.h)
    public const int DisplayList_At = 11;

    // IADLXDisplay (IDisplays.h)
    public const int Display_GetGPU = 12;

    // IADLXDisplayFreeSync (IDisplaySettings.h)
    public const int FreeSync_IsSupported = 3;
    public const int FreeSync_IsEnabled = 4;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AdlxIntRange
{
    public int MinValue;
    public int MaxValue;
    public int Step;
}

internal static unsafe partial class AdlxRuntime
{
    /// <summary>Full FRTC state incl. the range; null when ADLX cannot read it.</summary>
    public static AdlxFrtcState? GetFrtcFull(int index)
    {
        lock (Gate)
        {
            void* gpu = GpuPtr(index);
            if (gpu == null || _settings3D == null) return null;
            try
            {
                void* frtc = Get3DFeature(AdlxVtbl.S3D_GetFrameRateTargetControl, gpu, out int r);
                if (frtc == null) { Log.Debug(Src, $"GetFrameRateTargetControl fehlgeschlagen (ADLX_RESULT {r})"); return null; }
                try { return ReadFrtc(frtc); }
                finally { ReleaseIface(frtc); }
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "FRTC-Status konnte nicht gelesen werden", ex);
                return null;
            }
        }
    }

    private static AdlxFrtcState? ReadFrtc(void* frtc)
    {
        if (GetBool(frtc, AdlxLimiterVtbl.Frtc_IsSupported) != true) return new AdlxFrtcState(false, false, null, 0, 0, 0);
        bool? enabled = GetBool(frtc, AdlxLimiterVtbl.Frtc_IsEnabled);
        if (enabled is null) return null;
        int? fps = GetInt(frtc, AdlxLimiterVtbl.Frtc_GetFPS);
        AdlxIntRange range = default;
        int r = ((delegate* unmanaged[Stdcall]<void*, AdlxIntRange*, int>)Fn(frtc, AdlxLimiterVtbl.Frtc_GetFPSRange))(frtc, &range);
        if (!Succeeded(r) || range.MinValue <= 0 || range.MaxValue < range.MinValue || range.MaxValue > 10000)
        {
            Log.Debug(Src, $"FRTC GetFPSRange fehlgeschlagen/unplausibel (ADLX_RESULT {r}, {range.MinValue}..{range.MaxValue})");
            return null;
        }
        return new AdlxFrtcState(true, enabled.Value, fps is > 0 ? fps : null, range.MinValue, range.MaxValue, Math.Max(1, range.Step));
    }

    /// <summary>
    /// Sets FRTC to <paramref name="enable"/> / <paramref name="fps"/> and verifies by read-back. Enabling: SetEnabled(true)
    /// then SetFPS. Disabling: SetFPS first (while the feature may still accept it, failure only logged) then
    /// SetEnabled(false); verification then only requires the disabled state. Touches nothing but FRTC.
    /// </summary>
    public static bool SetFrtc(int index, bool enable, int? fps)
    {
        lock (Gate)
        {
            void* gpu = GpuPtr(index);
            if (gpu == null || _settings3D == null) return false;
            try
            {
                void* frtc = Get3DFeature(AdlxVtbl.S3D_GetFrameRateTargetControl, gpu, out int r);
                if (frtc == null) { Log.Warn(Src, $"GetFrameRateTargetControl fehlgeschlagen (ADLX_RESULT {r})"); return false; }
                try
                {
                    if (GetBool(frtc, AdlxLimiterVtbl.Frtc_IsSupported) != true) return false;
                    var setEnabled = (delegate* unmanaged[Stdcall]<void*, byte, int>)Fn(frtc, AdlxLimiterVtbl.Frtc_SetEnabled);
                    var setFps = (delegate* unmanaged[Stdcall]<void*, int, int>)Fn(frtc, AdlxLimiterVtbl.Frtc_SetFPS);
                    if (enable)
                    {
                        r = setEnabled(frtc, 1);
                        if (!Succeeded(r)) { Log.Warn(Src, $"FRTC SetEnabled(true) fehlgeschlagen (ADLX_RESULT {r})"); return false; }
                        if (fps is { } f)
                        {
                            r = setFps(frtc, f);
                            if (!Succeeded(r)) { Log.Warn(Src, $"FRTC SetFPS({f}) fehlgeschlagen (ADLX_RESULT {r})"); return false; }
                        }
                    }
                    else
                    {
                        if (fps is { } f)
                        {
                            r = setFps(frtc, f);
                            if (!Succeeded(r)) Log.Debug(Src, $"FRTC SetFPS({f}) vor dem Deaktivieren fehlgeschlagen (ADLX_RESULT {r})");
                        }
                        r = setEnabled(frtc, 0);
                        if (!Succeeded(r)) { Log.Warn(Src, $"FRTC SetEnabled(false) fehlgeschlagen (ADLX_RESULT {r})"); return false; }
                    }
                    var after = ReadFrtc(frtc);
                    if (after is not { Supported: true } a || a.Enabled != enable) return false;
                    return !enable || fps is null || a.Fps == fps;
                }
                finally { ReleaseIface(frtc); }
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "FRTC konnte nicht gesetzt werden", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// FreeSync state of the displays driven by this GPU: true when FreeSync is enabled on at least one of them, false when
    /// all could be read and none has it enabled, null when no display hangs on this GPU (e.g. hybrid laptop) or any read
    /// failed.
    /// </summary>
    public static bool? ReadFreeSync(int index)
    {
        lock (Gate)
        {
            void* gpu = GpuPtr(index);
            if (gpu == null || _system == null || index >= _infos.Length) return null;
            int targetUid = _infos[index].UniqueId;
            void* services = null, list = null;
            try
            {
                int r = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Fn(_system, AdlxLimiterVtbl.System_GetDisplaysServices))(_system, &services);
                if (!Succeeded(r) || services == null) { services = null; Log.Debug(Src, $"GetDisplaysServices fehlgeschlagen (ADLX_RESULT {r})"); return null; }
                r = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Fn(services, AdlxLimiterVtbl.DisplayServices_GetDisplays))(services, &list);
                if (!Succeeded(r) || list == null) { list = null; Log.Debug(Src, $"GetDisplays fehlgeschlagen (ADLX_RESULT {r})"); return null; }

                uint count = ((delegate* unmanaged[Stdcall]<void*, uint>)Fn(list, AdlxVtbl.List_Size))(list);
                if (count > 32) count = 32;
                int onGpu = 0;
                bool anyEnabled = false;
                for (uint i = 0; i < count; i++)
                {
                    void* display = null;
                    r = ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Fn(list, AdlxLimiterVtbl.DisplayList_At))(list, i, &display);
                    if (!Succeeded(r) || display == null) return null;
                    try
                    {
                        void* dgpu = null;
                        r = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Fn(display, AdlxLimiterVtbl.Display_GetGPU))(display, &dgpu);
                        if (!Succeeded(r) || dgpu == null) return null;
                        int? uid;
                        try { uid = GetInt(dgpu, AdlxVtbl.Gpu_UniqueId); }
                        finally { ReleaseIface(dgpu); }
                        if (uid is null) return null;
                        if (uid.Value != targetUid) continue;

                        onGpu++;
                        void* fs = null;
                        r = ((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Fn(services, AdlxLimiterVtbl.DisplayServices_GetFreeSync))(services, display, &fs);
                        if (!Succeeded(r) || fs == null) return null;
                        try
                        {
                            bool? supported = GetBool(fs, AdlxLimiterVtbl.FreeSync_IsSupported);
                            if (supported is null) return null;
                            if (!supported.Value) continue;
                            bool? enabled = GetBool(fs, AdlxLimiterVtbl.FreeSync_IsEnabled);
                            if (enabled is null) return null;
                            anyEnabled |= enabled.Value;
                        }
                        finally { ReleaseIface(fs); }
                    }
                    finally { ReleaseIface(display); }
                }
                return onGpu == 0 ? null : anyEnabled;
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "FreeSync-Status konnte nicht gelesen werden", ex);
                return null;
            }
            finally
            {
                ReleaseIface(list);
                ReleaseIface(services);
            }
        }
    }
}

/// <summary>ADLX GPU list ↔ DXGI adapter mapping shared by the AMD limiter and its restore handler.</summary>
internal static class AdlxGpuMatch
{
    /// <summary>Same rules as GpuManager: device id (+ integrated/discrete type, name), then name, then type. -1 = no AMD GPU for this adapter.</summary>
    public static int Resolve(IReadOnlyList<AdlxGpuInfo> gpus, GpuAdapter? adapter)
    {
        if (gpus.Count == 0) return -1;
        if (adapter == null)
        {
            var d = gpus.FirstOrDefault(g => g.Type == AdlxGpuType.Discrete);
            return d?.Index ?? gpus.OrderByDescending(g => g.TotalVramMb).First().Index;
        }
        if (adapter.VendorId != Dxgi.VendorAmd) return -1;
        var wantType = adapter.IsIntegrated ? AdlxGpuType.Integrated : AdlxGpuType.Discrete;
        var byDevice = gpus.Where(g => g.DeviceId == adapter.DeviceId && (g.VendorId == 0 || g.VendorId == Dxgi.VendorAmd)).ToList();
        if (byDevice.Count > 0)
            return (byDevice.FirstOrDefault(g => g.Type == wantType)
                    ?? byDevice.FirstOrDefault(g => NameEquals(g.Name, adapter.Name))
                    ?? byDevice[0]).Index;
        var byName = gpus.FirstOrDefault(g => NameEquals(g.Name, adapter.Name));
        if (byName != null) return byName.Index;
        return gpus.FirstOrDefault(g => g.Type == wantType)?.Index ?? -1;
    }

    /// <summary>Re-identifies the journaled GPU (unique id / device id first, index only when the entry carries no identity).</summary>
    public static int ResolveJournaled(IReadOnlyList<AdlxGpuInfo> gpus, int gpuIndex, int? uniqueId, uint deviceId)
    {
        bool Matches(AdlxGpuInfo g) => (uniqueId is null || g.UniqueId == uniqueId) && (deviceId == 0 || g.DeviceId == deviceId);
        bool hasIdentity = uniqueId is not null || deviceId != 0;
        if (gpuIndex >= 0 && gpuIndex < gpus.Count && Matches(gpus[gpuIndex])) return gpuIndex;
        if (hasIdentity) return gpus.FirstOrDefault(Matches)?.Index ?? -1;
        return gpuIndex >= 0 && gpuIndex < gpus.Count ? gpuIndex : -1;
    }

    private static bool NameEquals(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Journal payload of <see cref="ChangeKinds.AdlxFrtc"/> (round-trips through JournalEntry.Data).</summary>
internal sealed record AdlxFrtcJournalData(int GpuIndex, int? UniqueId, uint DeviceId, string GpuName, bool WasEnabled, int? OriginalFps, int AppliedFps)
{
    public Dictionary<string, string> ToData() => new()
    {
        ["gpuIndex"] = FrameLimiterShared.Str(GpuIndex),
        ["uniqueId"] = UniqueId is { } u ? FrameLimiterShared.Str(u) : "",
        ["deviceId"] = DeviceId.ToString("X4", System.Globalization.CultureInfo.InvariantCulture),
        ["gpuName"] = GpuName,
        ["wasEnabled"] = FrameLimiterShared.Str(WasEnabled),
        ["originalFps"] = OriginalFps is { } f ? FrameLimiterShared.Str(f) : "",
        ["appliedFps"] = FrameLimiterShared.Str(AppliedFps),
    };

    /// <summary>Parses and validates (replay guard: the journal is user-writable). Null + reason when the entry is not one this app can have written.</summary>
    public static AdlxFrtcJournalData? TryParse(JournalEntry entry, out string? reason)
    {
        reason = null;
        if (!FrameLimiterShared.TryBool(entry.Get("wasEnabled"), out bool wasEnabled)) { reason = "ohne gültiges 'wasEnabled'"; return null; }
        if (!FrameLimiterShared.TryInt(entry.Get("gpuIndex", "-1"), out int gpuIndex) || gpuIndex is < -1 or > 16) { reason = "ungültiger 'gpuIndex'"; return null; }
        int? uid = null;
        string uidRaw = entry.Get("uniqueId");
        if (uidRaw.Length > 0)
        {
            if (!FrameLimiterShared.TryInt(uidRaw, out int u)) { reason = "ungültige 'uniqueId'"; return null; }
            uid = u;
        }
        uint deviceId = 0;
        string devRaw = entry.Get("deviceId");
        if (devRaw.Length > 0 && !uint.TryParse(devRaw, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out deviceId))
        { reason = "ungültige 'deviceId'"; return null; }
        int? originalFps = null;
        string fpsRaw = entry.Get("originalFps");
        if (fpsRaw.Length > 0)
        {
            if (!FrameLimiterShared.TryInt(fpsRaw, out int f) || f is < 1 or > FrameLimiterShared.AbsoluteMaxFps) { reason = "ungültige 'originalFps'"; return null; }
            originalFps = f;
        }
        FrameLimiterShared.TryInt(entry.Get("appliedFps", "0"), out int applied);
        return new AdlxFrtcJournalData(gpuIndex, uid, deviceId, entry.Get("gpuName"), wasEnabled, originalFps, applied);
    }
}

internal sealed class AmdFrameLimiter : IFrameLimiter
{
    private const string Src = "FrameLimiter";
    private const string SourceName = "AMD Software: Frame Rate Target Control (global)";

    public LimiterCapability Probe(GpuAdapter? gameAdapter, string gameExeName)
    {
        try
        {
            if (gameAdapter is { } a && a.VendorId != Dxgi.VendorAmd)
                return LimiterCapability.Unsupported(LimiterVendor.Amd, "Das Spiel läuft nicht auf einer AMD-Grafikkarte.");
            if (!AdlxRuntime.IsLibraryPresent())
                return LimiterCapability.Unsupported(LimiterVendor.Amd, "AMD-Treiberschnittstelle (ADLX) nicht gefunden – Radeon-Treiber installiert?");
            using var session = AdlxSession.Open(out string? error);
            if (session == null)
                return LimiterCapability.Unsupported(LimiterVendor.Amd, $"AMD-Treiberschnittstelle nicht verfügbar ({error}).");
            int idx = AdlxGpuMatch.Resolve(session.Gpus, gameAdapter);
            if (idx < 0)
                return LimiterCapability.Unsupported(LimiterVendor.Amd, "Die Spiel-GPU ist in der AMD-Treiberschnittstelle nicht zu finden.");
            var frtc = AdlxRuntime.GetFrtcFull(idx);
            if (frtc == null)
                return LimiterCapability.Unsupported(LimiterVendor.Amd, "Frame Rate Target Control ist nicht lesbar.");
            if (!frtc.Value.Supported)
                return LimiterCapability.Unsupported(LimiterVendor.Amd, "Diese AMD-GPU bzw. dieser Treiber unterstützt Frame Rate Target Control nicht.");
            // FRTC and Radeon Chill are mutually exclusive in the AMD driver; enabling FRTC could silently switch Chill off,
            // which would be an untracked change. So: only with Chill off.
            var chill = session.GetChill(idx);
            if (chill == null)
                return LimiterCapability.Unsupported(LimiterVendor.Amd, "Der Radeon-Chill-Status ist nicht lesbar – FPS-Limit wird nicht gesetzt.");
            if (chill.Value is { Supported: true, Enabled: true })
                return LimiterCapability.Unsupported(LimiterVendor.Amd, "Radeon Chill ist aktiv – Chill und Frame Rate Target Control schließen sich aus.");
            return new LimiterCapability(LimiterVendor.Amd, true, null, frtc.Value.MinFps, frtc.Value.MaxFps, PerApplication: false);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "AMD-FPS-Limit: Prüfung fehlgeschlagen", ex);
            return LimiterCapability.Unsupported(LimiterVendor.Amd, "Prüfung des AMD-FPS-Limits fehlgeschlagen.");
        }
    }

    public ExistingDriverLimit? ReadExisting(GpuAdapter? gameAdapter, string gameExeName)
    {
        try
        {
            if (gameAdapter is { } a && a.VendorId != Dxgi.VendorAmd) return null;
            if (!AdlxRuntime.IsLibraryPresent()) return null;
            using var session = AdlxSession.Open(out _);
            if (session == null) return null;
            int idx = AdlxGpuMatch.Resolve(session.Gpus, gameAdapter);
            if (idx < 0) return null;
            var frtc = AdlxRuntime.GetFrtcFull(idx);
            if (frtc is not { Supported: true } s) return null;
            return s.Enabled ? new ExistingDriverLimit(true, s.Fps, SourceName) : new ExistingDriverLimit(false, null, SourceName);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "AMD-FPS-Limit: bestehendes Limit nicht lesbar", ex);
            return null;
        }
    }

    public bool? ReadVrrEnabled(GpuAdapter? gameAdapter)
    {
        try
        {
            if (gameAdapter is { } a && a.VendorId != Dxgi.VendorAmd) return null;
            if (!AdlxRuntime.IsLibraryPresent()) return null;
            using var session = AdlxSession.Open(out _);
            if (session == null) return null;
            int idx = AdlxGpuMatch.Resolve(session.Gpus, gameAdapter);
            return idx < 0 ? null : AdlxRuntime.ReadFreeSync(idx);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "FreeSync-Status nicht lesbar", ex);
            return null;
        }
    }

    public bool Apply(int fps, GpuAdapter? gameAdapter, string gameExeName, IChangeJournal journal, out IReadOnlyList<string> entryIds)
    {
        entryIds = Array.Empty<string>();
        try
        {
            if (journal == null) { Log.Warn(Src, "AMD-FPS-Limit ohne Journal aufgerufen"); return false; }
            if (gameAdapter is { } a && a.VendorId != Dxgi.VendorAmd) return false;
            if (!AdlxRuntime.IsLibraryPresent()) return false;
            using var session = AdlxSession.Open(out string? error);
            if (session == null) { Log.Info(Src, $"AMD-FPS-Limit: ADLX nicht verfügbar ({error})"); return false; }
            int idx = AdlxGpuMatch.Resolve(session.Gpus, gameAdapter);
            if (idx < 0) { Log.Info(Src, "AMD-FPS-Limit: Spiel-GPU nicht in ADLX gefunden"); return false; }
            var info = session.Gpus[idx];

            var before = AdlxRuntime.GetFrtcFull(idx);
            if (before is not { Supported: true } orig) { Log.Info(Src, $"AMD-FPS-Limit: FRTC auf {info.Name} nicht verfügbar"); return false; }
            if (fps < orig.MinFps || fps > orig.MaxFps)
            {
                Log.Warn(Src, $"AMD-FPS-Limit: {fps} FPS liegt außerhalb von {orig.MinFps}..{orig.MaxFps}");
                return false;
            }
            var chillBefore = session.GetChill(idx);
            if (chillBefore == null || chillBefore.Value is { Supported: true, Enabled: true })
            {
                Log.Info(Src, "AMD-FPS-Limit: Radeon Chill aktiv oder nicht lesbar – kein FRTC-Eingriff");
                return false;
            }

            var payload = new AdlxFrtcJournalData(idx, info.UniqueId, info.DeviceId, info.Name, orig.Enabled, orig.Fps, fps);
            var entry = FrameLimiterShared.Record(journal, ChangeKinds.AdlxFrtc, $"AMD FPS-Limit {fps} FPS ({info.Name})", payload.ToData());
            if (entry == null) return false;

            bool ok = AdlxRuntime.SetFrtc(idx, true, fps);
            // Nothing else may have changed – Chill in particular (mutually exclusive with FRTC).
            var chillAfter = session.GetChill(idx);
            if (ok && chillAfter is { } c && c.Enabled != chillBefore.Value.Enabled)
            {
                Log.Warn(Src, "AMD-FPS-Limit: Radeon-Chill-Zustand hat sich mitgeändert – Änderung wird zurückgenommen");
                ok = false;
            }
            if (!ok)
            {
                Log.Warn(Src, $"AMD-FPS-Limit {fps} FPS auf {info.Name} nicht bestätigt – wird zurückgenommen");
                FrameLimiterShared.RollBack(journal, entry, new AdlxFrtcRestoreHandler());
                return false;
            }
            Log.Info(Src, $"AMD-FPS-Limit gesetzt: {fps} FPS auf {info.Name} (vorher {(orig.Enabled ? $"aktiv, {orig.Fps} FPS" : "aus")})");
            entryIds = new[] { entry.Id };
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "AMD-FPS-Limit konnte nicht gesetzt werden", ex);
            return false;
        }
    }

    public IEnumerable<IRestoreHandler> CreateRestoreHandlers() => new IRestoreHandler[] { new AdlxFrtcRestoreHandler() };
}

/// <summary>
/// Restores ADLX FRTC (enabled flag + fps) from the journal entry alone; initializes ADLX on demand. Idempotent, never throws.
/// </summary>
internal sealed class AdlxFrtcRestoreHandler : IRestoreHandler
{
    private const string Src = "FrameLimiter";
    private readonly Func<bool> _libraryPresent;

    public AdlxFrtcRestoreHandler() : this(null) { }

    /// <summary>Test seam: <paramref name="libraryPresent"/> replaces the amdadlx64.dll presence check.</summary>
    internal AdlxFrtcRestoreHandler(Func<bool>? libraryPresent)
    {
        _libraryPresent = libraryPresent ?? AdlxRuntime.IsLibraryPresent;
    }

    public string Kind => ChangeKinds.AdlxFrtc;

    public bool Restore(JournalEntry entry)
    {
        try
        {
            var d = AdlxFrtcJournalData.TryParse(entry, out string? rejected);
            if (d == null)
            {
                Log.Warn(Src, $"AdlxFrtc-Eintrag {entry.Id} abgelehnt: {rejected} – verworfen, nichts geändert");
                return true;
            }
            if (!_libraryPresent())
            {
                Log.Warn(Src, "AMD-FPS-Limit kann nicht wiederhergestellt werden: amdadlx64.dll fehlt (Treiber entfernt?)");
                return true;
            }
            using var session = AdlxSession.Open(out string? error);
            if (session == null)
            {
                Log.Warn(Src, $"AMD-FPS-Limit: ADLX nicht verfügbar ({error}) – erneuter Versuch später");
                return false;
            }
            int idx = AdlxGpuMatch.ResolveJournaled(session.Gpus, d.GpuIndex, d.UniqueId, d.DeviceId);
            if (idx < 0)
            {
                Log.Warn(Src, $"AMD-FPS-Limit: GPU {d.GpuIndex} ('{d.GpuName}') nicht mehr vorhanden – nichts wiederherzustellen");
                return true;
            }
            var state = AdlxRuntime.GetFrtcFull(idx);
            if (state == null) { Log.Warn(Src, "FRTC-Status nicht lesbar – erneuter Versuch später"); return false; }
            if (!state.Value.Supported) { Log.Info(Src, "FRTC wird nicht mehr unterstützt – nichts wiederherzustellen"); return true; }

            int? fps = d.OriginalFps is { } f && f >= state.Value.MinFps && f <= state.Value.MaxFps ? f : null;
            bool fpsMatches = fps is null || state.Value.Fps == fps;
            if (state.Value.Enabled == d.WasEnabled && (!d.WasEnabled || fpsMatches))
            {
                Log.Info(Src, $"AMD-FPS-Limit ist bereits im ursprünglichen Zustand ({(d.WasEnabled ? $"aktiv, {state.Value.Fps} FPS" : "aus")})");
                return true;
            }
            if (!AdlxRuntime.SetFrtc(idx, d.WasEnabled, fps))
            {
                Log.Warn(Src, "AMD-FPS-Limit konnte nicht zurückgesetzt werden – erneuter Versuch später");
                return false;
            }
            Log.Info(Src, $"AMD-FPS-Limit wiederhergestellt: {(d.WasEnabled ? $"aktiv, {fps} FPS" : "aus")} ({session.Gpus[idx].Name})");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "AMD-FPS-Limit: Wiederherstellung fehlgeschlagen", ex);
            return false;
        }
    }
}
