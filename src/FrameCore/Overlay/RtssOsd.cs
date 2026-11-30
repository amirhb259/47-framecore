using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FrameCore.Core;

namespace FrameCore.Overlay;

/// <summary>Result of one attempt to hand the overlay text to RTSS.</summary>
public enum RtssWriteResult
{
    /// <summary>Text is in RTSS' OSD slot; RTSS draws it in the game.</summary>
    Written,
    /// <summary>RTSS is not running (its shared memory does not exist).</summary>
    NotRunning,
    /// <summary>RTSS is running but its shared memory is busy right now – try again on the next refresh.</summary>
    Busy,
    /// <summary>Shared memory exists but has an unknown layout, or every OSD slot is taken.</summary>
    Unsupported
}

/// <summary>
/// Optional bridge to RivaTuner Statistics Server (RTSS). RTSS is a separate, user-installed program that renders an
/// on-screen display inside games – also in true exclusive full screen, where no external window can appear. This class
/// only writes plain text into the OSD slot of RTSS' documented shared memory (<c>RTSSSharedMemoryV2</c>, the interface
/// of the RTSS SDK that HWiNFO, AIDA64 and others use). It never starts, installs or configures RTSS, never touches the
/// game process and never hooks anything itself – rendering, and the in-game hook it needs, are entirely RTSS'.
///
/// Layout (RTSSSharedMemory.h): header DWORDs Signature 'RTSS', Version, AppEntrySize, AppArrOffset, AppArrSize,
/// OSDEntrySize, OSDArrOffset, OSDArrSize, OSDFrame, Busy (v2.14+). Each OSD entry: szOSD[256], szOSDOwner[256],
/// szOSDEx[4096] (v2.7+), …. Entry 0 belongs to RTSS; clients claim a free entry by writing their owner name.
/// </summary>
public sealed unsafe class RtssOsdClient
{
    public const string DefaultMappingName = "RTSSSharedMemoryV2";
    /// <summary>Owner tag of our OSD slot. Also used to release a slot left behind by a crashed instance.</summary>
    public const string OwnerName = "47FrameCore";

    internal const uint Signature = 0x52545353;            // 'RTSS' as an MSVC multi-character constant
    internal const uint MinVersion = 0x00020000;
    internal const uint OsdExVersion = 0x00020007;         // szOSDEx (4096 chars) available
    internal const uint BusyFlagVersion = 0x0002000E;      // dwBusy lock available
    internal const int HeaderSize = 40;
    internal const int OsdLen = 256, OwnerLen = 256, OsdExLen = 4096;
    internal const int OwnerOffset = OsdLen, OsdExOffset = OsdLen + OwnerLen;
    private const int OffVersion = 4, OffOsdEntrySize = 20, OffOsdArrOffset = 24, OffOsdArrSize = 28, OffOsdFrame = 32, OffBusy = 36;

    private static readonly byte[] OwnerBytes = Encoding.ASCII.GetBytes(OwnerName);
    private readonly string _mappingName;

    public RtssOsdClient(string mappingName = DefaultMappingName) => _mappingName = mappingName;

    /// <summary>True when RTSS is running and exposes a shared memory layout this client understands.</summary>
    public bool IsAvailable()
    {
        bool ok = false;
        Access(map => { ok = true; return true; }, out var result);
        return ok && result != RtssWriteResult.Unsupported;
    }

    /// <summary>Puts <paramref name="text"/> into our OSD slot (claims a free slot the first time).</summary>
    public RtssWriteResult Write(string text)
    {
        byte[] bytes = Encode(text);
        Access(map =>
        {
            byte* entry = FindEntry(map, claim: true);
            if (entry is null) return false;
            bool ex = map.Version >= OsdExVersion;
            byte* dst = ex ? entry + OsdExOffset : entry;
            int cap = (ex ? OsdExLen : OsdLen) - 1;
            int n = Math.Min(bytes.Length, cap);
            Marshal.Copy(bytes, 0, (IntPtr)dst, n);
            dst[n] = 0;
            if (ex) entry[0] = 0;   // legacy field unused – keeps old RTSS builds from showing stale text
            Interlocked.Increment(ref *(int*)(map.Base + OffOsdFrame));
            return true;
        }, out var r);
        return r;
    }

