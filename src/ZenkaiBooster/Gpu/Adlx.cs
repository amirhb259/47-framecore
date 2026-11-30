// =====================================================================================
//  AMD ADLX interop (amdadlx64.dll, shipped with the Radeon driver in System32).
//  ADLX interfaces are plain C vtables: an interface pointer points to a struct whose first
//  member is the vtable pointer. Indices below are the member order of the C "…Vtbl" structs
//  in GPUOpen ADLX SDK/Include (SDK 2.0.0.125). Interfaces deriving from IADLXInterface start
//  with Acquire(0), Release(1), QueryInterface(2). IADLXSystem is NOT reference counted.
// =====================================================================================
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using System.IO;

namespace ZenkaiBooster.Gpu;

internal enum AdlxGpuType { Undefined = 0, Integrated = 1, Discrete = 2 }

internal sealed record AdlxGpuInfo(
    int Index, string Name, uint VendorId, uint DeviceId, int UniqueId, AdlxGpuType Type, uint TotalVramMb, string PnpString);

internal sealed record AdlxGpuMetrics(
    double? UsagePercent, double? ClockMhz, double? VramClockMhz, double? TemperatureC,
    double? HotspotC, double? PowerW, double? VramUsedMb)
{
    public double? FanRpm { get; init; }
    public double? VoltageMv { get; init; }
    /// <summary>Upper end of the ranges ADLX reports for this GPU (GetGPU…Range); null when not supported/implausible.</summary>
    public double? ClockMaxMhz { get; init; }
    public double? TemperatureMaxC { get; init; }
    public double? HotspotMaxC { get; init; }
    public double? PowerMaxW { get; init; }
    /// <summary>True when <see cref="AdlxGpuMetrics.PowerW"/> is total board power (else ASIC power).</summary>
    public bool PowerIsBoard { get; init; }
}

internal readonly record struct AdlxFeatureState(bool Supported, bool Enabled, int? Fps);

/// <summary>Vtable indices taken verbatim from the ADLX C headers.</summary>
internal static class AdlxVtbl
{
    // IADLXInterface (ADLXDefines.h)
    public const int Release = 1;

    // IADLXSystem (ISystem.h) – no Acquire/Release
    public const int System_GetGPUs = 1;
    public const int System_Get3DSettingsServices = 7;
    public const int System_GetPerformanceMonitoringServices = 9;

    // IADLXList / IADLXGPUList (ICollections.h, ISystem.h)
    public const int List_Size = 3;
    public const int GpuList_At = 11;          // At_GPUList

    // IADLXGPU (ISystem.h)
    public const int Gpu_VendorId = 3;
    public const int Gpu_Type = 5;
    public const int Gpu_Name = 7;
    public const int Gpu_PNPString = 9;
    public const int Gpu_TotalVRAM = 11;
    public const int Gpu_DeviceId = 14;
    public const int Gpu_UniqueId = 18;

    // IADLXPerformanceMonitoringServices (IPerformanceMonitoring.h)
    public const int Perf_GetCurrentGPUMetrics = 18;
    public const int Perf_GetSupportedGPUMetrics = 21;

    // IADLXGPUMetricsSupport
    public const int Sup_IsSupportedGPUUsage = 3;
    public const int Sup_IsSupportedGPUClockSpeed = 4;
    public const int Sup_IsSupportedGPUVRAMClockSpeed = 5;
    public const int Sup_IsSupportedGPUTemperature = 6;
    public const int Sup_IsSupportedGPUHotspotTemperature = 7;
    public const int Sup_IsSupportedGPUPower = 8;
    public const int Sup_IsSupportedGPUTotalBoardPower = 9;
    public const int Sup_IsSupportedGPUFanSpeed = 10;
    public const int Sup_IsSupportedGPUVRAM = 11;
    public const int Sup_IsSupportedGPUVoltage = 12;
    public const int Sup_GetGPUClockSpeedRange = 14;         // (int* min, int* max)
    public const int Sup_GetGPUTemperatureRange = 16;
    public const int Sup_GetGPUHotspotTemperatureRange = 17;
    public const int Sup_GetGPUPowerRange = 18;
    public const int Sup_GetGPUTotalBoardPowerRange = 22;

