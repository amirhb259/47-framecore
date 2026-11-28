using ZenkaiBooster.Core;

namespace ZenkaiBooster.Tests;

/// <summary>Reboot recovery: RunOnce registration follows the journal's empty ↔ non-empty state (fake registry).</summary>
public class RebootRecoveryTests
{
    private const string Exe = @"C:\Program Files\47 ZENKAI BOOSTER\47ZenkaiBooster.exe";

    private sealed class FakeRunOnce : IRunOnceRegistry
    {
        public readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
        public int Writes;
        public int Deletes;
        public bool Fail;

        public string? GetValue(string name)
        {
            if (Fail) throw new UnauthorizedAccessException("verweigert");
            return Values.TryGetValue(name, out var v) ? v : null;
        }

        public void SetValue(string name, string data)
        {
            if (Fail) throw new UnauthorizedAccessException("verweigert");
            Values[name] = data;
            Writes++;
        }

        public void DeleteValue(string name)
        {
            if (Fail) throw new UnauthorizedAccessException("verweigert");
            if (Values.Remove(name)) Deletes++;
        }
    }

    private static readonly Dictionary<string, string> NoData = new();

    [Fact]
    public void Command_quotes_the_exe_and_uses_the_existing_restore_all_argument()
    {
        Assert.Equal("\"" + Exe + "\" --restore-all --at-logon", RebootRecovery.BuildCommand(Exe));
        Assert.Equal(@"""C:\dotnet\dotnet.exe"" ""C:\app\47ZenkaiBooster.dll"" --restore-all --at-logon",
            RebootRecovery.BuildCommand(@"C:\dotnet\dotnet.exe", @"""C:\app\47ZenkaiBooster.dll"""));
        Assert.Equal("--restore-all", RebootRecovery.RestoreAllArgument);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("47ZenkaiBooster.exe")]
    [InlineData(@"relative\47ZenkaiBooster.exe")]
    [InlineData(@"C:\evil"" --other\x.exe")]
    public void Command_is_refused_for_unqualified_or_quoted_paths(string? path)
    {
        Assert.Null(RebootRecovery.BuildCommand(path));
    }

    [Fact]
    public void Register_is_idempotent_and_unregister_removes_the_value()
    {
        var reg = new FakeRunOnce();
        var rr = new RebootRecovery(reg, RebootRecovery.BuildCommand(Exe));

        Assert.True(rr.Sync(true));
        Assert.True(rr.Sync(true));
        Assert.Equal(1, reg.Writes);
        Assert.Equal(rr.Command, reg.Values[RebootRecovery.ValueName]);

        Assert.True(rr.Sync(false));
        Assert.True(rr.Sync(false));
        Assert.False(reg.Values.ContainsKey(RebootRecovery.ValueName));
        Assert.Equal(1, reg.Deletes);
    }

    [Fact]
    public void A_stale_value_with_another_command_is_overwritten()
    {
        var reg = new FakeRunOnce();
        reg.Values[RebootRecovery.ValueName] = @"""D:\old\47ZenkaiBooster.exe"" --restore-all";
        var rr = new RebootRecovery(reg, RebootRecovery.BuildCommand(Exe));
        Assert.True(rr.Register());
        Assert.Equal(rr.Command, reg.Values[RebootRecovery.ValueName]);
    }

    [Fact]
    public void Registry_errors_and_unknown_exe_never_throw()
    {
        var reg = new FakeRunOnce { Fail = true };
        var rr = new RebootRecovery(reg, RebootRecovery.BuildCommand(Exe));
        Assert.False(rr.Register());
        Assert.False(rr.Unregister());

        var noExe = new RebootRecovery(new FakeRunOnce(), null);
        Assert.False(noExe.Register());
        Assert.True(noExe.Unregister());
    }

    [Fact]
    public void Journal_registers_before_the_first_change_and_removes_after_the_last_restore()
    {
        using var dir = new TempDir();
        var reg = new FakeRunOnce();
        var rr = new RebootRecovery(reg, RebootRecovery.BuildCommand(Exe));
        var journal = new ChangeJournal(dir.File("journal.json")) { PendingStateChanged = rr.OnPendingStateChanged };

        bool registeredWhenRecordReturned = false;
        var first = journal.Record(ChangeKinds.ServiceStopped, "a", NoData);
        registeredWhenRecordReturned = reg.Values.ContainsKey(RebootRecovery.ValueName);
        var second = journal.Record(ChangeKinds.ServiceStopped, "b", NoData);

        Assert.True(registeredWhenRecordReturned); // write-ahead: registered before the caller applies the change
        Assert.Equal(1, reg.Writes);

        journal.Remove(first.Id);
        Assert.True(reg.Values.ContainsKey(RebootRecovery.ValueName)); // one entry still pending
        journal.Remove(second.Id);
        Assert.False(reg.Values.ContainsKey(RebootRecovery.ValueName));
    }

    [Fact]
    public void Transitions_follow_the_file_state_across_processes()
    {
        // App and watchdog/recovery run are separate ChangeJournal instances on the same file.
        using var dir = new TempDir();
        var reg = new FakeRunOnce();
        var rr = new RebootRecovery(reg, RebootRecovery.BuildCommand(Exe));
        var app = new ChangeJournal(dir.File("journal.json")) { PendingStateChanged = rr.OnPendingStateChanged };
        var restorer = new ChangeJournal(dir.File("journal.json")) { PendingStateChanged = rr.OnPendingStateChanged };

        var e = app.Record(ChangeKinds.ProcessPriority, "x", NoData);
        Assert.True(reg.Values.ContainsKey(RebootRecovery.ValueName));

        restorer.Reload();
        restorer.Remove(e.Id); // e.g. --restore-all while the app still runs
        Assert.False(reg.Values.ContainsKey(RebootRecovery.ValueName));

        // The app's in-memory view still had an entry – the next change must register again (decided on the file state).
        app.Record(ChangeKinds.ProcessPriority, "y", NoData);
        Assert.True(reg.Values.ContainsKey(RebootRecovery.ValueName));
    }

    [Fact]
    public void A_throwing_handler_does_not_break_the_journal()
    {
        using var dir = new TempDir();
        var journal = new ChangeJournal(dir.File("journal.json")) { PendingStateChanged = _ => throw new InvalidOperationException() };
        var e = journal.Record(ChangeKinds.ServiceStopped, "a", NoData);
        Assert.True(journal.HasPendingEntries);
        journal.Remove(e.Id);
        Assert.False(journal.HasPendingEntries);
    }

    private static JournalEntry Entry(string kind, string? hive = null)
    {
        var e = new JournalEntry { Kind = kind };
        if (hive != null) e.Data["hive"] = hive;
        return e;
    }

    [Fact]
    public void Elevation_is_needed_only_for_admin_kinds()
    {
        Assert.False(RebootRecovery.NeedsElevation(Array.Empty<JournalEntry>()));
        Assert.False(RebootRecovery.NeedsElevation(new[]
        {
            Entry(ChangeKinds.ProcessClosed), Entry(ChangeKinds.AdlxChill), Entry(ChangeKinds.RegistryValue, "HKCU")
        }));
        Assert.True(RebootRecovery.NeedsElevation(new[] { Entry(ChangeKinds.ProcessClosed), Entry(ChangeKinds.ServiceStopped) }));
        Assert.True(RebootRecovery.NeedsElevation(new[] { Entry(ChangeKinds.PowerSettingValue) }));
        Assert.True(RebootRecovery.NeedsElevation(new[] { Entry(ChangeKinds.RegistryValue, "HKLM") }));
        Assert.True(RebootRecovery.NeedsElevation(new[] { Entry("UnknownFutureKind") }));
    }
}
