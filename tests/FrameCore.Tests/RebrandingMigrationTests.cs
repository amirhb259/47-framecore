using FrameCore.Core;
using FrameCore.Tools.ManifestSigner;
using FrameCore.Update;

namespace FrameCore.Tests;

/// <summary>Rebranding 2.5.1 ("47 ZENKAI BOOSTER" → "47 FRAMECORE"): data migration and update compatibility.</summary>
public class RebrandingMigrationTests
{
    private static void Migrate(string legacy, string target, bool elevated = false) =>
        LegacyIdentity.MigrateDataDir(legacy, target, elevated, (path, root) => new ChangeJournal(path, root));

    [Fact]
    public void Settings_floor_and_gpu_backup_are_copied_but_never_overwrite_new_files()
    {
        using var tmp = new TempDir();
        string legacy = Path.Combine(tmp.Path, "47ZenkaiBooster"), target = Path.Combine(tmp.Path, "47FrameCore");
        Directory.CreateDirectory(Path.Combine(legacy, "sessions"));
        File.WriteAllText(Path.Combine(legacy, "config.json"), "{\"old\":true}");
        File.WriteAllText(Path.Combine(legacy, "update-version-floor.json"), "{\"highest\":\"2.5.0\"}");
        File.WriteAllText(Path.Combine(legacy, "gpu_preference_backup.json"), "{}");
        File.WriteAllText(Path.Combine(legacy, "sessions", "session-20261128-120000.csv"), "a;b");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "config.json"), "{\"new\":true}");

        Migrate(legacy, target);

        Assert.Equal("{\"new\":true}", File.ReadAllText(Path.Combine(target, "config.json")));     // never overwritten
        Assert.Equal("{\"highest\":\"2.5.0\"}", File.ReadAllText(Path.Combine(target, "update-version-floor.json")));
        Assert.True(File.Exists(Path.Combine(target, "gpu_preference_backup.json")));
        Assert.True(File.Exists(Path.Combine(target, "sessions", "session-20261128-120000.csv")));
        Assert.True(File.Exists(Path.Combine(legacy, "config.json")));                              // old folder stays

        // second run: marker present → nothing copied again (a newer legacy file must not replace migrated data)
        File.WriteAllText(Path.Combine(legacy, "gpu_preference_backup.json"), "{\"changed\":1}");
        File.Delete(Path.Combine(target, "gpu_preference_backup.json"));
        Migrate(legacy, target);
        Assert.False(File.Exists(Path.Combine(target, "gpu_preference_backup.json")));
    }

    [Fact]
    public void Pending_journal_entries_move_to_the_new_journal_with_their_data()
    {
        using var tmp = new TempDir();
        string legacy = Path.Combine(tmp.Path, "47ZenkaiBooster"), target = Path.Combine(tmp.Path, "47FrameCore");
        Directory.CreateDirectory(legacy);
        var old = new ChangeJournal(Path.Combine(legacy, "journal.json"), legacy);
        old.Record(ChangeKinds.ServiceStopped, "Dienst wuauserv angehalten", new Dictionary<string, string> { ["serviceName"] = "wuauserv" });
        old.Record(ChangeKinds.PowerScheme, "Energieplan", new Dictionary<string, string> { ["originalScheme"] = "381b4222-f694-41f0-9685-ff5bb260df2e" });

        Migrate(legacy, target);

        var moved = new ChangeJournal(Path.Combine(target, "journal.json"), target);
        Assert.Equal(2, moved.Entries.Count);
        Assert.Equal("wuauserv", moved.Entries.Single(e => e.Kind == ChangeKinds.ServiceStopped).Get("serviceName"));
        Assert.False(new ChangeJournal(Path.Combine(legacy, "journal.json"), legacy).HasPendingEntries);
    }

    [Fact]
    public void Elevated_run_moves_the_journal_but_copies_no_files()
    {
        using var tmp = new TempDir();
        string legacy = Path.Combine(tmp.Path, "47ZenkaiBooster"), target = Path.Combine(tmp.Path, "47FrameCore");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "config.json"), "{}");
        new ChangeJournal(Path.Combine(legacy, "journal.json"), legacy)
            .Record(ChangeKinds.ServiceStopped, "x", new Dictionary<string, string> { ["serviceName"] = "BITS" });

        // Elevated: the journal may move (guarded), but files are never copied from the user-writable old folder.
        Migrate(legacy, target, elevated: true);
        Assert.False(File.Exists(Path.Combine(target, "config.json")));
    }

    [Fact]
    public void Nothing_happens_without_an_old_folder()
    {
        using var tmp = new TempDir();
        string target = Path.Combine(tmp.Path, "47FrameCore");
        Migrate(Path.Combine(tmp.Path, "missing"), target);
        Assert.False(Directory.Exists(target));
    }

    // ------------------------------------------------------------------ update compatibility

    private const string Sha = "0000000000000000000000000000000000000000000000000000000000000000";

    private static UpdateManifest Manifest(string name, string url) =>
        new("2.5.1", DateTimeOffset.UnixEpoch, "stable", new UpdateAsset(name, url, 1, Sha), "", null);

    [Fact]
    public void New_clients_accept_the_new_and_the_transition_form()
    {
        UpdatePolicy.EnsureExpectedInstaller(Manifest("47FrameCore-Setup-x64.exe",
            "https://github.com/amirhb259/47-framecore/releases/download/v2.5.1/47FrameCore-Setup-x64.exe"));
        UpdatePolicy.EnsureExpectedInstaller(Manifest("47ZenkaiBooster-Setup-x64.exe",
            "https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.5.1/47ZenkaiBooster-Setup-x64.exe"));
    }

    [Theory]
    [InlineData("47ZenkaiBooster-Setup-x64.exe", "https://github.com/amirhb259/47-framecore/releases/download/v2.5.1/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("47FrameCore-Setup-x64.exe", "https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.5.1/47FrameCore-Setup-x64.exe")]
    [InlineData("47ZenkaiBooster-Setup-x64.exe", "https://github.com/someone/47-zenkai-booster/releases/download/v2.5.1/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("47ZenkaiBooster-Setup-x64.exe", "https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.5.0/47ZenkaiBooster-Setup-x64.exe")]
    public void Mixed_or_foreign_forms_are_rejected(string name, string url)
    {
        Assert.Throws<UpdateVerificationException>(() => UpdatePolicy.EnsureExpectedInstaller(Manifest(name, url)));
    }

    [Fact]
    public void The_release_tool_builds_exactly_the_form_old_clients_require()
    {
        // Clients up to 2.5.0 compare against this exact string (UpdatePolicy.ExpectedInstallerUrl of those versions).
        Assert.Equal("https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.5.1/47ZenkaiBooster-Setup-x64.exe",
            ManifestFormat.LegacyInstallerUrl("2.5.1"));
        Assert.Equal(UpdatePolicy.LegacyInstallerUrl("2.5.1"), ManifestFormat.LegacyInstallerUrl("2.5.1"));
        Assert.Equal(LegacyIdentity.InstallerAssetName, ManifestFormat.LegacyInstallerAssetName);
    }

    [Fact]
    public void Own_processes_old_and_new_are_never_throttled()
    {
        var cfg = new BoosterConfig();
        Assert.Contains("47FrameCore", cfg.NeverTouchProcesses);
        Assert.Contains("47ZenkaiBooster", cfg.NeverTouchProcesses);
    }
}
