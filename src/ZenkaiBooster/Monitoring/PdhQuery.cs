using System.Runtime.InteropServices;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Monitoring;

/// <summary>One item of a formatted PDH counter array (layout of PDH_FMT_COUNTERVALUE_ITEM_W on x64, 24 bytes).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal readonly unsafe struct PdhArrayItem
{
    [FieldOffset(0)] private readonly char* _name;
    [FieldOffset(8)] private readonly uint _cStatus;
    [FieldOffset(16)] private readonly double _value;

    /// <summary>PDH_CSTATUS_VALID_DATA / PDH_CSTATUS_NEW_DATA and a finite value.</summary>
    public bool IsValid => (_cStatus == 0 || _cStatus == 1) && double.IsFinite(_value);

    public double Value => _value;

    /// <summary>Instance name without allocation; only valid until the next read on the owning <see cref="PdhQuery"/>.</summary>
    public ReadOnlySpan<char> Name => _name == null ? default : MemoryMarshal.CreateReadOnlySpanFromNullTerminated(_name);
}

/// <summary>
/// Thin, exception-free wrapper around ONE long-lived PDH query (pdh.dll). Counters are added by their English path
/// (locale independent). Rate counters need two collections before they deliver values. Wildcard counters are read
/// into a buffer that is reused across samples, so steady-state sampling does not allocate.
/// Not thread-safe – callers serialize access.
/// </summary>
internal sealed unsafe class PdhQuery : IDisposable
{
    private IntPtr _query;
    private readonly List<IntPtr> _counters = new();
    private IntPtr _arrayBuffer;
    private uint _arrayBufferSize;
    private bool _disposed;

    private PdhQuery(IntPtr query) => _query = query;