    // IADLXGPUMetrics
    public const int Met_GPUUsage = 4;              // double
    public const int Met_GPUClockSpeed = 5;         // int
    public const int Met_GPUVRAMClockSpeed = 6;     // int
    public const int Met_GPUTemperature = 7;        // double
    public const int Met_GPUHotspotTemperature = 8; // double
    public const int Met_GPUPower = 9;              // double
    public const int Met_GPUTotalBoardPower = 10;   // double
    public const int Met_GPUFanSpeed = 11;          // int (RPM)
    public const int Met_GPUVRAM = 12;              // int (MB)
    public const int Met_GPUVoltage = 13;           // int (mV)

    // IADLX3DSettingsServices (I3DSettings.h)
    public const int S3D_GetChill = 4;
    public const int S3D_GetFrameRateTargetControl = 9;

    // IADLX3DChill
    public const int Chill_IsSupported = 3;
    public const int Chill_IsEnabled = 4;
    public const int Chill_SetEnabled = 8;

    // IADLX3DFrameRateTargetControl
    public const int Frtc_IsSupported = 3;
    public const int Frtc_IsEnabled = 4;
    public const int Frtc_GetFPS = 6;
}

/// <summary>
/// Process-wide, reference-counted ADLX runtime. ADLX is a per-process singleton, so several
/// GpuManager instances (preflight, boost session, restore handler) share one initialization.
/// All native calls are serialized by <see cref="Gate"/> so cached interface pointers can never be
/// used after teardown.
/// </summary>
internal static unsafe partial class AdlxRuntime
{
    private const string Src = "ADLX";
    private const string DllName = "amdadlx64.dll";

    /// ADLX_MAKE_FULL_VER(2, 0, 0, 125) from ADLXVersion.h / ADLXDefines.h
    public const ulong HeaderFullVersion = (2UL << 48) | (0UL << 32) | (0UL << 16) | 125UL;

    // ADLX_RESULT
    private const int ADLX_OK = 0, ADLX_ALREADY_ENABLED = 1, ADLX_ALREADY_INITIALIZED = 2, ADLX_BAD_VER = 5;

    private sealed class MetricsSupport
    {
        public bool Usage, Clock, VramClock, Temp, Hotspot, Power, BoardPower, Vram, Fan, Voltage;
        public double? ClockMax, TempMax, HotspotMax, PowerMax, BoardPowerMax;
    }

    /// <summary>Upper end of a GetGPU…Range call; null when the call fails or the value lies outside [lo, hi].</summary>
    private static double? RangeMax(void* sup, int index, double lo, double hi)
    {
        int min = 0, max = 0;
        int r = ((delegate* unmanaged[Stdcall]<void*, int*, int*, int>)Fn(sup, index))(sup, &min, &max);
        return Succeeded(r) && max >= lo && max <= hi ? max : null;
    }

    private static readonly object Gate = new();
    private static int _refCount;
    private static IntPtr _lib;
    private static void* _system;
    private static void* _gpuList;
    private static IntPtr[] _gpus = Array.Empty<IntPtr>();
    private static AdlxGpuInfo[] _infos = Array.Empty<AdlxGpuInfo>();
    private static MetricsSupport?[] _support = Array.Empty<MetricsSupport?>();
    private static void* _perf;
    private static void* _settings3D;
    private static delegate* unmanaged[Cdecl]<int> _terminate;

    public static bool Succeeded(int r) => r == ADLX_OK || r == ADLX_ALREADY_ENABLED || r == ADLX_ALREADY_INITIALIZED;

    /// <summary>True if the ADLX library exists on this system at all (used to tell "no AMD driver" from transient errors).</summary>
    public static bool IsLibraryPresent()
    {
        try { return File.Exists(Path.Combine(Environment.SystemDirectory, DllName)); }
        catch { return false; }
    }

