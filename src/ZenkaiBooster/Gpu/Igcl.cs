// =====================================================================================
//  Intel Graphics Control Library (IGCL, ControlLib.dll – installed with the Intel graphics driver in System32).
//  Struct layouts mirror include/igcl_api.h of intel/drivers.gpu.control-library (CTL_IMPL_VERSION 1.1):
//  ctl_init_args_t, ctl_device_adapter_properties_t (version 0) and ctl_power_telemetry_t. Field order and types are
//  copied 1:1; C bool = 1 byte, enums = 4 bytes, LayoutKind.Sequential reproduces the MSVC x64 padding.
//  Only read functions are used (ctlInit, ctlEnumerateDevices, ctlGetDeviceProperties, ctlPowerTelemetryGet, ctlClose).
//  IGCL reports throttle reasons directly (gpuPowerLimited, gpuTemperatureLimited, …) – unlike ADLX they are not derived.
// =====================================================================================
using System.IO;
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal sealed record IgclGpuInfo(int Index, string Name, uint VendorId, uint DeviceId, long Luid);

internal sealed record IgclGpuMetrics(
    double? UtilizationPercent, double? ClockMhz, double? TemperatureC, double? PowerW, double? VramTemperatureC,
    GpuThrottleInfo? Throttle);

internal static unsafe class IgclLayout
{
    // ctl_oc_telemetry_item_t
    [StructLayout(LayoutKind.Sequential)]
    public struct Item
    {
        public byte Supported;   // bool
        public int Units;        // ctl_units_t
        public int Type;         // ctl_data_type_t
        public ulong Value;      // ctl_data_value_t (8-byte union)
    }

    // ctl_psu_info_t
    [StructLayout(LayoutKind.Sequential)]
    public struct Psu
    {
        public byte Supported;
        public int PsuType;
        public Item EnergyCounter;
        public Item Voltage;
    }

    // ctl_power_telemetry_t
    [StructLayout(LayoutKind.Sequential)]
    public struct PowerTelemetry
    {
        public uint Size;
        public byte Version;
        public Item TimeStamp, GpuEnergyCounter, GpuVoltage, GpuCurrentClockFrequency, GpuCurrentTemperature,
            GlobalActivityCounter, RenderComputeActivityCounter, MediaActivityCounter;
        public byte GpuPowerLimited, GpuTemperatureLimited, GpuCurrentLimited, GpuVoltageLimited, GpuUtilizationLimited;
        public Item VramEnergyCounter, VramVoltage, VramCurrentClockFrequency, VramCurrentEffectiveFrequency,
            VramReadBandwidthCounter, VramWriteBandwidthCounter, VramCurrentTemperature;
        public byte VramPowerLimited, VramTemperatureLimited, VramCurrentLimited, VramVoltageLimited, VramUtilizationLimited;
        public Item TotalCardEnergyCounter;
        public Psu Psu0, Psu1, Psu2, Psu3, Psu4;            // CTL_PSU_COUNT = 5
        public Item Fan0, Fan1, Fan2, Fan3, Fan4;           // CTL_FAN_COUNT = 5
        public Item GpuVrTemp, VramVrTemp, SaVrTemp, GpuEffectiveClock, GpuOverVoltagePercent, GpuPowerPercent,
            GpuTemperaturePercent, VramReadBandwidth, VramWriteBandwidth;
    }

    // ctl_init_args_t
    [StructLayout(LayoutKind.Sequential)]
    public struct InitArgs
    {
        public uint Size;
        public byte Version;
        public uint AppVersion;          // ctl_version_info_t
        public uint Flags;               // ctl_init_flags_t
        public uint SupportedVersion;
        public Guid ApplicationUid;      // ctl_application_id_t (uint32, uint16, uint16, uint8[8])
    }

    // ctl_firmware_version_t
    [StructLayout(LayoutKind.Sequential)]
    public struct FirmwareVersion { public ulong Major, Minor, Build; }