    /// <summary>Opens a real-time PDH query. Returns null (logged) on failure.</summary>
    public static PdhQuery? TryOpen()
    {
        try
        {
            uint status = PdhNative.PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query);
            if (status != PdhNative.ERROR_SUCCESS || query == IntPtr.Zero)
            {
                Log.Warn("PDH", $"PdhOpenQuery fehlgeschlagen (0x{status:X8})");
                return null;
            }
            return new PdhQuery(query);
        }
        catch (Exception ex)
        {
            Log.Warn("PDH", "pdh.dll nicht verfügbar", ex);
            return null;
        }
    }

    /// <summary>Adds a counter by English path. Returns the counter handle or IntPtr.Zero on failure.</summary>
    public IntPtr AddCounter(string englishPath)
    {
        if (_disposed || _query == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            uint status = PdhNative.PdhAddEnglishCounterW(_query, englishPath, IntPtr.Zero, out IntPtr counter);
            if (status != PdhNative.ERROR_SUCCESS || counter == IntPtr.Zero)
            {
                Log.Debug("PDH", $"Counter '{englishPath}' nicht verfügbar (0x{status:X8})");
                return IntPtr.Zero;
            }
            _counters.Add(counter);
            return counter;
        }
        catch (Exception ex)
        {
            Log.Warn("PDH", $"PdhAddEnglishCounter '{englishPath}' fehlgeschlagen", ex);
            return IntPtr.Zero;
        }
    }

    /// <summary>Removes a previously added counter (e.g. when switching to a fallback counter).</summary>
    public void RemoveCounter(IntPtr counter)
    {
        if (_disposed || counter == IntPtr.Zero) return;
        try
        {
            if (_counters.Remove(counter)) PdhNative.PdhRemoveCounter(counter);
        }
        catch (Exception ex) { Log.Debug("PDH", "PdhRemoveCounter fehlgeschlagen: " + ex.Message); }
    }

    /// <summary>Collects one sample for all counters of the query.</summary>
    public bool Collect()
    {
        if (_disposed || _query == IntPtr.Zero) return false;
        try
        {
            uint status = PdhNative.PdhCollectQueryData(_query);
            // PDH_NO_DATA: query has no counters or none returned data – not an error worth logging repeatedly.
            return status == PdhNative.ERROR_SUCCESS;
        }
        catch (Exception ex)
        {
            Log.Warn("PDH", "PdhCollectQueryData fehlgeschlagen", ex);
            return false;
        }
    }

    /// <summary>Formatted value of a single-instance counter, null if not (yet) valid.</summary>
    public double? GetValue(IntPtr counter)
    {
        if (_disposed || counter == IntPtr.Zero) return null;
        try
        {
            uint status = PdhNative.PdhGetFormattedCounterValue(counter,
                PdhNative.PDH_FMT_DOUBLE | PdhNative.PDH_FMT_NOCAP100, out _, out var value);
            if (status != PdhNative.ERROR_SUCCESS || !PdhNative.IsValid(value.CStatus)) return null;
            double d = value.doubleValue;
            return double.IsFinite(d) ? d : null;
        }
        catch (Exception ex)
        {
            Log.Debug("PDH", "PdhGetFormattedCounterValue fehlgeschlagen: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// All items of a wildcard counter (check <see cref="PdhArrayItem.IsValid"/>). The span points into a buffer owned by
    /// this query and is only valid until the next <see cref="GetArray"/> call or <see cref="Dispose"/>.
    /// Empty when no data is available yet or on error.
    /// </summary>
    public ReadOnlySpan<PdhArrayItem> GetArray(IntPtr counter)
    {
        if (_disposed || counter == IntPtr.Zero) return default;
        const uint format = PdhNative.PDH_FMT_DOUBLE | PdhNative.PDH_FMT_NOCAP100;
        try
        {
            // The instance set can change between the sizing and the reading call; retry a few times.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                uint size = _arrayBufferSize;
                uint status = PdhNative.PdhGetFormattedCounterArrayW(counter, format, ref size, out uint count, _arrayBuffer);
                if (status == PdhNative.ERROR_SUCCESS)
                    return count == 0 || _arrayBuffer == IntPtr.Zero
                        ? default
                        : new ReadOnlySpan<PdhArrayItem>((void*)_arrayBuffer, (int)count);
                if (status != PdhNative.PDH_MORE_DATA || size == 0) return default;

                // Grow with some slack so a few new instances do not force another reallocation.
                uint newSize = size + size / 4 + 256;
                IntPtr grown = Marshal.AllocHGlobal((int)newSize);
                if (_arrayBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_arrayBuffer);
                _arrayBuffer = grown;
                _arrayBufferSize = newSize;
            }
            return default;
        }
        catch (Exception ex)
        {
            Log.Debug("PDH", "PdhGetFormattedCounterArray fehlgeschlagen: " + ex.Message);
            return default;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_query != IntPtr.Zero) PdhNative.PdhCloseQuery(_query); // also frees all counters of the query
        }
        catch (Exception ex) { Log.Debug("PDH", "PdhCloseQuery fehlgeschlagen: " + ex.Message); }
        _query = IntPtr.Zero;
        _counters.Clear();
        if (_arrayBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_arrayBuffer);
            _arrayBuffer = IntPtr.Zero;
            _arrayBufferSize = 0;
        }
    }

    private static class PdhNative
    {
        public const uint ERROR_SUCCESS = 0;
        public const uint PDH_MORE_DATA = 0x800007D2;
        public const uint PDH_CSTATUS_VALID_DATA = 0x00000000;
        public const uint PDH_CSTATUS_NEW_DATA = 0x00000001;
        public const uint PDH_FMT_DOUBLE = 0x00000200;
        public const uint PDH_FMT_NOCAP100 = 0x00008000;

        public static bool IsValid(uint cstatus) => cstatus == PDH_CSTATUS_VALID_DATA || cstatus == PDH_CSTATUS_NEW_DATA;

        // PDH_FMT_COUNTERVALUE: DWORD CStatus; union { LONG; double; LONGLONG; LPCSTR; LPCWSTR } (8-byte aligned).
        [StructLayout(LayoutKind.Explicit, Size = 16)]
        public struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double doubleValue;
            [FieldOffset(8)] public long largeValue;
        }

        // PDH functions return a PDH_STATUS code directly; SetLastError kept per project convention.
        [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

        [DllImport("pdh.dll", SetLastError = true)]
        public static extern uint PdhRemoveCounter(IntPtr hCounter);

        [DllImport("pdh.dll", SetLastError = true)]
        public static extern uint PdhCollectQueryData(IntPtr hQuery);

        [DllImport("pdh.dll", SetLastError = true)]
        public static extern uint PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PDH_FMT_COUNTERVALUE pValue);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, out uint lpdwItemCount, IntPtr ItemBuffer);

        [DllImport("pdh.dll", SetLastError = true)]
        public static extern uint PdhCloseQuery(IntPtr hQuery);
    }
}