    public static IReadOnlyList<AdlxGpuInfo> Gpus
    {
        get { lock (Gate) return _refCount > 0 ? _infos : Array.Empty<AdlxGpuInfo>(); }
    }

    public static bool Acquire(out string? error)
    {
        lock (Gate)
        {
            if (_refCount > 0) { _refCount++; error = null; return true; }
            try
            {
                if (!Initialize(out error)) { Teardown(); return false; }
                _refCount = 1;
                return true;
            }
            catch (Exception ex)
            {
                error = "ADLX-Initialisierung fehlgeschlagen: " + ex.Message;
                Teardown();
                return false;
            }
        }
    }

    public static void Release()
    {
        lock (Gate)
        {
            if (_refCount == 0) return;
            if (--_refCount == 0) Teardown();
        }
    }

    // ---------------------------------------------------------------- vtable helpers
    private static void* Fn(void* obj, int index) => (*(void***)obj)[index];

    private static void ReleaseIface(void* p)
    {
        if (p == null) return;
        try { ((delegate* unmanaged[Stdcall]<void*, int>)Fn(p, AdlxVtbl.Release))(p); }
        catch (Exception ex) { Log.Warn(Src, "Release fehlgeschlagen", ex); }
    }

    private static string? GetString(void* obj, int index)
    {
        byte* s = null;
        int r = ((delegate* unmanaged[Stdcall]<void*, byte**, int>)Fn(obj, index))(obj, &s);
        return Succeeded(r) && s != null ? Marshal.PtrToStringAnsi((IntPtr)s) : null;
    }

    private static bool? GetBool(void* obj, int index)
    {
        byte v = 0;
        int r = ((delegate* unmanaged[Stdcall]<void*, byte*, int>)Fn(obj, index))(obj, &v);
        return Succeeded(r) ? v != 0 : null;
    }

    private static int? GetInt(void* obj, int index)
    {
        int v = 0;
        int r = ((delegate* unmanaged[Stdcall]<void*, int*, int>)Fn(obj, index))(obj, &v);
        return Succeeded(r) ? v : null;
    }

    private static double? GetDouble(void* obj, int index)
    {
        double v = 0;
        int r = ((delegate* unmanaged[Stdcall]<void*, double*, int>)Fn(obj, index))(obj, &v);
        return Succeeded(r) && double.IsFinite(v) ? v : null;
    }

    private static uint ParseHex(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : 0;
    }

    // ---------------------------------------------------------------- init / teardown (caller holds Gate)
    private static bool Initialize(out string? error)
    {
        error = null;
        if (!NativeLibrary.TryLoad(DllName, typeof(AdlxRuntime).Assembly, DllImportSearchPath.System32, out _lib) || _lib == IntPtr.Zero)
        {
            _lib = IntPtr.Zero;
            error = "amdadlx64.dll nicht gefunden (kein AMD-Treiber installiert)";
            return false;
        }
        if (!NativeLibrary.TryGetExport(_lib, "ADLXInitialize", out var pInit) ||
            !NativeLibrary.TryGetExport(_lib, "ADLXTerminate", out var pTerm))
        {
            error = "amdadlx64.dll exportiert ADLXInitialize/ADLXTerminate nicht";
            return false;
        }
        var init = (delegate* unmanaged[Cdecl]<ulong, void**, int>)pInit;

        // Use the SDK version the vtables were taken from; if the driver's ADLX is older, use its own version
        // (all interfaces used here exist since ADLX 1.0 and vtables are append-only).
        ulong driverVersion = 0;
        if (NativeLibrary.TryGetExport(_lib, "ADLXQueryFullVersion", out var pQuery))
        {
            ulong v = 0;
            if (Succeeded(((delegate* unmanaged[Cdecl]<ulong*, int>)pQuery)(&v))) driverVersion = v;
        }
        ulong version = driverVersion != 0 && driverVersion < HeaderFullVersion ? driverVersion : HeaderFullVersion;

        void* sys = null;
        int r = init(version, &sys);
        if (r == ADLX_BAD_VER && driverVersion != 0 && driverVersion != version)
        {
            sys = null;
            r = init(driverVersion, &sys);
            version = driverVersion;
        }
        if (!Succeeded(r) || sys == null)
        {
            error = $"ADLXInitialize fehlgeschlagen (ADLX_RESULT {r})";
            return false;
        }
        _terminate = (delegate* unmanaged[Cdecl]<int>)pTerm;   // only set after a successful init
        _system = sys;

        void* list = null;
        r = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Fn(_system, AdlxVtbl.System_GetGPUs))(_system, &list);
        if (!Succeeded(r) || list == null)
        {
            error = $"IADLXSystem::GetGPUs fehlgeschlagen (ADLX_RESULT {r})";
            return false;
        }
        _gpuList = list;

