using System.Globalization;

namespace ZenkaiBooster.Update;

/// <summary>
/// Semantic Versioning 2.0 parsing and precedence. A leading "v"/"V" is allowed, build metadata ("+…") is ignored,
/// a prerelease sorts below its release, numeric prerelease identifiers compare numerically and below alphanumeric ones.
/// </summary>
public static class SemVer
{
    public static bool TryParse(string s, out (int Major, int Minor, int Patch, string? Pre) v)
    {
        v = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        ReadOnlySpan<char> span = s.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V')) span = span[1..];

        int plus = span.IndexOf('+');
        if (plus >= 0)
        {
            if (!ValidIdentifiers(span[(plus + 1)..], numericNoLeadingZero: false)) return false;
            span = span[..plus];
        }

        string? pre = null;
        int dash = span.IndexOf('-');
        if (dash >= 0)
        {
            var preSpan = span[(dash + 1)..];
            if (!ValidIdentifiers(preSpan, numericNoLeadingZero: true)) return false;
            pre = preSpan.ToString();
            span = span[..dash];
        }

        int d1 = span.IndexOf('.');
        if (d1 <= 0) return false;
        int d2 = span[(d1 + 1)..].IndexOf('.');
        if (d2 <= 0) return false;
        d2 += d1 + 1;

        if (!ParseCore(span[..d1], out int major) ||
            !ParseCore(span[(d1 + 1)..d2], out int minor) ||
            !ParseCore(span[(d2 + 1)..], out int patch))
            return false;

        v = (major, minor, patch, pre);
        return true;
    }

    /// <summary>
    /// Precedence: negative if a &lt; b, 0 if equal, positive if a &gt; b. A string that is not a valid version sorts below
    /// every valid version (two invalid strings compare ordinally) – so garbage can never look like an update.
    /// </summary>
    public static int Compare(string a, string b)
    {
        bool okA = TryParse(a, out var va);
        bool okB = TryParse(b, out var vb);
        if (!okA || !okB)
        {
            if (okA) return 1;
            if (okB) return -1;
            return Math.Sign(string.CompareOrdinal(a ?? "", b ?? ""));
        }

        int c = va.Major.CompareTo(vb.Major);
        if (c != 0) return c;
        c = va.Minor.CompareTo(vb.Minor);
        if (c != 0) return c;
        c = va.Patch.CompareTo(vb.Patch);
        if (c != 0) return c;

        if (va.Pre is null) return vb.Pre is null ? 0 : 1;
        if (vb.Pre is null) return -1;
        return ComparePrerelease(va.Pre, vb.Pre);
    }

    private static int ComparePrerelease(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (int i = 0; i < Math.Min(pa.Length, pb.Length); i++)
        {
            bool na = IsNumeric(pa[i]), nb = IsNumeric(pb[i]);
            int c;
            if (na && nb)
            {
                // Arbitrary length numbers without leading zeros: longer = larger, else digit-wise.
                c = pa[i].Length != pb[i].Length ? pa[i].Length.CompareTo(pb[i].Length) : string.CompareOrdinal(pa[i], pb[i]);
            }
            else if (na) c = -1;
            else if (nb) c = 1;
            else c = string.CompareOrdinal(pa[i], pb[i]);
            if (c != 0) return Math.Sign(c);
        }
        return pa.Length.CompareTo(pb.Length);
    }

    private static bool ParseCore(ReadOnlySpan<char> part, out int value)
    {
        value = 0;
        if (part.Length == 0 || (part.Length > 1 && part[0] == '0')) return false;
        foreach (char ch in part) if (ch is < '0' or > '9') return false;
        return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool ValidIdentifiers(ReadOnlySpan<char> s, bool numericNoLeadingZero)
    {
        if (s.Length == 0 || s.Length > 128) return false;
        foreach (string id in s.ToString().Split('.'))
        {
            if (id.Length == 0) return false;
            bool numeric = true;
            foreach (char ch in id)
            {
                bool alnum = ch is (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-';
                if (!alnum) return false;
                if (ch is < '0' or > '9') numeric = false;
            }
            if (numericNoLeadingZero && numeric && id.Length > 1 && id[0] == '0') return false;
        }
        return true;
    }

    private static bool IsNumeric(string s) => s.Length > 0 && s.All(ch => ch is >= '0' and <= '9');
}
