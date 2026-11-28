using System.Text;
using ZenkaiBooster.Core;
using ZenkaiBooster.Tools.ManifestSigner;

namespace ZenkaiBooster.Tests;

public class ChangelogTests
{
    private const string Sample = """
        # Changelog

        Intro.

        ## [Unreleased]
        - kommt noch

        ## [2.1.0] – 2026-12-01
        ### Neu
        - Punkt eins, der über
          zwei Zeilen geht.
          - verschachtelt
        - Punkt zwei

        ```text
        ## keine Überschrift (Codeblock)
        ```

        ## v2.0.0
        - alt

        [2.1.0]: https://github.com/amirhb259/47-zenkai-booster/releases/tag/v2.1.0
        """;

    [Fact]
    public void Extracts_exactly_one_section_and_joins_soft_wrapped_lines()
    {
        string? s = ChangelogExtractor.Extract(Sample, "v2.1.0");
        Assert.NotNull(s);
        Assert.StartsWith("### Neu", s);
        Assert.Contains("- Punkt eins, der über zwei Zeilen geht.\n  - verschachtelt\n- Punkt zwei", s);
        Assert.Contains("## keine Überschrift (Codeblock)", s);
        Assert.DoesNotContain("alt", s);
        Assert.DoesNotContain("kommt noch", s);
    }

    [Fact]
    public void Heading_without_brackets_and_link_references_are_handled()
    {
        Assert.Equal("- alt", ChangelogExtractor.Extract(Sample, "2.0.0"));
        Assert.Null(ChangelogExtractor.Extract(Sample, "9.9.9"));
    }

    [Fact]
    public void Repository_changelog_has_a_section_for_the_current_version()
    {
        // Release gate: CI runs the tests with -p:Version=<tag>, so a tag without changelog notes fails before publishing.
        string changelog = File.ReadAllText(Path.Combine(RepoPaths.Root, "CHANGELOG.md"), Encoding.UTF8);
        string? section = ChangelogExtractor.Extract(changelog, AppInfo.Version);
        Assert.False(string.IsNullOrWhiteSpace(section), $"CHANGELOG.md hat keinen Abschnitt für Version {AppInfo.Version}.");
    }

    [Fact]
    public void AppInfo_version_is_plain_semver_without_build_metadata()
    {
        Assert.True(ZenkaiBooster.Update.SemVer.TryParse(AppInfo.Version, out _), AppInfo.Version);
        Assert.DoesNotContain("+", AppInfo.Version);
        Assert.Equal("v" + AppInfo.Version, AppInfo.DisplayVersion);
    }
}