        uint count = ((delegate* unmanaged[Stdcall]<void*, uint>)Fn(_gpuList, AdlxVtbl.List_Size))(_gpuList);
        if (count > 16) count = 16; // sanity bound
        var gpus = new List<IntPtr>();
        var infos = new List<AdlxGpuInfo>();
        for (uint i = 0; i < count; i++)
        {
            void* gpu = null;
            r = ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Fn(_gpuList, AdlxVtbl.GpuList_At))(_gpuList, i, &gpu);
            if (!Succeeded(r) || gpu == null) { Log.Warn(Src, $"GPU {i} konnte nicht gelesen werden (ADLX_RESULT {r})"); continue; }
            int index = gpus.Count;
            gpus.Add((IntPtr)gpu);

            string name = GetString(gpu, AdlxVtbl.Gpu_Name) ?? "AMD GPU";
            uint vendor = ParseHex(GetString(gpu, AdlxVtbl.Gpu_VendorId));
            uint device = ParseHex(GetString(gpu, AdlxVtbl.Gpu_DeviceId));
            string pnp = GetString(gpu, AdlxVtbl.Gpu_PNPString) ?? "";
            int type = GetInt(gpu, AdlxVtbl.Gpu_Type) ?? 0;
            int uid = GetInt(gpu, AdlxVtbl.Gpu_UniqueId) ?? -1;
            uint vram = 0;
            if (!Succeeded(((delegate* unmanaged[Stdcall]<void*, uint*, int>)Fn(gpu, AdlxVtbl.Gpu_TotalVRAM))(gpu, &vram))) vram = 0;

