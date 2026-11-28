// =====================================================================================
//  DXGI adapter enumeration (CreateDXGIFactory1 → IDXGIFactory1::EnumAdapters1 → GetDesc1).
//  COM calls go through the vtable by index (dxgi.h):
//    IUnknown: QueryInterface 0, AddRef 1, Release 2
//    IDXGIObject: SetPrivateData 3, SetPrivateDataInterface 4, GetPrivateData 5, GetParent 6
//    IDXGIFactory: EnumAdapters 7, MakeWindowAssociation 8, GetWindowAssociation 9, CreateSwapChain 10,
//                  CreateSoftwareAdapter 11;  IDXGIFactory1: EnumAdapters1 12, IsCurrent 13
//    IDXGIAdapter: EnumOutputs 7, GetDesc 8, CheckInterfaceSupport 9;  IDXGIAdapter1: GetDesc1 10
// =====================================================================================
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal static unsafe class Dxgi
{
    private const int VT_Release = 2;
    private const int VT_Factory1_EnumAdapters1 = 12;
    private const int VT_Adapter1_GetDesc1 = 10;

    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;

    public const uint VendorAmd = 0x1002;
    public const uint VendorIntel = 0x8086;
    public const uint VendorNvidia = 0x10DE;
    private const ulong TwoGiB = 2UL << 30;

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    /// <summary>DXGI_ADAPTER_DESC1 (x64 size 312 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint AdapterLuidLowPart;
        public int AdapterLuidHighPart;
        public uint Flags;
    }

    private static class Native
    {
        [DllImport("dxgi.dll", SetLastError = true, ExactSpelling = true)]
        public static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);
    }

    private static void* Fn(void* obj, int index) => (*(void***)obj)[index];

    private static void ComRelease(void* p)
    {
        if (p != null) ((delegate* unmanaged[Stdcall]<void*, uint>)Fn(p, VT_Release))(p);
    }

    /// <summary>LUID as one 64-bit value: HighPart in the upper 32 bits, LowPart in the lower 32 bits.</summary>
    public static long MakeLuid(int high, uint low) => ((long)high << 32) | low;

    /// <summary>Formats a LUID the way PDH GPU instance names do: luid_0xHHHHHHHH_0xLLLLLLLL.</summary>
    public static string FormatLuid(long luid) => $"luid_0x{(uint)(luid >> 32):X8}_0x{(uint)(luid & 0xFFFFFFFF):X8}";

    // AMD iGPU names: "AMD Radeon(TM) Graphics", "AMD Radeon Graphics", "AMD Radeon(TM) Vega 8 Graphics",
    // "AMD Radeon(TM) 780M Graphics" / "AMD Radeon 890M" (three digits + M without "RX"/"Pro" = APU graphics).
    private static readonly Regex AmdIntegratedName = new(
        @"^AMD Radeon(\(TM\))?( Vega \d+)? Graphics$|^AMD Radeon(\(TM\))? \d{3}M( Graphics)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Intel iGPU names: "Intel(R) UHD Graphics 770", "Intel(R) Iris(R) Xe Graphics", "Intel(R) HD Graphics 630",
    // "Intel(R) Graphics", "Intel(R) Arc(TM) Graphics" (Meteor/Lunar Lake iGPU; discrete Arc has a model, e.g. "A770").
    private static readonly Regex IntelIntegratedName = new(
        @"^Intel\(R\) (UHD|Iris|HD Graphics)|^Intel\(R\) (Arc\(TM\) )?Graphics$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Fallback iGPU heuristic (GpuManager overrides it from ADLX's GPU type when ADLX knows the adapter).
    /// AMD/Intel only: dedicated memory below 2 GiB (UMA carve-out; BIOS can set 1–2 GiB) or a known iGPU name.
    /// </summary>
    internal static bool LooksIntegrated(uint vendorId, string name, ulong dedicatedBytes)
    {
        if (vendorId == VendorAmd)
            return dedicatedBytes < TwoGiB || AmdIntegratedName.IsMatch(name.Trim());
        if (vendorId == VendorIntel)
            return dedicatedBytes < TwoGiB || IntelIntegratedName.IsMatch(name.Trim());
        return false;
    }

    /// <summary>Enumerates hardware adapters (software adapters skipped). Throws nothing; empty list on failure.</summary>
    public static List<GpuAdapter> EnumerateAdapters()
    {
        var result = new List<GpuAdapter>();
        IntPtr pFactory = IntPtr.Zero;
        try
        {
            int hr = Native.CreateDXGIFactory1(IID_IDXGIFactory1, out pFactory);
            if (hr < 0 || pFactory == IntPtr.Zero)
            {
                Log.Warn("GPU", $"CreateDXGIFactory1 fehlgeschlagen (HRESULT 0x{hr:X8})");
                return result;
            }
            void* factory = (void*)pFactory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Fn(factory, VT_Factory1_EnumAdapters1);

            for (uint i = 0; i < 64; i++)
            {
                void* adapter = null;
                hr = enumAdapters1(factory, i, &adapter);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                if (hr < 0 || adapter == null)
                {
                    Log.Warn("GPU", $"EnumAdapters1({i}) fehlgeschlagen (HRESULT 0x{hr:X8})");
                    break;
                }
                try
                {
                    DXGI_ADAPTER_DESC1 desc;
                    hr = ((delegate* unmanaged[Stdcall]<void*, DXGI_ADAPTER_DESC1*, int>)Fn(adapter, VT_Adapter1_GetDesc1))(adapter, &desc);
                    if (hr < 0) { Log.Warn("GPU", $"GetDesc1 fehlgeschlagen (HRESULT 0x{hr:X8})"); continue; }
                    if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0) continue;

                    string name = new string(desc.Description).TrimEnd('\0').Trim();
                    ulong dedicated = desc.DedicatedVideoMemory;
                    bool integrated = LooksIntegrated(desc.VendorId, name, dedicated);
                    result.Add(new GpuAdapter(name, MakeLuid(desc.AdapterLuidHighPart, desc.AdapterLuidLowPart),
                        desc.VendorId, desc.DeviceId, dedicated, integrated));
                }
                finally { ComRelease(adapter); }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("GPU", "DXGI-Adapter konnten nicht aufgelistet werden", ex);
        }
        finally
        {
            if (pFactory != IntPtr.Zero)
            {
                try { ComRelease((void*)pFactory); } catch { /* ignore */ }
            }
        }
        return result;
    }
}
