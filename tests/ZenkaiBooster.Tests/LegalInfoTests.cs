using ZenkaiBooster.Core;
using ZenkaiBooster.ViewModels;

namespace ZenkaiBooster.Tests;

/// <summary>Einstellungen → Rechtliches: embedded license, fixed link targets, installer license source in sync.</summary>
public class LegalInfoTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "LICENSE.md"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("LICENSE.md nicht gefunden");
    }

    [Fact]
    public void License_is_embedded_and_identical_to_LICENSE_md()
    {
        string embedded = AppInfo.LicenseText;
        Assert.Contains("Proprietäre Freeware-Lizenz", embedded);
        Assert.Contains("## 4. Untersagt", embedded);
        Assert.Contains("§§ 69d und 69e Urheberrechtsgesetz", embedded);
        string onDisk = File.ReadAllText(Path.Combine(RepoRoot(), "LICENSE.md"));
        Assert.Equal(onDisk.Replace("\r\n", "\n"), embedded.Replace("\r\n", "\n"));
    }

    [Fact]
    public void License_keeps_the_software_free()
    {
        string text = AppInfo.LicenseText;
        Assert.Contains("keine Entgelte erhoben", text);
        Assert.DoesNotContain("kostenpflichtig erworben", text);
    }

    [Fact]
    public void Legal_links_are_fixed_https_targets_of_the_github_repository()
    {
        foreach (var (key, url) in MainViewModel.LegalLinks)
        {
            var uri = new Uri(url);
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("github.com", uri.Host);
            Assert.StartsWith(AppInfo.RepoUrl, url);
        }
        foreach (string required in new[] { "releases", "sicherheit", "quellcode" })
            Assert.True(MainViewModel.LegalLinks.ContainsKey(required), required);
    }

    [Fact]
    public void No_website_references_remain_in_app_installer_or_license()
    {
        string root = RepoRoot();
        string[] files =
        {
            "LICENSE.md", "README.md", Path.Combine("installer", "Lizenz.rtf"), Path.Combine("installer", "ZenkaiBooster.iss"),
            Path.Combine("src", "ZenkaiBooster", "UI", "MainWindow.xaml"), Path.Combine("src", "ZenkaiBooster", "Core", "Contracts.cs"),
        };
        foreach (string f in files)
        {
            string text = File.ReadAllText(Path.Combine(root, f));
            Assert.DoesNotContain("pages.dev", text);
            Assert.DoesNotContain("offiziellen Website", text);
        }
    }

    [Fact]
    public void Installer_requires_license_consent_from_the_generated_rtf()
    {
        string root = RepoRoot();
        string iss = File.ReadAllText(Path.Combine(root, "installer", "ZenkaiBooster.iss"));
        Assert.Contains("LicenseFile: \"Lizenz.rtf\"", iss);
        Assert.Contains("DestName: \"LIZENZ.md\"", iss);
        string rtf = File.ReadAllText(Path.Combine(root, "installer", "Lizenz.rtf"));
        Assert.StartsWith(@"{\rtf1", rtf);
        // \u228? = "ä" – proves umlauts survived the conversion
        Assert.Contains(@"Propriet\u228?re Freeware-Lizenz", rtf);
        Assert.Contains("Untersagt", rtf);
    }
}
