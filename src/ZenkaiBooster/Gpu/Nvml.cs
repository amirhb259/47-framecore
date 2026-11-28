// =====================================================================================
//  NVIDIA telemetry through NVML (NVIDIA Management Library, documented public API shipped with every NVIDIA driver).
//  nvml.dll is loaded dynamically from fixed, admin-writable locations only (System32, then
//  %ProgramFiles%\NVIDIA Corporation\NVSMI) – never through the DLL search path. Missing library, missing exports or
//  failing calls simply leave the session closed / the values null. Read-only: no NVML setter is ever called.
//  Signatures (nvml.h):
//    nvmlReturn_t nvmlInit_v2(void); nvmlShutdown(void)
//    nvmlDeviceGetCount_v2(unsigned int*); nvmlDeviceGetHandleByIndex_v2(unsigned int, nvmlDevice_t*)
//    nvmlDeviceGetName(nvmlDevice_t, char*, unsigned int)
//    nvmlDeviceGetPciInfo_v3/_v2(nvmlDevice_t, nvmlPciInfo_t*)  – pciDeviceId = (device id << 16) | vendor id
//    nvmlDeviceGetUtilizationRates(nvmlDevice_t, nvmlUtilization_t*)   {uint gpu, memory}
//    nvmlDeviceGetTemperature(nvmlDevice_t, NVML_TEMPERATURE_GPU = 0, unsigned int*)
//    nvmlDeviceGetClockInfo(nvmlDevice_t, NVML_CLOCK_GRAPHICS = 0 | NVML_CLOCK_MEM = 2, unsigned int*)
//    nvmlDeviceGetPowerUsage(nvmlDevice_t, unsigned int* milliwatts)
//    nvmlDeviceGetMemoryInfo(nvmlDevice_t, nvmlMemory_t*)               {ulonglong total, free, used}
//    nvmlDeviceGetCurrentClocksEventReasons(nvmlDevice_t, unsigned long long*)   (R535+; older drivers export the same
//    function as nvmlDeviceGetCurrentClocksThrottleReasons – identical signature and bit values)
// =====================================================================================
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal sealed record NvmlGpuInfo(int Index, string Name, uint PciDeviceId, uint PciSubSystemId, string? BusId)
{
    /// <summary>PCI device id (upper 16 bits of nvmlPciInfo_t.pciDeviceId).</summary>
    public uint DeviceId => PciDeviceId >> 16;

    /// <summary>PCI vendor id (lower 16 bits), 0x10DE for NVIDIA.</summary>
    public uint VendorId => PciDeviceId & 0xFFFF;
}

internal sealed record NvmlMetrics(double? UtilizationPercent, double? TemperatureC, double? ClockMhz, double? MemoryClockMhz,
    double? PowerW, double? VramUsedMb, double? VramTotalMb);