    /// <summary>
    /// Frees our slot (text and owner) so RTSS stops showing it. Safe to call at any time – also on start-up to clean up
    /// after a crashed instance; it only ever touches the slot tagged <see cref="OwnerName"/>.
    /// </summary>
    public bool Release()
    {
        bool released = false;
        Access(map =>
        {
            byte* entry = FindEntry(map, claim: false);
            if (entry is null) return true;
            entry[0] = 0;
            if (map.Version >= OsdExVersion) entry[OsdExOffset] = 0;
            entry[OwnerOffset] = 0;
            Interlocked.Increment(ref *(int*)(map.Base + OffOsdFrame));
            released = true;
            return true;
        }, out _);
        return released;
    }

    // ------------------------------------------------------------------ shared memory access
    private readonly struct Map
    {
        public Map(byte* b, uint version, long size) { Base = b; Version = version; Size = size; }
        public byte* Base { get; }
        public uint Version { get; }
        public long Size { get; }
    }

    private delegate bool MapAction(Map map);

    /// <summary>Opens the mapping for one operation (as the RTSS SDK does) – nothing is kept open between refreshes.</summary>
    private void Access(MapAction action, out RtssWriteResult result)
    {
        IntPtr h = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, false, _mappingName);
        if (h == IntPtr.Zero) { result = RtssWriteResult.NotRunning; return; }
        try
        {
            IntPtr view = MapViewOfFile(h, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, UIntPtr.Zero);
            if (view == IntPtr.Zero) { result = RtssWriteResult.NotRunning; return; }
            try
            {
                long size = RegionSize(view);
                byte* b = (byte*)view;
                if (size < HeaderSize || *(uint*)b != Signature) { result = RtssWriteResult.Unsupported; return; }
                uint version = *(uint*)(b + OffVersion);
                if (version < MinVersion || !LayoutValid(b, version, size)) { result = RtssWriteResult.Unsupported; return; }

                bool locked = false;
                if (version >= BusyFlagVersion)
                {
                    // RTSS SDK: _interlockedbittestandset(&dwBusy, 0); skip this refresh if someone else holds it.
                    if ((Interlocked.Or(ref *(int*)(b + OffBusy), 1) & 1) != 0) { result = RtssWriteResult.Busy; return; }
                    locked = true;
                }
                try
                {
                    result = action(new Map(b, version, size)) ? RtssWriteResult.Written : RtssWriteResult.Unsupported;
                }
                finally
                {
                    if (locked) Interlocked.And(ref *(int*)(b + OffBusy), ~1);
                }
            }
            finally { UnmapViewOfFile(view); }
        }
        catch (Exception ex)
        {
            Log.Debug("Overlay", "RTSS-Zugriff fehlgeschlagen: " + ex.Message);
            result = RtssWriteResult.Unsupported;
        }
        finally { CloseHandle(h); }
    }

    private static bool LayoutValid(byte* b, uint version, long size)
    {
        uint entrySize = *(uint*)(b + OffOsdEntrySize), arrOffset = *(uint*)(b + OffOsdArrOffset), arrSize = *(uint*)(b + OffOsdArrSize);
        long needed = version >= OsdExVersion ? OsdExOffset + OsdExLen : OsdLen + OwnerLen;
        if (entrySize < needed || arrSize < 2 || arrSize > 1024 || arrOffset < HeaderSize) return false;
        return arrOffset + (long)entrySize * arrSize <= size;
    }

    /// <summary>Our slot; with <paramref name="claim"/> a free slot is taken when we have none (SDK two-pass search).</summary>
    private static byte* FindEntry(Map map, bool claim)
    {
        byte* b = map.Base;
        uint entrySize = *(uint*)(b + OffOsdEntrySize), arrOffset = *(uint*)(b + OffOsdArrOffset), arrSize = *(uint*)(b + OffOsdArrSize);
        for (int pass = 0; pass < (claim ? 2 : 1); pass++)
        {
            for (uint i = 1; i < arrSize; i++)   // entry 0 is RTSS' own
            {
                byte* e = b + arrOffset + (long)i * entrySize;
                byte* owner = e + OwnerOffset;
                if (pass == 1 && owner[0] == 0)
                {
                    Marshal.Copy(OwnerBytes, 0, (IntPtr)owner, OwnerBytes.Length);
                    owner[OwnerBytes.Length] = 0;
                }
                if (OwnerIsUs(owner)) return e;
            }
        }
        return null;
    }

    private static bool OwnerIsUs(byte* owner)
    {
        for (int i = 0; i < OwnerBytes.Length; i++)
            if (owner[i] != OwnerBytes[i]) return false;
        return owner[OwnerBytes.Length] == 0;
    }

    private static long RegionSize(IntPtr view)
    {
        if (VirtualQuery(view, out var info, (UIntPtr)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>()) == UIntPtr.Zero) return 0;
        return (long)(ulong)info.RegionSize;
    }

    /// <summary>
    /// RTSS reads 8-bit ANSI text. Latin-1 covers everything the overlay prints (ä, ö, ü, Ø, °); anything else becomes '?'.
    /// </summary>
    internal static byte[] Encode(string text) => Encoding.Latin1.GetBytes(text);

    // ------------------------------------------------------------------ native
    private const uint FILE_MAP_WRITE = 0x0002, FILE_MAP_READ = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint access, bool inherit, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr view);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr VirtualQuery(IntPtr address, out MEMORY_BASIC_INFORMATION info, UIntPtr length);
}

