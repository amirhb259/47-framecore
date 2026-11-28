using ZenkaiBooster.Core;

namespace ZenkaiBooster.Tests;

public class RestoreCoordinatorTests
{
    /// <summary>Records the order of restore calls; result per kind is configurable.</summary>
    private sealed class FakeHandler(string kind, List<string> calls, Func<JournalEntry, bool>? result = null) : IRestoreHandler
    {
        public string Kind { get; } = kind;

        public bool Restore(JournalEntry entry)
        {
            calls.Add(entry.Description);
            return result?.Invoke(entry) ?? true;
        }
    }

    private sealed class ThrowingHandler(string kind) : IRestoreHandler
    {
        public string Kind { get; } = kind;
        public bool Restore(JournalEntry entry) => throw new InvalidOperationException("boom");
    }

    private static readonly Dictionary<string, string> NoData = new();

    [Fact]
    public void Restores_in_reverse_creation_order_and_empties_the_journal()
    {
        using var tmp = new TempDir();
        var journal = new ChangeJournal(tmp.File("journal.json"));
        var calls = new List<string>();
        journal.Record(ChangeKinds.ProcessPriority, "1", NoData);
        journal.Record(ChangeKinds.ServiceStopped, "2", NoData);
        journal.Record(ChangeKinds.ProcessPriority, "3", NoData);
        journal.Record(ChangeKinds.ProcessDefaultCpuSets, "4", NoData);

        var report = RestoreCoordinator.RestoreAll(journal, new IRestoreHandler[]
        {
            new FakeHandler(ChangeKinds.ProcessPriority, calls),
            new FakeHandler(ChangeKinds.ServiceStopped, calls),
            new FakeHandler(ChangeKinds.ProcessDefaultCpuSets, calls),
        });

        Assert.Equal(new[] { "4", "3", "2", "1" }, calls);
        Assert.Equal(4, report.Restored);
        Assert.Equal(0, report.Failed);
        Assert.False(journal.HasPendingEntries);
        Assert.False(new ChangeJournal(journal.FilePath).HasPendingEntries);
    }

    [Fact]
    public void Persistent_kinds_are_restored_first_and_setting_before_scheme()
    {
        using var tmp = new TempDir();
        var journal = new ChangeJournal(tmp.File("journal.json"));
        var calls = new List<string>();
        journal.Record(ChangeKinds.PowerScheme, "scheme", NoData);
        journal.Record(ChangeKinds.ProcessPriority, "prio", NoData);
        journal.Record(ChangeKinds.PowerSettingValue, "setting", NoData);
        journal.Record(ChangeKinds.ServiceStopped, "service", NoData);

        RestoreCoordinator.RestoreAll(journal, new IRestoreHandler[]
        {
            new FakeHandler(ChangeKinds.PowerScheme, calls),
            new FakeHandler(ChangeKinds.PowerSettingValue, calls),
            new FakeHandler(ChangeKinds.ProcessPriority, calls),
            new FakeHandler(ChangeKinds.ServiceStopped, calls),
        });

        Assert.Equal(new[] { "setting", "scheme", "service", "prio" }, calls);
    }

    [Fact]
    public void Failed_throwing_and_unknown_entries_are_kept_for_a_retry()
    {
        using var tmp = new TempDir();
        var journal = new ChangeJournal(tmp.File("journal.json"));
        var calls = new List<string>();
        var ok = journal.Record(ChangeKinds.ProcessPriority, "ok", NoData);
        var fails = journal.Record(ChangeKinds.ServiceStopped, "fails", NoData);
        var throws = journal.Record(ChangeKinds.AdlxChill, "throws", NoData);
        var unknown = journal.Record("Kind.FromTheFuture", "unknown", NoData);

        var report = RestoreCoordinator.RestoreAll(journal, new IRestoreHandler[]
        {
            new FakeHandler(ChangeKinds.ProcessPriority, calls),
            new FakeHandler(ChangeKinds.ServiceStopped, calls, _ => false),
            new ThrowingHandler(ChangeKinds.AdlxChill),
        });

        Assert.Equal(1, report.Restored);
        Assert.Equal(3, report.Failed);
        var left = new ChangeJournal(journal.FilePath).Entries.Select(e => e.Id).ToHashSet();
        Assert.DoesNotContain(ok.Id, left);
        Assert.Contains(fails.Id, left);
        Assert.Contains(throws.Id, left);
        Assert.Contains(unknown.Id, left);
        Assert.NotEmpty(report.Messages);

        // Second pass with a working handler (watchdog retry) clears the transient failure.
        RestoreCoordinator.RestoreAll(journal, new IRestoreHandler[] { new FakeHandler(ChangeKinds.ServiceStopped, calls) });
        Assert.DoesNotContain(fails.Id, journal.Entries.Select(e => e.Id));
    }

    [Fact]
    public void RestoreEntries_reverts_only_the_given_entries_in_the_same_order()
    {
        using var tmp = new TempDir();
        var journal = new ChangeJournal(tmp.File("journal.json"));
        var calls = new List<string>();
        var session = journal.Record(ChangeKinds.ServiceStopped, "session", NoData);          // not part of the experiment
        var e1 = journal.Record(ChangeKinds.ProcessPriority, "exp-1", NoData);
        var e2 = journal.Record(ChangeKinds.ProcessPowerThrottling, "exp-2", NoData);
        var e3 = journal.Record(ChangeKinds.PowerSettingValue, "exp-3", NoData);
        IRestoreHandler[] handlers =
        {
            new FakeHandler(ChangeKinds.ServiceStopped, calls),
            new FakeHandler(ChangeKinds.ProcessPriority, calls),
            new FakeHandler(ChangeKinds.ProcessPowerThrottling, calls),
            new FakeHandler(ChangeKinds.PowerSettingValue, calls),
        };

        var report = RestoreCoordinator.RestoreEntries(journal, handlers, new[] { e1.Id, e2.Id, e3.Id, "already-gone" });

        Assert.Equal(new[] { "exp-3", "exp-2", "exp-1" }, calls);
        Assert.Equal(3, report.Restored);
        Assert.Equal(session.Id, Assert.Single(new ChangeJournal(journal.FilePath).Entries).Id);

        // Empty id list is a no-op and never touches the session's own entries.
        Assert.Equal(0, RestoreCoordinator.RestoreEntries(journal, handlers, Array.Empty<string>()).Restored);
        Assert.Single(journal.Entries);
    }

    [Fact]
    public void Empty_journal_is_a_no_op()
    {
        using var tmp = new TempDir();
        var journal = new ChangeJournal(tmp.File("journal.json"));
        var report = RestoreCoordinator.RestoreAll(journal, Array.Empty<IRestoreHandler>());
        Assert.Equal(0, report.Restored);
        Assert.Equal(0, report.Failed);
    }
}
