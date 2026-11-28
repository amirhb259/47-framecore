// =====================================================================================
//  PDH GPU counters ("GPU Engine" / "GPU Adapter Memory"). English counter names are used via
//  PdhAddEnglishCounterW so the paths work on German (and every other) Windows UI language.
//  Instance names look like  pid_1234_luid_0x00000000_0x0000D1A2_phys_0_eng_0_engtype_3D
//  and                       luid_0x00000000_0x0000D1A2_phys_0
//  The "GPU Engine" set has one instance per process × engine (hundreds), so instance names are parsed in place
//  (spans over PDH's buffer) instead of materializing a string per instance; buffers are reused between samples.
// =====================================================================================
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Gpu;

internal static unsafe class GpuPdh
{
    public const uint ERROR_SUCCESS = 0;
    public const uint PDH_MORE_DATA = 0x800007D2;
    public const uint PDH_CSTATUS_VALID_DATA = 0x0;
    public const uint PDH_CSTATUS_NEW_DATA = 0x1;
    public const uint PDH_FMT_DOUBLE = 0x00000200;
    public const uint PDH_FMT_NOCAP100 = 0x00008000;

    /// <summary>PDH_FMT_COUNTERVALUE_ITEM_W on x64: LPWSTR szName (8) + { DWORD CStatus; pad; union (8) } = 24 bytes.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct PDH_FMT_COUNTERVALUE_ITEM_W
    {
        [FieldOffset(0)] public IntPtr szName;
        [FieldOffset(8)] public uint CStatus;
        [FieldOffset(16)] public double doubleValue;

        public readonly bool IsValid =>
            (CStatus == PDH_CSTATUS_VALID_DATA || CStatus == PDH_CSTATUS_NEW_DATA) && double.IsFinite(doubleValue);

        public readonly ReadOnlySpan<char> Name =>
            szName == IntPtr.Zero ? default : MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)szName);
    }

    public static class Native
    {
        [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out PdhQueryHandle phQuery);

        [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint PdhAddEnglishCounterW(PdhQueryHandle hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true)]
        public static extern uint PdhCollectQueryData(PdhQueryHandle hQuery);

        [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize,
            out uint lpdwItemCount, IntPtr itemBuffer);

        [DllImport("pdh.dll", SetLastError = true, ExactSpelling = true)]
        public static extern uint PdhCloseQuery(IntPtr hQuery);
    }

    public sealed class PdhQueryHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public PdhQueryHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.PdhCloseQuery(handle) == ERROR_SUCCESS;
    }

    /// <summary>Extracts the adapter LUID (high&lt;&lt;32 | low) from a PDH GPU instance name.</summary>
    public static bool TryParseLuid(string instance, out long luid) => TryParseLuid(instance.AsSpan(), out luid);

    /// <summary>Extracts the adapter LUID from "…luid_0xHHHHHHHH_0xLLLLLLLL…" without allocating.</summary>
    public static bool TryParseLuid(ReadOnlySpan<char> instance, out long luid)
    {
        luid = 0;
        int at = instance.IndexOf("luid_0x", StringComparison.OrdinalIgnoreCase);
        // "luid_0x" + 8 hex + "_0x" + 8 hex = 26 chars
        if (at < 0 || instance.Length - at < 26) return false;
        var s = instance.Slice(at);
        if (s[15] != '_' || (s[16] != '0') || (s[17] is not ('x' or 'X'))) return false;
        if (!uint.TryParse(s.Slice(7, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint high)) return false;
        if (!uint.TryParse(s.Slice(18, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint low)) return false;
        luid = ((long)high << 32) | low;
        return true;
    }

    /// <summary>
    /// Extracts the physical-adapter and engine index from "…_phys_P_eng_E_…" without allocating. Several engines of an
    /// adapter can carry the same engine type (e.g. engtype_3D on eng_0 … eng_16), so utilization must be grouped per
    /// engine before it is combined per adapter.
    /// </summary>
    public static bool TryParseEngine(ReadOnlySpan<char> instance, out int phys, out int engine)
    {
        phys = 0;
        engine = 0;
        return TryParseNumberAfter(instance, "_phys_", out phys) && TryParseNumberAfter(instance, "_eng_", out engine);
    }

    private static bool TryParseNumberAfter(ReadOnlySpan<char> s, string marker, out int value)
    {
        value = 0;
        int at = s.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        var rest = s.Slice(at + marker.Length);
        int len = 0;
        while (len < rest.Length && len < 9 && char.IsAsciiDigit(rest[len])) len++;
        return len > 0 && int.TryParse(rest[..len], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Reads all items of a (wildcard) counter into <paramref name="buffer"/> (grown as needed, reused by the caller).
    /// Returns false on failure; an empty span when no instance exists. The span is valid until the buffer is reused/freed.
    /// </summary>
    public static bool TryReadArray(IntPtr counter, ref ItemBuffer buffer, out ReadOnlySpan<PDH_FMT_COUNTERVALUE_ITEM_W> items,
        uint format = PDH_FMT_DOUBLE)
    {
        items = default;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint size = buffer.Size;
            uint status = Native.PdhGetFormattedCounterArrayW(counter, format, ref size, out uint count, buffer.Pointer);
            if (status == ERROR_SUCCESS)
            {
                if (count > 0 && buffer.Pointer != IntPtr.Zero)
                    items = new ReadOnlySpan<PDH_FMT_COUNTERVALUE_ITEM_W>((void*)buffer.Pointer, (int)count);
                return true;
            }
            if (status != PDH_MORE_DATA) return false;
            if (size == 0) return true;
            buffer.Grow(size + size / 4 + 1024); // slack: the instance set grows as processes start using the GPU
        }
        return false;
    }

    /// <summary>Unmanaged, growable buffer for PdhGetFormattedCounterArrayW (owner frees it).</summary>
    public struct ItemBuffer
    {
        public IntPtr Pointer;
        public uint Size;

        public void Grow(uint size)
        {
            Free();
            Pointer = Marshal.AllocHGlobal((int)size);
            Size = size;
        }

        public void Free()
        {
            if (Pointer != IntPtr.Zero) Marshal.FreeHGlobal(Pointer);
            Pointer = IntPtr.Zero;
            Size = 0;
        }
    }

    /// <summary>
    /// Samples the 3D engine utilization of one process twice (interval apart) and returns summed utilization per
    /// adapter LUID. Null if the counters are unavailable; empty if the process has no GPU engine instances.
    /// </summary>
    public static Dictionary<long, double>? SampleProcess3DByLuid(int pid, TimeSpan interval)
    {
        string path = $@"\GPU Engine(pid_{pid}_*engtype_3D)\Utilization Percentage";
        uint status = Native.PdhOpenQueryW(null, IntPtr.Zero, out var query);
        if (status != ERROR_SUCCESS) { query.Dispose(); Log.Warn("GPU", $"PdhOpenQuery fehlgeschlagen (0x{status:X8})"); return null; }
        var buffer = new ItemBuffer();
        using (query)
        {
            try
            {
                status = Native.PdhAddEnglishCounterW(query, path, IntPtr.Zero, out var counter);
                if (status != ERROR_SUCCESS)
                {
                    // fall back to all 3D engine instances; the pid prefix filter below selects the process
                    const string allPath = @"\GPU Engine(*engtype_3D)\Utilization Percentage";
                    Log.Debug("GPU", $"PDH-Zähler '{path}' nicht verfügbar (0x{status:X8}) – verwende '{allPath}'");
                    status = Native.PdhAddEnglishCounterW(query, allPath, IntPtr.Zero, out counter);
                    if (status != ERROR_SUCCESS) { Log.Warn("GPU", $"PDH-Zähler 'GPU Engine' nicht verfügbar (0x{status:X8})"); return null; }
                }

                Native.PdhCollectQueryData(query); // first sample primes the rate counter
                Thread.Sleep(interval);
                status = Native.PdhCollectQueryData(query);
                if (status != ERROR_SUCCESS) { Log.Debug("GPU", $"PdhCollectQueryData: 0x{status:X8}"); }

                var result = new Dictionary<long, double>();
                if (!TryReadArray(counter, ref buffer, out var items)) return result;
                string prefix = $"pid_{pid}_";
                foreach (ref readonly var item in items)
                {
                    if (!item.IsValid) continue;
                    var name = item.Name;
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!TryParseLuid(name, out long luid)) continue;
                    result[luid] = result.TryGetValue(luid, out var s) ? s + item.doubleValue : item.doubleValue;
                }
                return result;
            }
            finally
            {
                buffer.Free();
            }
        }
    }
}

/// <summary>
/// Persistent PDH query for the telemetry fallback: 3D engine utilization (all processes) and dedicated
/// VRAM usage, both grouped by adapter LUID. Rate counters need two collections, so the first sample
/// after creation yields no utilization. Not thread-safe – the owner serializes calls.
/// </summary>
internal sealed class PdhGpuSampler : IDisposable
{
    private GpuPdh.PdhQueryHandle? _query;
    private IntPtr _engineCounter;
    private IntPtr _memoryCounter;
    private GpuPdh.ItemBuffer _buffer;
    private readonly Dictionary<long, double> _utilization = new();
    private readonly Dictionary<long, double> _dedicated = new();
    private readonly Dictionary<(long Luid, int Phys, int Engine), double> _perEngine = new();
    private bool _failed;

    private bool EnsureOpen()
    {
        if (_query != null) return true;
        if (_failed) return false;
        uint status = GpuPdh.Native.PdhOpenQueryW(null, IntPtr.Zero, out var q);
        if (status != GpuPdh.ERROR_SUCCESS) { q.Dispose(); _failed = true; Log.Warn("GPU", $"PdhOpenQuery fehlgeschlagen (0x{status:X8})"); return false; }

        status = GpuPdh.Native.PdhAddEnglishCounterW(q, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out _engineCounter);
        if (status != GpuPdh.ERROR_SUCCESS) { _engineCounter = IntPtr.Zero; Log.Warn("GPU", $"PDH 'GPU Engine' nicht verfügbar (0x{status:X8})"); }
        status = GpuPdh.Native.PdhAddEnglishCounterW(q, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _memoryCounter);
        if (status != GpuPdh.ERROR_SUCCESS) { _memoryCounter = IntPtr.Zero; Log.Warn("GPU", $"PDH 'GPU Adapter Memory' nicht verfügbar (0x{status:X8})"); }

        if (_engineCounter == IntPtr.Zero && _memoryCounter == IntPtr.Zero) { q.Dispose(); _failed = true; return false; }
        _query = q;
        GpuPdh.Native.PdhCollectQueryData(_query); // prime
        return true;
    }

    /// <summary>
    /// Collects one sample. Returns false if PDH is unusable. The returned dictionaries are owned by this sampler and
    /// are overwritten by the next call (the owner reads them immediately under its lock).
    /// </summary>
    public bool TrySample(out IReadOnlyDictionary<long, double> utilization3DByLuid, out IReadOnlyDictionary<long, double> dedicatedBytesByLuid)
    {
        _utilization.Clear();
        _dedicated.Clear();
        utilization3DByLuid = _utilization;
        dedicatedBytesByLuid = _dedicated;
        try
        {
            if (!EnsureOpen() || _query == null) return false;
            uint status = GpuPdh.Native.PdhCollectQueryData(_query);
            if (status != GpuPdh.ERROR_SUCCESS) { Log.Debug("GPU", $"PdhCollectQueryData: 0x{status:X8}"); return false; }

            if (_engineCounter != IntPtr.Zero) AccumulateEngines(_engineCounter, _utilization);
            if (_memoryCounter != IntPtr.Zero) Accumulate(_memoryCounter, _dedicated);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("GPU", "PDH-GPU-Abfrage fehlgeschlagen", ex);
            return false;
        }
    }

    /// <summary>
    /// Adapter utilization like Task Manager: per engine the load of all processes is summed, per adapter the busiest
    /// engine counts. Summing all engines would overstate the load on adapters that expose several engines of type 3D
    /// (e.g. 17 × engtype_3D on one adapter) and could fake a "GPU-limitiert" verdict.
    /// </summary>
    private void AccumulateEngines(IntPtr counter, Dictionary<long, double> target)
    {
        _perEngine.Clear();
        if (!GpuPdh.TryReadArray(counter, ref _buffer, out var items)) return;
        foreach (ref readonly var item in items)
        {
            if (!item.IsValid) continue;
            var name = item.Name;
            if (!GpuPdh.TryParseLuid(name, out long luid)) continue;
            GpuPdh.TryParseEngine(name, out int phys, out int engine); // unparsable → engine 0 (summed, as before)
            var key = (luid, phys, engine);
            _perEngine[key] = _perEngine.TryGetValue(key, out var s) ? s + item.doubleValue : item.doubleValue;
        }
        foreach (var (key, value) in _perEngine)
        {
            if (!target.TryGetValue(key.Luid, out var max) || value > max) target[key.Luid] = value;
        }
    }

    private void Accumulate(IntPtr counter, Dictionary<long, double> target)
    {
        if (!GpuPdh.TryReadArray(counter, ref _buffer, out var items)) return;
        foreach (ref readonly var item in items)
        {
            if (!item.IsValid || !GpuPdh.TryParseLuid(item.Name, out long luid)) continue;
            target[luid] = target.TryGetValue(luid, out var s) ? s + item.doubleValue : item.doubleValue;
        }
    }

    public void Dispose()
    {
        _query?.Dispose();
        _query = null;
        _engineCounter = _memoryCounter = IntPtr.Zero;
        _buffer.Free();
    }
}