/// <summary>
/// Turns the overlay values into RTSS OSD text. Uses the same metrics, order, labels, number formats and colours as the
/// window overlay. RTSS formatting tags: <c>&lt;C=RRGGBB&gt;</c> sets a colour, <c>&lt;C&gt;</c> restores it.
/// Position and size of the OSD are RTSS settings (its own on-screen-display position and zoom).
/// </summary>
public static class RtssOsdFormatter
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private const string Dash = "-";

    public static string Format(OverlayData d, OverlaySettings s)
    {
        string accent = Hex(s.AccentColor), text = Hex(s.TextColor);
        bool compact = s.Density == OverlayDensity.Compact;
        var parts = new List<string>();

        string head = $"<C={accent}>47 FRAMECORE<C>";
        if (d.IsStale) head += " (veraltet)";
        parts.Add(head);

        foreach (var m in OverlayView.Order(s))
        {
            if (m == OverlayMetric.FrameTimeGraph) continue;   // text-only OSD; the graph stays in the window overlay
            string value = m switch
            {
                OverlayMetric.Fps => Fmt(d.Fps, "F0"),
                OverlayMetric.AverageFps => Fmt(d.AverageFps, "F0"),
                OverlayMetric.OnePercentLow => Fmt(d.OnePercentLow, "F0"),
                OverlayMetric.PointOnePercentLow => Fmt(d.PointOnePercentLow, "F0"),
                OverlayMetric.FrameTime => Fmt(d.FrameTimeMs, "F2"),
                OverlayMetric.CpuUsage => Fmt(d.CpuPercent, "F0"),
                OverlayMetric.GpuUsage => Fmt(d.GpuPercent, "F0"),
                OverlayMetric.CpuTemperature => Fmt(d.CpuTemperatureC, "F0"),
                OverlayMetric.GpuTemperature => Fmt(d.GpuTemperatureC, "F0"),
                OverlayMetric.CpuClock => Fmt(d.CpuClockMhz, "N0"),
                OverlayMetric.GpuClock => Fmt(d.GpuClockMhz, "N0"),
                OverlayMetric.RamUsage => Pair(d.RamUsedGb, d.RamTotalGb),
                OverlayMetric.VramUsage => Pair(d.VramUsedGb, d.VramTotalGb),
                OverlayMetric.BoostStatus => d.BoostActive ? "aktiv" : "aus",
                _ => Dash
            };
            string unit = OverlayView.Unit(m);
            if (m == OverlayMetric.Fps) unit = "";
            string label = m switch
            {
                // the compact temperature/clock labels ("CPU") would be ambiguous in a text line
                OverlayMetric.CpuTemperature or OverlayMetric.GpuTemperature or OverlayMetric.CpuClock or OverlayMetric.GpuClock
                    => OverlayView.Label(m, compact: false),
                _ => OverlayView.Label(m, compact)
            };
            string valueColor = m == OverlayMetric.BoostStatus && d.BoostActive ? accent : text;
            parts.Add($"{label} <C={valueColor}>{value}{(unit.Length > 0 && value != Dash ? " " + unit : "")}<C>");
        }
        if (d.FrameGeneration == true) parts.Add("Frame Generation aktiv");

        return string.Join(s.Orientation == OverlayOrientation.Horizontal ? "  |  " : "\n", parts);
    }

    private static string Hex(string color) =>
        OverlaySettings.TryParseColor(color, out var c) ? $"{c.R:X2}{c.G:X2}{c.B:X2}" : "FFFFFF";

    private static string Fmt(double? v, string format) => v is double x && double.IsFinite(x) ? x.ToString(format, De) : Dash;

    private static string Pair(double? used, double? total) => used is double u && double.IsFinite(u)
        ? total is double t && t > 0 ? u.ToString("F1", De) + " / " + t.ToString("F1", De) : u.ToString("F1", De)
        : Dash;
}