    // ctl_device_adapter_properties_t
    [StructLayout(LayoutKind.Sequential)]
    public struct AdapterProperties
    {
        public uint Size;
        public byte Version;
        public void* DeviceId;           // [in,out] OS specific device id – a LUID on Windows
        public uint DeviceIdSize;
        public int DeviceType;           // ctl_device_type_t: 1 = graphics
        public uint SupportedSubfunctionFlags;
        public ulong DriverVersion;
        public FirmwareVersion Firmware;
        public uint PciVendorId, PciDeviceId, RevId, NumEusPerSubSlice, NumSubSlicesPerSlice, NumSlices;
        public fixed byte Name[100];     // CTL_MAX_DEVICE_NAME_LEN
        public uint GraphicsAdapterProperties;
        public uint Frequency;
        public ushort PciSubsysId, PciSubsysVendorId;
        public byte Bus, Device, Function; // ctl_adapter_bdf_t
        public uint NumXeCores;
        public fixed byte Reserved[108]; // CTL_MAX_RESERVED_SIZE
    }

    public const uint ImplVersion = (1u << 16) | 1u;   // CTL_MAKE_VERSION(1, 1)
    public const uint InitFlagUseLevelZero = 1;        // required for telemetry
    public const int DeviceTypeGraphics = 1;
    public const int DataInt8 = 0, DataUInt8 = 1, DataInt16 = 2, DataUInt16 = 3, DataInt32 = 4, DataUInt32 = 5,
        DataInt64 = 6, DataUInt64 = 7, DataFloat = 8, DataDouble = 9;

    /// <summary>Numeric value of a telemetry item; null when not supported or not numeric.</summary>
    public static double? Read(in Item item)
    {
        if (item.Supported == 0) return null;
        ulong v = item.Value;
        double d = item.Type switch
        {
            DataInt8 => (sbyte)(byte)v,
            DataUInt8 => (byte)v,
            DataInt16 => (short)(ushort)v,
            DataUInt16 => (ushort)v,
            DataInt32 => (int)(uint)v,
            DataUInt32 => (uint)v,
            DataInt64 => (long)v,
            DataUInt64 => v,
            DataFloat => BitConverter.Int32BitsToSingle((int)(uint)v),
            DataDouble => BitConverter.Int64BitsToDouble((long)v),
            _ => double.NaN
        };
        return double.IsFinite(d) ? d : null;
    }
}

/// <summary>
/// One IGCL instance (per GpuManager). Never throws to callers; failure = IGCL unavailable (PDH fallback).
/// Utilization and power come from monotonic counters (activity seconds / energy joules) divided by the timestamp delta,
/// so the first sample after opening has no utilization/power.
/// </summary>
internal sealed unsafe partial class IgclSession : IDisposable
{
    private const string Src = "IGCL";
    private const string DllName = "ControlLib.dll";

    private readonly object _gate = new();
    private IntPtr _lib;
    private IntPtr _api;
    private IntPtr[] _devices = Array.Empty<IntPtr>();
    private IgclGpuInfo[] _infos = Array.Empty<IgclGpuInfo>();
    private (double Ts, double Energy, double Activity)?[] _prev = Array.Empty<(double, double, double)?>();
    private delegate* unmanaged[Cdecl]<IntPtr, IgclLayout.PowerTelemetry*, int> _telemetry;
    private delegate* unmanaged[Cdecl]<IntPtr, int> _close;
    private byte _telemetryVersion = 1;
    private bool _disposed;

    private IgclSession() { }

    public IReadOnlyList<IgclGpuInfo> Gpus { get { lock (_gate) return _disposed ? Array.Empty<IgclGpuInfo>() : _infos; } }

    public bool IsOpen { get { lock (_gate) return !_disposed && _api != IntPtr.Zero; } }

    public static bool IsLibraryPresent()
    {
        try { return File.Exists(Path.Combine(Environment.SystemDirectory, DllName)); }
        catch { return false; }
    }

    public static IgclSession? Open(out string? error)
    {
        var s = new IgclSession();
        try
        {
            if (s.Initialize(out error)) return s;
        }
        catch (Exception ex)
        {
            error = "IGCL-Initialisierung fehlgeschlagen: " + ex.Message;
        }
        s.Dispose();
        return null;
    }

