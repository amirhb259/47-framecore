using System.Text;
using System.Text.RegularExpressions;

namespace ZenkaiBooster.Tools.ManifestSigner;

/// <summary>
/// Extracts the notes of one version from a "Keep a Changelog"-style CHANGELOG.md, i.e. everything below the heading
/// <c>## [2.0.0] – 2026-11-28</c> (brackets, leading "v" and the date are optional) up to the next level-2 heading.
/// Link reference definitions (<c>[2.0.0]: https://…</c>) at the end of the file are not part of any section.
/// </summary>
public static partial class ChangelogExtractor
{
    [GeneratedRegex(@"^##\s+\[?v?(?<ver>[0-9A-Za-z.\-]+)\]?(\s|$)")]
    private static partial Regex VersionHeading();

    [GeneratedRegex(@"^\[[^\]]+\]:\s+\S+")]
    private static partial Regex LinkReference();

    [GeneratedRegex(@"^\s*([-*+]|\d+[.)])\s")]
    private static partial Regex ListItem();

    /// <returns>The trimmed section body, or null if the version has no section.</returns>
    public static string? Extract(string markdown, string version)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        string wanted = ManifestFormat.NormalizeVersion(version);
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        bool inSection = false, inFence = false;
        foreach (string line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) inFence = !inFence;
            if (!inFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (inSection) break;
                var m = VersionHeading().Match(line);
                inSection = m.Success && string.Equals(m.Groups["ver"].Value, wanted, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSection) continue;
            if (!inFence && LinkReference().IsMatch(line)) break;
            // Soft-wrapped continuation of the previous bullet/paragraph ("  text"): join it so that simple renderers
            // (the app's update overlay) show one bullet per item. Nested list items keep their own line.
            if (!inFence && line.Length > 0 && char.IsWhiteSpace(line[0]) && line.Trim().Length > 0
                && !ListItem().IsMatch(line) && sb.Length > 1 && sb[^1] == '\n' && sb[^2] != '\n')
            {
                sb.Length--; // drop the previous '\n'
                sb.Append(' ').Append(line.Trim()).Append('\n');
                continue;
            }
            sb.Append(line).Append('\n');
        }
        if (!inSection && sb.Length == 0) return null;
        string body = sb.ToString().Trim('\n', ' ', '\t');
        return body.Length == 0 ? null : body;
    }
}