internal sealed unsafe class NvmlSession : IDisposable
{
    private const string Src = "GPU";
    private const int NVML_SUCCESS = 0;
    private const int NameBufferSize = 96;      // NVML_DEVICE_NAME_V2_BUFFER_SIZE
    private const uint NVML_TEMPERATURE_GPU = 0;
    private const uint NVML_CLOCK_GRAPHICS = 0;
    private const uint NVML_CLOCK_MEM = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlPciInfo
    {
        public fixed byte BusIdLegacy[16];
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        public fixed byte BusId[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

    private readonly object _lock = new();
    private IntPtr _lib;
    private bool _initialized;
    private readonly List<IntPtr> _handles = new();

    // Function pointers (null when the export is missing – the value then stays null).
    private delegate* unmanaged<int> _shutdown;
    private delegate* unmanaged<IntPtr, NvmlUtilization*, int> _getUtil;
    private delegate* unmanaged<IntPtr, uint, uint*, int> _getTemp;
    private delegate* unmanaged<IntPtr, uint, uint*, int> _getClock;
    private delegate* unmanaged<IntPtr, uint*, int> _getPower;
    private delegate* unmanaged<IntPtr, NvmlMemory*, int> _getMemory;
    private delegate* unmanaged<IntPtr, ulong*, int> _getClockReasons;

    // nvmlClocksEventReason* bits (nvml.h)
    internal const ulong ReasonGpuIdle = 0x1;
    internal const ulong ReasonSwPowerCap = 0x4;
    internal const ulong ReasonHwSlowdown = 0x8;
    internal const ulong ReasonSwThermalSlowdown = 0x20;
    internal const ulong ReasonHwThermalSlowdown = 0x40;
    internal const ulong ReasonHwPowerBrakeSlowdown = 0x80;

    public IReadOnlyList<NvmlGpuInfo> Gpus { get; private set; } = Array.Empty<NvmlGpuInfo>();
    public bool IsOpen { get { lock (_lock) return _initialized; } }

    private NvmlSession() { }

    /// <summary>Candidate locations of nvml.dll (absolute paths only).</summary>
    internal static IEnumerable<string> CandidatePaths()
    {
        yield return Path.Combine(Environment.SystemDirectory, "nvml.dll");
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "NVIDIA Corporation", "NVSMI", "nvml.dll");
    }

    /// <summary>Loads and initializes NVML. Null (with a reason) when unavailable. Never throws.</summary>
    public static NvmlSession? Open(out string? error)
    {
        error = null;
        var s = new NvmlSession();
        try
        {
            if (s.TryOpen(out error)) return s;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        s.Dispose();
        return null;
    }

    private bool TryOpen(out string? error)
    {
        error = null;
        string? loadedFrom = null;
        foreach (string path in CandidatePaths())
        {
            if (!File.Exists(path)) continue;
            if (NativeLibrary.TryLoad(path, out _lib) && _lib != IntPtr.Zero) { loadedFrom = path; break; }
        }
        if (_lib == IntPtr.Zero)
        {
            error = "nvml.dll nicht gefunden (kein NVIDIA-Treiber installiert)";
            return false;
        }

        if (!TryExport("nvmlInit_v2", out IntPtr pInit) || !TryExport("nvmlShutdown", out IntPtr pShutdown) ||
            !TryExport("nvmlDeviceGetCount_v2", out IntPtr pCount) || !TryExport("nvmlDeviceGetHandleByIndex_v2", out IntPtr pHandle))
        {
            error = "nvml.dll ohne erwartete Funktionen";
            return false;
        }
        _shutdown = (delegate* unmanaged<int>)pShutdown;

        int rc = ((delegate* unmanaged<int>)pInit)();
        if (rc != NVML_SUCCESS)
        {
            error = $"nvmlInit_v2 fehlgeschlagen (Code {rc})";
            return false;
        }
        _initialized = true;

        _getUtil = (delegate* unmanaged<IntPtr, NvmlUtilization*, int>)Export("nvmlDeviceGetUtilizationRates");
        _getTemp = (delegate* unmanaged<IntPtr, uint, uint*, int>)Export("nvmlDeviceGetTemperature");
        _getClock = (delegate* unmanaged<IntPtr, uint, uint*, int>)Export("nvmlDeviceGetClockInfo");
        _getPower = (delegate* unmanaged<IntPtr, uint*, int>)Export("nvmlDeviceGetPowerUsage");
        _getMemory = (delegate* unmanaged<IntPtr, NvmlMemory*, int>)Export("nvmlDeviceGetMemoryInfo");
        _getClockReasons = (delegate* unmanaged<IntPtr, ulong*, int>)Export("nvmlDeviceGetCurrentClocksEventReasons");
        if (_getClockReasons == null)
            _getClockReasons = (delegate* unmanaged<IntPtr, ulong*, int>)Export("nvmlDeviceGetCurrentClocksThrottleReasons");
        var getName = (delegate* unmanaged<IntPtr, byte*, uint, int>)Export("nvmlDeviceGetName");
        var getPci = (delegate* unmanaged<IntPtr, NvmlPciInfo*, int>)Export("nvmlDeviceGetPciInfo_v3");
        if (getPci == null) getPci = (delegate* unmanaged<IntPtr, NvmlPciInfo*, int>)Export("nvmlDeviceGetPciInfo_v2");

        uint count = 0;
        rc = ((delegate* unmanaged<uint*, int>)pCount)(&count);
        if (rc != NVML_SUCCESS || count == 0)
        {
            error = rc != NVML_SUCCESS ? $"nvmlDeviceGetCount_v2 fehlgeschlagen (Code {rc})" : "keine NVIDIA-GPU gefunden";
            return false;
        }

        var getHandle = (delegate* unmanaged<uint, IntPtr*, int>)pHandle;
        var gpus = new List<NvmlGpuInfo>();
        byte* buf = stackalloc byte[NameBufferSize];
        for (uint i = 0; i < Math.Min(count, 64u); i++)
        {
            IntPtr dev;
            if (getHandle(i, &dev) != NVML_SUCCESS || dev == IntPtr.Zero) continue;

            string name = "NVIDIA GPU";
            if (getName != null)
            {
                new Span<byte>(buf, NameBufferSize).Clear();
                if (getName(dev, buf, NameBufferSize) == NVML_SUCCESS) name = CString(buf, NameBufferSize) ?? name;
            }
            uint pciId = 0, subSys = 0;
            string? busId = null;
            if (getPci != null)
            {
                NvmlPciInfo pci;
                if (getPci(dev, &pci) == NVML_SUCCESS)
                {
                    pciId = pci.PciDeviceId;
                    subSys = pci.PciSubSystemId;
                    busId = CString(pci.BusId, 32);
                }
            }
            gpus.Add(new NvmlGpuInfo(_handles.Count, name, pciId, subSys, busId));
            _handles.Add(dev);
        }
        if (gpus.Count == 0)
        {
            error = "keine NVIDIA-GPU abfragbar";
            return false;
        }
        Gpus = gpus;
        Log.Debug(Src, $"NVML geladen aus {loadedFrom}.");
        return true;
    }

    private bool TryExport(string name, out IntPtr address) => NativeLibrary.TryGetExport(_lib, name, out address) && address != IntPtr.Zero;

    private void* Export(string name) => TryExport(name, out IntPtr p) ? (void*)p : null;

    private static string? CString(byte* p, int max)
    {
        int n = 0;
        while (n < max && p[n] != 0) n++;
        string s = Encoding.UTF8.GetString(p, n).Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>Reads the current metrics of one NVML device. Unsupported values stay null. Null when closed. Never throws.</summary>
    public NvmlMetrics? ReadMetrics(int index)
    {
        try
        {
            lock (_lock)
            {
                if (!_initialized || index < 0 || index >= _handles.Count) return null;
                IntPtr dev = _handles[index];
                double? util = null, temp = null, clock = null, memClock = null, power = null, used = null, total = null;
                uint v;
                if (_getUtil != null)
                {
                    NvmlUtilization u;
                    if (_getUtil(dev, &u) == NVML_SUCCESS && u.Gpu <= 100) util = u.Gpu;
                }
                if (_getTemp != null && _getTemp(dev, NVML_TEMPERATURE_GPU, &v) == NVML_SUCCESS && v is > 0 and < 150) temp = v;
                if (_getClock != null && _getClock(dev, NVML_CLOCK_GRAPHICS, &v) == NVML_SUCCESS && v > 0) clock = v;
                if (_getClock != null && _getClock(dev, NVML_CLOCK_MEM, &v) == NVML_SUCCESS && v > 0) memClock = v;
                if (_getPower != null && _getPower(dev, &v) == NVML_SUCCESS && v > 0) power = v / 1000.0;
                if (_getMemory != null)
                {
                    NvmlMemory m;
                    if (_getMemory(dev, &m) == NVML_SUCCESS && m.Total > 0)
                    {
                        total = m.Total / (1024.0 * 1024.0);
                        used = Math.Min(m.Used, m.Total) / (1024.0 * 1024.0);
                    }
                }
                return new NvmlMetrics(util, temp, clock, memClock, power, used, total);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "NVML-Abfrage fehlgeschlagen: " + ex.Message);
            return null;
        }
    }

    /// <summary>Current clock reduction reasons of one device; null when the export is missing or the call fails. Never throws.</summary>
    public GpuThrottleInfo? ReadThrottle(int index)
    {
        try
        {
            lock (_lock)
            {
                if (!_initialized || _getClockReasons == null || index < 0 || index >= _handles.Count) return null;
                ulong mask;
                if (_getClockReasons(_handles[index], &mask) != NVML_SUCCESS) return null;
                return FromMask(mask);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "NVML-Drosselgründe nicht lesbar: " + ex.Message);
            return null;
        }
    }

    /// <summary>Maps an nvmlClocksEventReasons mask (pure, unit-testable).</summary>
    internal static GpuThrottleInfo FromMask(ulong mask) => new("NVML",
        Thermal: (mask & (ReasonSwThermalSlowdown | ReasonHwThermalSlowdown)) != 0,
        PowerCap: (mask & (ReasonSwPowerCap | ReasonHwPowerBrakeSlowdown)) != 0,
        HardwareSlowdown: (mask & ReasonHwSlowdown) != 0,
        Idle: (mask & ReasonGpuIdle) != 0,
        RawMask: mask);

    /// <summary>
    /// NVML device for a DXGI adapter: NVIDIA vendor + same PCI device id, then the same name; with several identical GPUs
    /// the first one (ambiguous, logged once by the caller). -1 when there is no match.
    /// </summary>
    internal static int Match(IReadOnlyList<NvmlGpuInfo> gpus, GpuAdapter adapter)
    {
        if (adapter is null || adapter.VendorId != Dxgi.VendorNvidia || gpus.Count == 0) return -1;
        var byDevice = gpus.Where(g => g.DeviceId == adapter.DeviceId && (g.VendorId == 0 || g.VendorId == Dxgi.VendorNvidia)).ToList();
        var byName = gpus.Where(g => string.Equals(g.Name.Trim(), adapter.Name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (byDevice.Count > 0)
            return (byDevice.FirstOrDefault(g => byName.Contains(g)) ?? byDevice[0]).Index;
        if (byName.Count > 0) return byName[0].Index;
        // PCI info unavailable on this driver and the names differ in spelling: only a single NVIDIA GPU is unambiguous.
        return gpus.Count == 1 && gpus[0].PciDeviceId == 0 ? 0 : -1;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_initialized && _shutdown != null)
            {
                try { _shutdown(); } catch (Exception ex) { Log.Debug(Src, "nvmlShutdown fehlgeschlagen: " + ex.Message); }
            }
            _initialized = false;
            _handles.Clear();
            Gpus = Array.Empty<NvmlGpuInfo>();
            // nvml.dll stays loaded: NVIDIA documents no requirement to unload, and freeing a driver DLL while another
            // component of the process might still use it is riskier than keeping one module mapped.
        }
    }
}
