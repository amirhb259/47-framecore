using ZenkaiBooster.Core;

namespace ZenkaiBooster.Tests;

public class ChangeJournalTests
{
    private static Dictionary<string, string> Data(params (string Key, string Value)[] kv) =>
        kv.ToDictionary(x => x.Key, x => x.Value);

    [Fact]
    public void Record_is_persisted_before_returning_and_survives_a_new_instance()
    {
        using var tmp = new TempDir();
        string path = tmp.File("journal.json");

        var j1 = new ChangeJournal(path);
        Assert.False(j1.HasPendingEntries);
        var e = j1.Record(ChangeKinds.ServiceStopped, "Dienst BITS angehalten", Data(("serviceName", "BITS")));

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));

        // A fresh process (watchdog) only has the file.
        var j2 = new ChangeJournal(path);
        var loaded = Assert.Single(j2.Entries);
        Assert.Equal(e.Id, loaded.Id);
        Assert.Equal(ChangeKinds.ServiceStopped, loaded.Kind);
        Assert.Equal("Dienst BITS angehalten", loaded.Description);
        Assert.Equal("BITS", loaded.Get("serviceName"));
    }

    [Fact]
    public void Remove_and_reload_are_consistent_across_instances()
    {
        using var tmp = new TempDir();
        string path = tmp.File("journal.json");
        var app = new ChangeJournal(path);
        var a = app.Record("Test.A", "a", Data(("k", "1")));
        var b = app.Record("Test.B", "b", Data(("k", "2")));
        var c = app.Record("Test.C", "c", Data(("k", "3")));

        var watchdog = new ChangeJournal(path);
        Assert.Equal(new[] { a.Id, b.Id, c.Id }, watchdog.Entries.Select(x => x.Id));

        watchdog.Remove(b.Id);
        app.Reload();
        Assert.Equal(new[] { a.Id, c.Id }, app.Entries.Select(x => x.Id));

        // Concurrent writers must not drop each other's entries (read-modify-write under the file lock).
        var d = app.Record("Test.D", "d", Data());
        watchdog.Reload();
        Assert.Equal(new[] { a.Id, c.Id, d.Id }, watchdog.Entries.Select(x => x.Id));

        app.Remove(a.Id);
        app.Remove(c.Id);
        app.Remove(d.Id);
        Assert.False(app.HasPendingEntries);
        Assert.False(new ChangeJournal(path).HasPendingEntries);
    }

    [Fact]
    public void Removing_an_unknown_id_is_harmless()
    {
        using var tmp = new TempDir();
        var j = new ChangeJournal(tmp.File("journal.json"));
        var e = j.Record("Test.A", "a", Data());
        j.Remove("does-not-exist");
        Assert.Equal(e.Id, Assert.Single(j.Entries).Id);
    }

    [Fact]
    public void Corrupt_file_is_moved_aside_and_journal_starts_empty()
    {
        using var tmp = new TempDir();
        string path = tmp.File("journal.json");
        File.WriteAllText(path, "{ this is not json ]");

        var j = new ChangeJournal(path);

        Assert.False(j.HasPendingEntries);
        Assert.Single(Directory.GetFiles(tmp.Path, "journal.json.corrupt-*"));

        // The journal is fully usable afterwards.
        j.Record("Test.A", "a", Data());
        Assert.Single(new ChangeJournal(path).Entries);
    }

    [Fact]
    public void Record_fails_closed_when_the_journal_cannot_be_written()
    {
        using var tmp = new TempDir();
        // The journal path is an existing directory → persisting must fail → the caller must not apply the change.
        string path = tmp.File("journal.json");
        Directory.CreateDirectory(path);
        var j = new ChangeJournal(path);

        Assert.Throws<JournalWriteException>(() => j.Record("Test.A", "a", Data()));
        Assert.False(j.HasPendingEntries);
    }
}
