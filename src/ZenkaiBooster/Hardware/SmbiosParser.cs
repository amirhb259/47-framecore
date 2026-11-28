// =====================================================================================
//  Defensive SMBIOS parser for the raw table returned by GetSystemFirmwareTable('RSMB').
//  RawSMBIOSData: Used20CallingMethod@0, Major@1, Minor@2, DmiRevision@3, Length@4 (DWORD), table data@8.
//  Each structure: Type@0, Length@1 (formatted part), Handle@2, followed by a string set ending in a double NUL.
//  Only fields inside a structure's declared length are read; anything malformed ends parsing (never throws).
// =====================================================================================
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace ZenkaiBooster.Hardware;

internal sealed record SmbiosData(
    IReadOnlyList<MemoryModule> Modules,
    int? ChassisType,
    string? SystemManufacturer,
    string? SystemProduct);

internal static class SmbiosParser
{
    private const byte TypeSystem = 1;
    private const byte TypeChassis = 3;
    private const byte TypeMemoryDevice = 17;
    private const byte TypeEnd = 127;

    public static SmbiosData? Parse(ReadOnlySpan<byte> raw)
    {
        try
        {
            if (raw.Length < 8) return null;
            uint tableLength = BinaryPrimitives.ReadUInt32LittleEndian(raw[4..]);
            int end = (int)Math.Min((long)raw.Length, 8L + tableLength);
            var modules = new List<MemoryModule>();
            int? chassis = null;
            string? sysManufacturer = null, sysProduct = null;

            int off = 8;
            while (off + 4 <= end)
            {
                byte type = raw[off];
                int len = raw[off + 1];
                if (len < 4 || off + len > end) break;
                ReadOnlySpan<byte> formatted = raw.Slice(off, len);

                // String set: from off+len up to (and including) the double NUL.
                int strStart = off + len;
                int p = strStart;
                while (p + 1 < end && !(raw[p] == 0 && raw[p + 1] == 0)) p++;
                if (p + 1 >= end) break; // unterminated → stop, the rest is not trustworthy
                var strings = SplitStrings(raw[strStart..p]);

                switch (type)
                {
                    case TypeSystem when len > 0x05:
                        sysManufacturer ??= Clean(Str(strings, formatted[0x04]));
                        sysProduct ??= Clean(Str(strings, formatted[0x05]));
                        break;
                    case TypeChassis when len > 0x05:
                        chassis ??= formatted[0x05] & 0x7F;
                        break;
                    case TypeMemoryDevice:
                        var m = ParseMemoryDevice(formatted, strings);
                        if (m != null) modules.Add(m);
                        break;
                }
                if (type == TypeEnd) break;
                off = p + 2;
            }
            return new SmbiosData(modules, chassis, sysManufacturer, sysProduct);
        }
        catch
        {
            return null;
        }
    }

    private static MemoryModule? ParseMemoryDevice(ReadOnlySpan<byte> s, IReadOnlyList<string> strings)
    {
        if (s.Length < 0x0E) return null;
        ushort size = BinaryPrimitives.ReadUInt16LittleEndian(s[0x0C..]);
        if (size == 0 || size == 0xFFFF) return null; // empty slot / unknown size
        long bytes;
        if (size == 0x7FFF)
        {
            if (s.Length < 0x20) return null;
            uint ext = BinaryPrimitives.ReadUInt32LittleEndian(s[0x1C..]) & 0x7FFFFFFF;
            if (ext == 0) return null;
            bytes = ext * 1024L * 1024;
        }
        else
        {
            bool kb = (size & 0x8000) != 0;
            bytes = (size & 0x7FFF) * (kb ? 1024L : 1024L * 1024);
        }
        if (bytes <= 0) return null;

        string? device = s.Length > 0x10 ? Clean(Str(strings, s[0x10])) : null;
        string? bank = s.Length > 0x11 ? Clean(Str(strings, s[0x11])) : null;
        string? type = s.Length > 0x12 ? MemoryTypeName(s[0x12]) : null;
        int? speed = ReadSpeed(s, 0x15, 0x54);
        string? manufacturer = s.Length > 0x17 ? Clean(Str(strings, s[0x17])) : null;
        string? part = s.Length > 0x1A ? Clean(Str(strings, s[0x1A])) : null;
        int? configured = ReadSpeed(s, 0x20, 0x58);
        return new MemoryModule(device, bank, bytes, speed, configured, type, manufacturer, part);
    }