    private bool Initialize(out string? error)
    {
        error = null;
        if (!NativeLibrary.TryLoad(DllName, typeof(IgclSession).Assembly, DllImportSearchPath.System32, out _lib) || _lib == IntPtr.Zero)
        {
            _lib = IntPtr.Zero;
            error = "ControlLib.dll nicht gefunden (kein Intel-Grafiktreiber installiert)";
            return false;
        }
        if (!NativeLibrary.TryGetExport(_lib, "ctlInit", out var pInit) ||
            !NativeLibrary.TryGetExport(_lib, "ctlClose", out var pClose) ||
            !NativeLibrary.TryGetExport(_lib, "ctlEnumerateDevices", out var pEnum) ||
            !NativeLibrary.TryGetExport(_lib, "ctlGetDeviceProperties", out var pProps) ||
            !NativeLibrary.TryGetExport(_lib, "ctlPowerTelemetryGet", out var pTel))
        {
            error = "ControlLib.dll exportiert die benötigten Funktionen nicht";
            return false;
        }

        var args = new IgclLayout.InitArgs
        {
            Size = (uint)sizeof(IgclLayout.InitArgs),
            Version = 0,
            AppVersion = IgclLayout.ImplVersion,
            Flags = IgclLayout.InitFlagUseLevelZero,
        };
        IntPtr api = IntPtr.Zero;
        int r = ((delegate* unmanaged[Cdecl]<IgclLayout.InitArgs*, IntPtr*, int>)pInit)(&args, &api);
        if (r != 0 || api == IntPtr.Zero)
        {
            error = $"ctlInit fehlgeschlagen (ctl_result_t 0x{r:X8})";
            return false;
        }
        _api = api;
        _close = (delegate* unmanaged[Cdecl]<IntPtr, int>)pClose;
        _telemetry = (delegate* unmanaged[Cdecl]<IntPtr, IgclLayout.PowerTelemetry*, int>)pTel;

        var enumerate = (delegate* unmanaged[Cdecl]<IntPtr, uint*, IntPtr*, int>)pEnum;
        uint count = 0;
        r = enumerate(_api, &count, null);
        if (r != 0 || count == 0)
        {
            error = r != 0 ? $"ctlEnumerateDevices fehlgeschlagen (0x{r:X8})" : "Keine Intel-GPU über IGCL gefunden";
            return false;
        }
        if (count > 16) count = 16;
        var handles = new IntPtr[count];
        fixed (IntPtr* ph = handles) r = enumerate(_api, &count, ph);
        if (r != 0) { error = $"ctlEnumerateDevices fehlgeschlagen (0x{r:X8})"; return false; }

        var getProps = (delegate* unmanaged[Cdecl]<IntPtr, IgclLayout.AdapterProperties*, int>)pProps;
        var devices = new List<IntPtr>();
        var infos = new List<IgclGpuInfo>();
        for (int i = 0; i < (int)Math.Min(count, (uint)handles.Length); i++)
        {
            if (handles[i] == IntPtr.Zero) continue;
            long luid = 0;
            var p = new IgclLayout.AdapterProperties
            {
                Size = (uint)sizeof(IgclLayout.AdapterProperties),
                Version = 0,
                DeviceId = &luid,
                DeviceIdSize = sizeof(long),
            };
            r = getProps(handles[i], &p);
            if (r != 0) { Log.Warn(Src, $"ctlGetDeviceProperties[{i}] fehlgeschlagen (0x{r:X8})"); continue; }
            if (p.DeviceType != IgclLayout.DeviceTypeGraphics) continue;
            string name = Marshal.PtrToStringAnsi((IntPtr)p.Name, 100)?.Split('\0')[0].Trim() ?? "Intel GPU";
            var info = new IgclGpuInfo(devices.Count, name.Length > 0 ? name : "Intel GPU", p.PciVendorId, p.PciDeviceId, luid);
            devices.Add(handles[i]);
            infos.Add(info);
            Log.Info(Src, $"GPU[{info.Index}]: {info.Name}, Vendor 0x{info.VendorId:X4}, Device 0x{info.DeviceId:X4}, LUID 0x{luid:X}");
        }
        _devices = devices.ToArray();
        _infos = infos.ToArray();
        _prev = new (double, double, double)?[_devices.Length];
        if (_devices.Length == 0) { error = "Keine Intel-Grafikadapter über IGCL gefunden"; return false; }
        Log.Info(Src, $"IGCL initialisiert (Implementierung 0x{args.SupportedVersion:X8}, {_devices.Length} GPU(s))");
        return true;
    }

