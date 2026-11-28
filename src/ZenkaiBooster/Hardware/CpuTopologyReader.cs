// =====================================================================================
//  Processor cores and L3 caches via GetLogicalProcessorInformationEx(RelationAll).
//  Record layouts (winnt.h, x64):
//    SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: Relationship@0 (int), Size@4 (uint), union @8
//    PROCESSOR_RELATIONSHIP: Flags@8 (LTP_PC_SMT = 1), EfficiencyClass@9, GroupCount@30, GroupMask[]@32
//    CACHE_RELATIONSHIP:     Level@8, CacheSize@12, Type@16, GroupCount@38 (0 on builds before it existed → 1), GroupMasks[]@40
//    GROUP_AFFINITY (16 bytes): Mask@0 (KAFFINITY, 8 bytes), Group@8
// =====================================================================================
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ZenkaiBooster.Core;
using static ZenkaiBooster.Hardware.HardwareNative;

namespace ZenkaiBooster.Hardware;

internal static class CpuTopologyReader
{
    private const string Src = "Hardware";
    private const int GroupAffinitySize = 16;
    private const byte LTP_PC_SMT = 0x1;

    /// <summary>Reads the live topology. Null when the API fails (never throws).</summary>
    public static CpuTopologyFacts? Read()
    {
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationAll, null, ref len);
            int err = Marshal.GetLastWin32Error();
            if (len == 0 || err != ERROR_INSUFFICIENT_BUFFER)
            {
                Log.Debug(Src, $"GetLogicalProcessorInformationEx: keine Puffergröße (Fehler {err}).");
                return null;
            }
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var buf = new byte[len];
                uint got = len;
                if (GetLogicalProcessorInformationEx(RelationAll, buf, ref got))
                    return Parse(buf.AsSpan(0, (int)Math.Min(got, (uint)buf.Length)));
                err = Marshal.GetLastWin32Error();
                if (err != ERROR_INSUFFICIENT_BUFFER) break;
                len = got; // topology changed between the calls (hot-add) → retry with the new size
            }
            Log.Debug(Src, $"GetLogicalProcessorInformationEx fehlgeschlagen (Fehler {err}).");
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Prozessortopologie konnte nicht gelesen werden", ex);
            return null;
        }
    }

    /// <summary>Parses a RelationAll buffer. Unknown or malformed records are skipped; never throws.</summary>
    public static CpuTopologyFacts? Parse(ReadOnlySpan<byte> buf)
    {
        var cores = new List<CpuCore>();
        var l3 = new List<(long Size, List<ProcessorGroupMask> Masks)>();
        int off = 0;
        while (off + 8 <= buf.Length)
        {
            int relationship = BinaryPrimitives.ReadInt32LittleEndian(buf[off..]);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(buf[(off + 4)..]);
            if (size < 8 || off + size > buf.Length) break;
            ReadOnlySpan<byte> rec = buf.Slice(off, size);

            if (relationship == RelationProcessorCore && size >= 32)
            {
                byte flags = rec[8];
                byte eff = rec[9];
                int groupCount = BinaryPrimitives.ReadUInt16LittleEndian(rec[30..]);
                var masks = ReadMasks(rec, 32, Math.Max(1, groupCount));
                if (masks.Count > 0) cores.Add(new CpuCore(eff, (flags & LTP_PC_SMT) != 0, masks));
            }
            else if (relationship == RelationCache && size >= 40)
            {
                byte level = rec[8];
                uint cacheSize = BinaryPrimitives.ReadUInt32LittleEndian(rec[12..]);
                int type = BinaryPrimitives.ReadInt32LittleEndian(rec[16..]);
                int groupCount = BinaryPrimitives.ReadUInt16LittleEndian(rec[38..]);
                // L3, unified or data (instruction/trace caches are never L3 in practice, skip them anyway).
                if (level == 3 && type is 0 or 2 && cacheSize > 0)
                {
                    var masks = ReadMasks(rec, 40, Math.Max(1, groupCount));
                    if (masks.Count > 0) l3.Add((cacheSize, masks));
                }
            }
            off += size;
        }
        if (cores.Count == 0) return null;

        // Stable order: by the first logical processor of each domain.
        var domains = l3
            .OrderBy(d => d.Masks.Min(m => ((long)m.Group << 6) + System.Numerics.BitOperations.TrailingZeroCount(m.Mask)))
            .Select((d, i) => new L3CacheDomain(i, d.Size, d.Masks))
            .ToList();
        return new CpuTopologyFacts(cores, domains);
    }

    private static List<ProcessorGroupMask> ReadMasks(ReadOnlySpan<byte> rec, int start, int count)
    {
        var list = new List<ProcessorGroupMask>(count);
        for (int i = 0; i < count; i++)
        {
            int o = start + i * GroupAffinitySize;
            if (o + 10 > rec.Length) break;
            ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(rec[o..]);
            ushort group = BinaryPrimitives.ReadUInt16LittleEndian(rec[(o + 8)..]);
            if (mask != 0) list.Add(new ProcessorGroupMask(group, mask));
        }
        return list;
    }

    /// <summary>
    /// X3D (3D V-Cache) from cache sizes only: an L3 domain ≥ 96 MB, or – on a non-hybrid CPU – asymmetric L3 domains where
    /// the larger is ≥ 64 MB and at least twice the smaller (dual-CCD X3D). The size thresholds keep hybrid designs with
    /// different CCX sizes (e.g. 16 MB + 8 MB) from being mistaken for X3D. Null when no L3 domain is known.
    /// </summary>
    public static bool? DetectX3D(IReadOnlyList<L3CacheDomain> domains, bool? hybrid)
    {
        if (domains.Count == 0) return null;
        const long Mb = 1024L * 1024;
        long max = domains.Max(d => d.SizeBytes), min = domains.Min(d => d.SizeBytes);
        if (max >= 96 * Mb) return true;
        return domains.Count > 1 && hybrid != true && max >= 64 * Mb && max >= 2 * min;
    }

    public static bool? HasAsymmetricL3(IReadOnlyList<L3CacheDomain> domains) =>
        domains.Count == 0 ? null : domains.Select(d => d.SizeBytes).Distinct().Count() > 1;
}