    /// <summary>WORD speed (MT/s); 0xFFFF → DWORD extended speed (SMBIOS 3.3). 0 = unknown.</summary>
    private static int? ReadSpeed(ReadOnlySpan<byte> s, int wordOffset, int extOffset)
    {
        if (s.Length < wordOffset + 2) return null;
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(s[wordOffset..]);
        if (v == 0) return null;
        if (v != 0xFFFF) return v;
        if (s.Length < extOffset + 4) return null;
        uint ext = BinaryPrimitives.ReadUInt32LittleEndian(s[extOffset..]) & 0x7FFFFFFF;
        return ext is > 0 and < 1_000_000 ? (int)ext : null;
    }

    internal static string? MemoryTypeName(byte code) => code switch
    {
        0x12 => "DDR",
        0x13 => "DDR2",
        0x18 => "DDR3",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        _ => null
    };

    private static List<string> SplitStrings(ReadOnlySpan<byte> area)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i <= area.Length; i++)
        {
            if (i == area.Length || area[i] == 0)
            {
                if (i > start) list.Add(Encoding.ASCII.GetString(area[start..i]));
                start = i + 1;
            }
        }
        return list;
    }

    private static string? Str(IReadOnlyList<string> strings, byte index) =>
        index == 0 || index > strings.Count ? null : strings[index - 1];

    private static readonly string[] Placeholders =
    {
        "Default string", "To Be Filled By O.E.M.", "To be filled by O.E.M.", "System Product Name", "System manufacturer",
        "Not Specified", "Unknown", "None", "N/A", "OEM", "O.E.M."
    };

    /// <summary>Trims and drops empty strings and well-known firmware placeholders.</summary>
    internal static string? Clean(string? s)
    {
        if (s is null) return null;
        s = s.Trim().Trim('\0').Trim();
        if (s.Length == 0) return null;
        return Placeholders.Any(p => string.Equals(p, s, StringComparison.OrdinalIgnoreCase)) ? null : s;
    }

    // ---------------------------------------------------------------- chassis / channels

    /// <summary>SMBIOS chassis types of portable devices (Portable, Laptop, Notebook, Hand Held, Sub Notebook, Tablet, Convertible, Detachable).</summary>
    internal static bool? IsPortableChassis(int? chassisType) => chassisType switch
    {
        8 or 9 or 10 or 11 or 14 or 30 or 31 or 32 => true,
        // Desktop, Low Profile, Pizza Box, Mini Tower, Tower, All in One, Space-saving, Lunch Box, Main Server,
        // Sealed-case PC, Rack Mount, Mini PC, Stick PC
        3 or 4 or 5 or 6 or 7 or 13 or 15 or 16 or 17 or 24 or 23 or 35 or 36 => false,
        _ => null // Other, Unknown, docking stations, blade enclosures … → decided by the battery
    };

    private static readonly Regex[] ChannelPatterns =
    {
        new(@"(?:CHANNEL|CHAN|CH)[\s_\-]*([A-H])(?![A-Z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"DIMM[\s_\-]*([A-H])[\s_\-]*\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^\s*([A-H])[\s_\-]*\d\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    };

    /// <summary>
    /// Channel guess for the populated modules: one module → 1; otherwise the number of distinct channel letters in the
    /// locator strings when every module has one; null when the strings give no usable hint.
    /// </summary>
    internal static int? GuessChannels(IReadOnlyList<MemoryModule> modules)
    {
        if (modules.Count == 0) return null;
        if (modules.Count == 1) return 1;
        var letters = new HashSet<char>();
        foreach (var m in modules)
        {
            char? c = ChannelLetter(m.BankLocator) ?? ChannelLetter(m.DeviceLocator);
            if (c is null) return null;
            letters.Add(c.Value);
        }
        return letters.Count;
    }

    private static char? ChannelLetter(string? locator)
    {
        if (string.IsNullOrWhiteSpace(locator)) return null;
        foreach (var re in ChannelPatterns)
        {
            var m = re.Match(locator);
            if (m.Success) return char.ToUpperInvariant(m.Groups[1].Value[0]);
        }
        return null;
    }
}