            var info = new AdlxGpuInfo(index, name.Trim(), vendor, device, uid,
                type is 1 or 2 ? (AdlxGpuType)type : AdlxGpuType.Undefined, vram, pnp);
            infos.Add(info);
            Log.Info(Src, $"GPU[{index}]: {info.Name}, Vendor 0x{vendor:X4}, Device 0x{device:X4}, Typ {info.Type}, VRAM {vram} MB, UniqueId {uid}");
        }
        _gpus = gpus.ToArray();
        _infos = infos.ToArray();
        _support = new MetricsSupport?[_gpus.Length];
        if (_gpus.Length == 0)
        {
            error = "Keine AMD-GPU über ADLX gefunden";
            return false;
        }

        void* perf = null;
        r = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Fn(_system, AdlxVtbl.System_GetPerformanceMonitoringServices))(_system, &perf);
        if (Succeeded(r) && perf != null) _perf = perf;
        else Log.Warn(Src, $"PerformanceMonitoringServices nicht verfügbar (ADLX_RESULT {r})");

        void* s3d = null;
        r = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Fn(_system, AdlxVtbl.System_Get3DSettingsServices))(_system, &s3d);
        if (Succeeded(r) && s3d != null) _settings3D = s3d;
        else Log.Warn(Src, $"3DSettingsServices nicht verfügbar (ADLX_RESULT {r})");

        Log.Info(Src, $"ADLX initialisiert (Version 0x{version:X16}, Treiber-ADLX 0x{driverVersion:X16}, {_gpus.Length} GPU(s))");
        return true;
    }

    private static void Teardown()
    {
        try
        {
            // every interface must be released before ADLXTerminate, otherwise ADLX reports orphan objects
            ReleaseIface(_settings3D); _settings3D = null;
            ReleaseIface(_perf); _perf = null;
            foreach (var g in _gpus) ReleaseIface((void*)g);
            _gpus = Array.Empty<IntPtr>();
            _infos = Array.Empty<AdlxGpuInfo>();
            _support = Array.Empty<MetricsSupport?>();
            ReleaseIface(_gpuList); _gpuList = null;
            _system = null; // IADLXSystem is owned by ADLX, not ref-counted
            if (_terminate != null)
            {
                int r = _terminate();
                if (!Succeeded(r)) Log.Warn(Src, $"ADLXTerminate meldet ADLX_RESULT {r}");
                else Log.Info(Src, "ADLX beendet");
                _terminate = null;
            }
        }
        catch (Exception ex) { Log.Warn(Src, "Fehler beim Beenden von ADLX", ex); }
        finally
        {
            if (_lib != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_lib); } catch { /* ignore */ }
                _lib = IntPtr.Zero;
            }
        }
    }

    private static void* GpuPtr(int index) =>
        _refCount > 0 && index >= 0 && index < _gpus.Length ? (void*)_gpus[index] : null;

    // ---------------------------------------------------------------- metrics
    private static MetricsSupport? GetSupport(int index, void* gpu)
    {
        if (_support[index] != null) return _support[index];
        void* sup = null;
        int r = ((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Fn(_perf, AdlxVtbl.Perf_GetSupportedGPUMetrics))(_perf, gpu, &sup);
        if (!Succeeded(r) || sup == null)
        {
            Log.Warn(Src, $"GetSupportedGPUMetrics fehlgeschlagen (ADLX_RESULT {r})");
            return null;
        }
        try
        {
            var s = new MetricsSupport
            {
                Usage = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUUsage) == true,
                Clock = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUClockSpeed) == true,
                VramClock = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUVRAMClockSpeed) == true,
                Temp = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUTemperature) == true,
                Hotspot = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUHotspotTemperature) == true,
                Power = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUPower) == true,
                BoardPower = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUTotalBoardPower) == true,
                Vram = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUVRAM) == true,
                Fan = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUFanSpeed) == true,
                Voltage = GetBool(sup, AdlxVtbl.Sup_IsSupportedGPUVoltage) == true,
            };
            // Ranges are the limits ADLX reports for the metric; they are the reference for the derived thermal / power
            // indicators (GpuLimitInference). Implausible values (e.g. 0 or 255 °C placeholders) are dropped.
            if (s.Clock) s.ClockMax = RangeMax(sup, AdlxVtbl.Sup_GetGPUClockSpeedRange, 200, 6000);
            if (s.Temp) s.TempMax = RangeMax(sup, AdlxVtbl.Sup_GetGPUTemperatureRange, 50, 150);
            if (s.Hotspot) s.HotspotMax = RangeMax(sup, AdlxVtbl.Sup_GetGPUHotspotTemperatureRange, 50, 150);
            if (s.Power) s.PowerMax = RangeMax(sup, AdlxVtbl.Sup_GetGPUPowerRange, 5, 2000);
            if (s.BoardPower) s.BoardPowerMax = RangeMax(sup, AdlxVtbl.Sup_GetGPUTotalBoardPowerRange, 5, 2000);
            Log.Info(Src, $"GPU[{index}] Messbereiche: Takt max {s.ClockMax?.ToString() ?? "–"} MHz, Temp max {s.TempMax?.ToString() ?? "–"} °C, " +
                          $"Hotspot max {s.HotspotMax?.ToString() ?? "–"} °C, ASIC max {s.PowerMax?.ToString() ?? "–"} W, " +
                          $"Board max {s.BoardPowerMax?.ToString() ?? "–"} W, Lüfter {(s.Fan ? "ja" : "nein")}, Spannung {(s.Voltage ? "ja" : "nein")}");
            _support[index] = s;
            return s;
        }
        finally { ReleaseIface(sup); }
    }

    public static AdlxGpuMetrics? ReadMetrics(int index)
    {
        lock (Gate)
        {
            void* gpu = GpuPtr(index);
            if (gpu == null || _perf == null) return null;
            try
            {
                var sup = GetSupport(index, gpu);
                if (sup == null) return null;

                void* m = null;
                int r = ((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Fn(_perf, AdlxVtbl.Perf_GetCurrentGPUMetrics))(_perf, gpu, &m);
                if (!Succeeded(r) || m == null) return null;
                try
                {
                    double? usage = sup.Usage ? GetDouble(m, AdlxVtbl.Met_GPUUsage) : null;
                    double? clock = sup.Clock ? GetInt(m, AdlxVtbl.Met_GPUClockSpeed) : null;
                    double? vclock = sup.VramClock ? GetInt(m, AdlxVtbl.Met_GPUVRAMClockSpeed) : null;
                    double? temp = sup.Temp ? GetDouble(m, AdlxVtbl.Met_GPUTemperature) : null;
                    double? hot = sup.Hotspot ? GetDouble(m, AdlxVtbl.Met_GPUHotspotTemperature) : null;
                    // Total board power matches what Radeon Software shows; ASIC power as fallback
                    double? power = sup.BoardPower ? GetDouble(m, AdlxVtbl.Met_GPUTotalBoardPower) : null;
                    bool board = power is > 0;
                    if (!board && sup.Power) power = GetDouble(m, AdlxVtbl.Met_GPUPower);
                    double? vram = sup.Vram ? GetInt(m, AdlxVtbl.Met_GPUVRAM) : null;
                    double? fan = sup.Fan ? GetInt(m, AdlxVtbl.Met_GPUFanSpeed) : null;
                    double? volt = sup.Voltage ? GetInt(m, AdlxVtbl.Met_GPUVoltage) : null;
                    return new AdlxGpuMetrics(
                        usage is { } u ? Math.Clamp(u, 0, 100) : null,
                        clock is > 0 ? clock : null,
                        vclock is > 0 ? vclock : null,
                        temp is > 0 and < 200 ? temp : null,
                        hot is > 0 and < 200 ? hot : null,
                        power is > 0 and < 2000 ? power : null,
                        vram is >= 0 ? vram : null)
                    {
                        FanRpm = fan is >= 0 and < 20000 ? fan : null,
                        VoltageMv = volt is > 0 and < 3000 ? volt : null,
                        ClockMaxMhz = sup.ClockMax,
                        TemperatureMaxC = sup.TempMax,
                        HotspotMaxC = sup.HotspotMax,
                        PowerMaxW = board ? sup.BoardPowerMax : sup.PowerMax,
                        PowerIsBoard = board,
                    };
                }
                finally { ReleaseIface(m); }
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "GPU-Metriken konnten nicht gelesen werden", ex);
                return null;
            }
        }
    }

    // ---------------------------------------------------------------- 3D settings
    private static void* Get3DFeature(int serviceIndex, void* gpu, out int result)
    {
        void* f = null;
        result = ((delegate* unmanaged[Stdcall]<void*, void*, void**, int>)Fn(_settings3D, serviceIndex))(_settings3D, gpu, &f);
        return Succeeded(result) ? f : null;
    }

    public static AdlxFeatureState? GetChill(int index)
    {
        lock (Gate)
        {
            void* gpu = GpuPtr(index);
            if (gpu == null || _settings3D == null) return null;
            try
            {
                void* chill = Get3DFeature(AdlxVtbl.S3D_GetChill, gpu, out int r);
                if (chill == null) { Log.Debug(Src, $"GetChill fehlgeschlagen (ADLX_RESULT {r})"); return null; }
                try
                {
                    bool supported = GetBool(chill, AdlxVtbl.Chill_IsSupported) == true;
                    if (!supported) return new AdlxFeatureState(false, false, null);
                    bool? enabled = GetBool(chill, AdlxVtbl.Chill_IsEnabled);
                    return enabled is null ? null : new AdlxFeatureState(true, enabled.Value, null);
                }
                finally { ReleaseIface(chill); }
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Radeon-Chill-Status konnte nicht gelesen werden", ex);
                return null;
            }
        }
    }

    /// <summary>Sets Radeon Chill and verifies the new state. Returns true when the state is as requested.</summary>
    public static bool SetChill(int index, bool enable)
    {
        lock (Gate)
        {
            void* gpu = GpuPtr(index);
            if (gpu == null || _settings3D == null) return false;
            try
            {
                void* chill = Get3DFeature(AdlxVtbl.S3D_GetChill, gpu, out int r);
                if (chill == null) { Log.Warn(Src, $"GetChill fehlgeschlagen (ADLX_RESULT {r})"); return false; }
                try
                {
                    if (GetBool(chill, AdlxVtbl.Chill_IsSupported) != true) return false;
                    r = ((delegate* unmanaged[Stdcall]<void*, byte, int>)Fn(chill, AdlxVtbl.Chill_SetEnabled))(chill, enable ? (byte)1 : (byte)0);
                    if (!Succeeded(r)) { Log.Warn(Src, $"Chill SetEnabled({enable}) fehlgeschlagen (ADLX_RESULT {r})"); return false; }
                    return GetBool(chill, AdlxVtbl.Chill_IsEnabled) == enable;
                }
                finally { ReleaseIface(chill); }
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "Radeon Chill konnte nicht gesetzt werden", ex);
                return false;
            }
        }
    }

    public static AdlxFeatureState? GetFrtc(int index)
    {
        lock (Gate)
        {
            void* gpu = GpuPtr(index);
            if (gpu == null || _settings3D == null) return null;
            try
            {
                void* frtc = Get3DFeature(AdlxVtbl.S3D_GetFrameRateTargetControl, gpu, out int r);
                if (frtc == null) { Log.Debug(Src, $"GetFrameRateTargetControl fehlgeschlagen (ADLX_RESULT {r})"); return null; }
                try
                {
                    bool supported = GetBool(frtc, AdlxVtbl.Frtc_IsSupported) == true;
                    if (!supported) return new AdlxFeatureState(false, false, null);
                    bool? enabled = GetBool(frtc, AdlxVtbl.Frtc_IsEnabled);
                    if (enabled is null) return null;
                    int? fps = GetInt(frtc, AdlxVtbl.Frtc_GetFPS);
                    return new AdlxFeatureState(true, enabled.Value, fps is > 0 ? fps : null);
                }
                finally { ReleaseIface(frtc); }
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "FRTC-Status konnte nicht gelesen werden", ex);
                return null;
            }
        }
    }
}

