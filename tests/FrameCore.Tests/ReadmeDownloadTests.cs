using System.Text.RegularExpressions;

namespace FrameCore.Tests;

/// <summary>The public download links in the README: new file name only, and always the version this commit builds.</summary>
public class ReadmeDownloadTests
{
    private static string Readme() => File.ReadAllText(Path.Combine(RepoPaths.Root, "README.md"));

    private static string ProductVersion()
    {
        string props = File.ReadAllText(Path.Combine(RepoPaths.Root, "Directory.Build.props"));
        return Regex.Match(props, @"<Version>([^<]+)</Version>").Groups[1].Value;
    }

    [Fact]
    public void Readme_offers_only_the_new_installer_name()
    {
        string readme = Readme();
        Assert.DoesNotContain("47ZenkaiBooster-Setup-x64.exe", readme);
        Assert.Contains("47FrameCore-Setup-x64.exe", readme);
    }

    [Fact]
    public void Readme_download_links_point_to_the_current_version()
    {
        var links = Regex.Matches(Readme(), @"https://github\.com/amirhb259/47-framecore/releases/(?:latest/)?download/[^\s)""']+")
            .Select(m => m.Value).ToList();
        Assert.NotEmpty(links);
        string expected = $"https://github.com/amirhb259/47-framecore/releases/download/v{ProductVersion()}/47FrameCore-Setup-x64.exe";
        Assert.All(links, l => Assert.Equal(expected, l));
    }
}