    /// <summary>Index of the IGCL device with this DXGI LUID, -1 when none.</summary>
    public int Match(GpuAdapter adapter)
    {
        var gpus = Gpus;
        for (int i = 0; i < gpus.Count; i++)
            if (gpus[i].Luid != 0 && gpus[i].Luid == adapter.Luid) return i;
        // LUID not filled by an older driver: unique PCI device id as fallback
        var byId = gpus.Where(g => g.DeviceId == adapter.DeviceId).ToList();
        return byId.Count == 1 ? byId[0].Index : -1;
    }

    public IgclGpuMetrics? Read(int index)
    {
        lock (_gate)
        {
            if (_disposed || _api == IntPtr.Zero || index < 0 || index >= _devices.Length) return null;
            try
            {
                var t = new IgclLayout.PowerTelemetry { Size = (uint)sizeof(IgclLayout.PowerTelemetry), Version = _telemetryVersion };
                int r = _telemetry(_devices[index], &t);
                if (r != 0 && _telemetryVersion > 0)
                {
                    _telemetryVersion = 0; // older driver: version-0 structure
                    t = new IgclLayout.PowerTelemetry { Size = (uint)sizeof(IgclLayout.PowerTelemetry), Version = 0 };
                    r = _telemetry(_devices[index], &t);
                }
                if (r != 0) { Log.Debug(Src, $"ctlPowerTelemetryGet fehlgeschlagen (0x{r:X8})"); return null; }

                double? ts = IgclLayout.Read(t.TimeStamp);
                double? energy = IgclLayout.Read(t.GpuEnergyCounter);
                double? activity = IgclLayout.Read(t.GlobalActivityCounter);
                double? util = null, power = null;
                if (ts is { } now && _prev[index] is { } prev && now > prev.Ts)
                {
                    double dt = now - prev.Ts;
                    if (activity is { } a && a >= prev.Activity) util = Math.Clamp((a - prev.Activity) / dt * 100, 0, 100);
                    if (energy is { } e && e >= prev.Energy) power = (e - prev.Energy) / dt;
                }
                if (ts is { } ts2 && energy is { } e2 && activity is { } a2) _prev[index] = (ts2, e2, a2);

                double? clock = IgclLayout.Read(t.GpuCurrentClockFrequency);
                double? temp = IgclLayout.Read(t.GpuCurrentTemperature);
                double? vramTemp = IgclLayout.Read(t.VramCurrentTemperature);
                var throttle = new GpuThrottleInfo("IGCL",
                    Thermal: t.GpuTemperatureLimited != 0,
                    PowerCap: t.GpuPowerLimited != 0,
                    HardwareSlowdown: false,
                    Idle: t.GpuUtilizationLimited != 0,
                    RawMask: (ulong)(t.GpuPowerLimited | t.GpuTemperatureLimited << 1 | t.GpuCurrentLimited << 2 |
                                     t.GpuVoltageLimited << 3 | t.GpuUtilizationLimited << 4))
                {
                    CurrentLimit = t.GpuCurrentLimited != 0,
                    VoltageLimit = t.GpuVoltageLimited != 0,
                };
                return new IgclGpuMetrics(util,
                    clock is > 0 and < 10000 ? clock : null,
                    temp is > 0 and < 200 ? temp : null,
                    power is >= 0 and < 2000 ? power : null,
                    vramTemp is > 0 and < 200 ? vramTemp : null,
                    throttle);
            }
            catch (Exception ex)
            {
                Log.Warn(Src, "IGCL-Telemetrie konnte nicht gelesen werden", ex);
                return null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { if (_api != IntPtr.Zero && _close != null) _close(_api); }
            catch (Exception ex) { Log.Warn(Src, "ctlClose fehlgeschlagen", ex); }
            _api = IntPtr.Zero;
            _devices = Array.Empty<IntPtr>();
            _infos = Array.Empty<IgclGpuInfo>();
            if (_lib != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_lib); } catch { /* ignore */ }
                _lib = IntPtr.Zero;
            }
        }
    }
}
