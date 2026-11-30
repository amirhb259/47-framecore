using System.Text;
using System.Text.RegularExpressions;
using FrameCore.Update;

namespace FrameCore.Tests;

/// <summary>
/// User settings and state in %LOCALAPPDATA%\47FrameCore must survive an update (setup over an existing install,
/// rollback) – only the install directory and the updater's own caches are ever touched.
/// </summary>
public class UpdateSettingsSurvivalTests
{
    private static readonly string IssPath = Path.Combine(RepoPaths.Root, "installer", "FrameCore.iss");

    /// <summary>Files and folders in the data dir that hold user settings or state that must outlive an update.</summary>
    private static readonly string[] UserData =
    {
        "config.json", "journal.json", "gpu_preference_backup.json", "logs", "sessions", VersionFloorStore.FileName
    };

    private static IEnumerable<string> SectionLines(string iss, string section)
    {
        bool inSection = false;
        foreach (string raw in iss.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) { inSection = line.Equals($"[{section}]", StringComparison.OrdinalIgnoreCase); continue; }
            if (inSection && line.Length > 0 && !line.StartsWith(';') && !line.StartsWith('#')) yield return line;
        }
    }

    private static string NameOf(string line) => Regex.Match(line, "Name:\\s*\"([^\"]+)\"").Groups[1].Value;

    [Fact]
    public void Setup_over_an_existing_install_deletes_only_inside_the_install_dir()
    {
        var names = SectionLines(File.ReadAllText(IssPath), "InstallDelete").Select(NameOf).ToList();
        Assert.NotEmpty(names);
        // Rebranding 2.5.1: exactly the two shortcuts of "47 ZENKAI BOOSTER" may be replaced – nothing else outside {app}.
        string[] legacyShortcuts = { @"{autoprograms}\47 ZENKAI BOOSTER.lnk", @"{autodesktop}\47 ZENKAI BOOSTER.lnk" };
        Assert.All(names.Where(n => !legacyShortcuts.Contains(n, StringComparer.Ordinal)), n => Assert.StartsWith(@"{app}\", n));
    }

    [Fact]
    public void Uninstall_cleans_only_updater_caches_never_user_settings()
    {
        var names = SectionLines(File.ReadAllText(IssPath), "UninstallDelete").Select(NameOf).ToList();
        Assert.NotEmpty(names);
        foreach (string n in names.Where(n => n.StartsWith("{localappdata}", StringComparison.OrdinalIgnoreCase)))
        {
            // the data folder of the product before the rebranding gets the same treatment (update caches only)
            string root = n.StartsWith(@"{localappdata}\47ZenkaiBooster\", StringComparison.Ordinal)
                ? @"{localappdata}\47ZenkaiBooster\" : @"{localappdata}\47FrameCore\";
            Assert.StartsWith(root, n);
            string entry = n[root.Length..];
            Assert.DoesNotContain(entry, UserData, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("*", entry.Replace("health-*.ok", "", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Installer_script_is_utf8_with_bom_and_decodes_cleanly()
    {
        byte[] bytes = File.ReadAllBytes(IssPath);
        Assert.True(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
            "Inno Setup 6 liest Skripte ohne BOM als ANSI – Umlaute würden falsch dargestellt.");
        string text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("Systemänderungen werden zurückgesetzt", text);
    }

    [Fact]
    public void Rollback_restores_the_install_dir_and_leaves_the_data_dir_alone()
    {
        using var tmp = new TempDir();
        string install = Path.Combine(tmp.Path, "install");
        string data = Path.Combine(tmp.Path, "47FrameCore");
        Directory.CreateDirectory(Path.Combine(install, "runtimes"));
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(install, "47FrameCore.exe"), "v1");
        File.WriteAllText(Path.Combine(install, "runtimes", "a.dll"), "a1");
        File.WriteAllText(Path.Combine(data, "config.json"), "{\"MonitorIntervalMs\":500}");
        File.WriteAllText(Path.Combine(data, "journal.json"), "[]");

        var backup = InstallBackup.Create(install, Path.Combine(data, "rollback", "1.0.0"));

        // A failed setup changed, added and removed files – and the new version already rewrote a setting.
        File.WriteAllText(Path.Combine(install, "47FrameCore.exe"), "v2");
        File.Delete(Path.Combine(install, "runtimes", "a.dll"));
        File.WriteAllText(Path.Combine(install, "neu.dll"), "x");
        File.WriteAllText(Path.Combine(data, "config.json"), "{\"MonitorIntervalMs\":250}");

        Assert.True(backup.RestoreTo(install, out string? error), error);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(install, "47FrameCore.exe")));
        Assert.Equal("a1", File.ReadAllText(Path.Combine(install, "runtimes", "a.dll")));
        Assert.False(File.Exists(Path.Combine(install, "neu.dll")));
        // Settings are user data, not part of the install: the rollback never reverts or deletes them.
        Assert.Equal("{\"MonitorIntervalMs\":250}", File.ReadAllText(Path.Combine(data, "config.json")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(data, "journal.json")));
    }
}