/// <summary>One holder's reference on the shared <see cref="AdlxRuntime"/>.</summary>
internal sealed class AdlxSession : IDisposable
{
    private int _disposed;

    private AdlxSession() { }

    public static AdlxSession? Open(out string? error) => AdlxRuntime.Acquire(out error) ? new AdlxSession() : null;

    public bool IsOpen => Volatile.Read(ref _disposed) == 0;

    public IReadOnlyList<AdlxGpuInfo> Gpus => IsOpen ? AdlxRuntime.Gpus : Array.Empty<AdlxGpuInfo>();

    public AdlxGpuMetrics? ReadMetrics(int index) => IsOpen ? AdlxRuntime.ReadMetrics(index) : null;
    public AdlxFeatureState? GetChill(int index) => IsOpen ? AdlxRuntime.GetChill(index) : null;
    public bool SetChill(int index, bool enable) => IsOpen && AdlxRuntime.SetChill(index, enable);
    public AdlxFeatureState? GetFrtc(int index) => IsOpen ? AdlxRuntime.GetFrtc(index) : null;

    /// <summary>Preferred GPU: first discrete one, otherwise the one with most VRAM. -1 if none.</summary>
    public int FindDiscreteIndex()
    {
        var gpus = Gpus;
        var d = gpus.FirstOrDefault(g => g.Type == AdlxGpuType.Discrete);
        if (d != null) return d.Index;
        return gpus.Count == 0 ? -1 : gpus.OrderByDescending(g => g.TotalVramMb).First().Index;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) AdlxRuntime.Release();
    }
}
