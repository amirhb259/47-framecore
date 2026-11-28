using System.Diagnostics;
using System.IO;
using ZenkaiBooster.Adaptive;
using ZenkaiBooster.Core;
using Xunit;

namespace ZenkaiBooster.Tests;

[Collection("DataDirGuard")]
public class CoreHardeningTests : IDisposable
{
    private readonly string _root;

    public CoreHardeningTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "zk-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        DataDirGuard.ForceActive = true;
    }

    public void Dispose()
    {
        DataDirGuard.ForceActive = null;
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Pin_PlainChain_CreatesAndWrites()
    {
        string data = Path.Combine(_root, "47ZenkaiBooster");
        string logs = Path.Combine(data, "logs");
        using var pin = DataDirGuard.Pin(logs, data, log: false);
        Assert.NotNull(pin);
        Assert.True(pin!.IsGuarded);
        string file = Path.Combine(logs, "a.txt");
        using (var fs = DataDirGuard.OpenWrite(pin, file, FileMode.Create, FileShare.None, writeThrough: true))
            fs.Write(new byte[] { 1, 2, 3 });
        Assert.Equal(3, new FileInfo(file).Length);
        using (var fs = DataDirGuard.OpenWrite(pin, file, FileMode.Create, FileShare.None))
            fs.Write(new byte[] { 9 });
        Assert.Equal(1, new FileInfo(file).Length);
        using (var fs = DataDirGuard.OpenWrite(pin, file, FileMode.Append, FileShare.Read))
            fs.Write(new byte[] { 7 });
        Assert.Equal(2, new FileInfo(file).Length);
        Assert.Throws<IOException>(() => DataDirGuard.OpenWrite(pin, file, FileMode.CreateNew, FileShare.None).Dispose());
        var h = DataDirGuard.OpenAppendHandle(pin, Path.Combine(logs, "b.log"), out int err);
        Assert.False(h.IsInvalid, "err " + err);
        h.Dispose();
    }

    [Fact]
    public void Pin_PinnedFolderCannotBeRenamed()
    {
        string data = Path.Combine(_root, "47ZenkaiBooster");
        using var pin = DataDirGuard.Pin(data, data, log: false);
        Assert.NotNull(pin);
        Assert.ThrowsAny<IOException>(() => Directory.Move(data, data + "-x"));
        // a second pin (other process/thread) still works
        using var pin2 = DataDirGuard.Pin(data, data, log: false);
        Assert.NotNull(pin2);
        // replace/move/delete inside the pinned folder still work
        string tmp = Path.Combine(data, "j.tmp"), target = Path.Combine(data, "j.json");
        using (var fs = DataDirGuard.OpenWrite(pin!, tmp, FileMode.Create, FileShare.None, writeThrough: true)) fs.Write(new byte[] { 1 });
        File.Move(tmp, target, overwrite: true);
        using (var fs = DataDirGuard.OpenWrite(pin!, tmp, FileMode.Create, FileShare.None, writeThrough: true)) fs.Write(new byte[] { 1, 2 });
        File.Replace(tmp, target, null, true);
        Assert.Equal(2, new FileInfo(target).Length);
        File.Move(target, target + ".corrupt-1");
        File.Delete(target + ".corrupt-1");
        Directory.CreateDirectory(Path.Combine(data, "sub"));
    }

    [Fact]
    public void Pin_JunctionInChain_Refused()
    {
        string data = Path.Combine(_root, "47ZenkaiBooster");
        Directory.CreateDirectory(data);
        string target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(target);
        string logs = Path.Combine(data, "logs");
        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{logs}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        p.WaitForExit();
        Assert.True(Directory.Exists(logs));
        Assert.Null(DataDirGuard.Pin(logs, data, log: false));
        // inactive guard → plain behaviour
        DataDirGuard.ForceActive = false;
        using var pin = DataDirGuard.Pin(logs, data, log: false);
        Assert.NotNull(pin);
        Assert.False(pin!.IsGuarded);
    }

    [Fact]
    public void Pin_HardLinkRefused()
    {
        string data = Path.Combine(_root, "47ZenkaiBooster");
        Directory.CreateDirectory(data);
        string outside = Path.Combine(_root, "victim.txt");
        File.WriteAllText(outside, "keep");
        string link = Path.Combine(data, "journal.json.tmp");
        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /H \"{link}\" \"{outside}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        p.WaitForExit();
        Assert.True(File.Exists(link));
        using var pin = DataDirGuard.Pin(data, data, log: false)!;
        Assert.Throws<IOException>(() => DataDirGuard.OpenWrite(pin, link, FileMode.Create, FileShare.None).Dispose());
        Assert.Equal("keep", File.ReadAllText(outside));
    }

    [Fact]
    public void Journal_RoundTrip_WithGuardActive()
    {
        string data = Path.Combine(_root, "47ZenkaiBooster");
        Directory.CreateDirectory(data);
        // ChangeJournal pins via AppPaths.DataDir; a path outside it is unguarded – just check it still works.
        var j = new ChangeJournal(Path.Combine(data, "journal.json"));
        var e = j.Record(ChangeKinds.PowerScheme, "x", new Dictionary<string, string> { ["originalScheme"] = Guid.Empty.ToString() });
        Assert.True(j.HasPendingEntries);
        j.Remove(e.Id);
        Assert.False(j.HasPendingEntries);
    }

    private static readonly DateTime Boot = new(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void KernelMarker_Decisions()
    {
        var m = new KernelLoggerMarker(1234, 5, Boot.Ticks, 88, 999);
        Assert.True(KernelLoggerOwnership.TryParse(KernelLoggerOwnership.Format(m), out var back));
        Assert.Equal(m, back);
        Assert.False(KernelLoggerOwnership.TryParse("1234 5", out _));

        Assert.Equal(KernelLoggerStaleAction.StopAndDelete, KernelLoggerOwnership.Decide(true, m, false, Boot, false, (88UL, 999L)));
        Assert.Equal(KernelLoggerStaleAction.DeleteMarker, KernelLoggerOwnership.Decide(true, m, false, Boot.AddHours(3), false, (88UL, 999L)));
        Assert.Equal(KernelLoggerStaleAction.DeleteMarker, KernelLoggerOwnership.Decide(true, m, false, Boot, false, (88UL, 1000L)));
        Assert.Equal(KernelLoggerStaleAction.DeleteMarker, KernelLoggerOwnership.Decide(true, m, false, Boot, false, (89UL, 999L)));
        Assert.Equal(KernelLoggerStaleAction.DeleteMarker, KernelLoggerOwnership.Decide(true, m, false, Boot, false, (88UL, 0L)));
        Assert.Equal(KernelLoggerStaleAction.DeleteMarker, KernelLoggerOwnership.Decide(true, m, false, Boot, false, null));
        Assert.Equal(KernelLoggerStaleAction.Keep, KernelLoggerOwnership.Decide(true, m, true, Boot, false, (88UL, 999L)));
        Assert.Equal(KernelLoggerStaleAction.Keep, KernelLoggerOwnership.Decide(true, m, false, Boot, true, null));
        Assert.Equal(KernelLoggerStaleAction.DeleteMarker, KernelLoggerOwnership.Decide(false, default, false, Boot, false, (88UL, 999L)));
        var pre = m with { LoggerThreadId = 0, LoggerThreadCreation = 0 };
        Assert.Equal(KernelLoggerStaleAction.DeleteMarker, KernelLoggerOwnership.Decide(true, pre, false, Boot, false, (0UL, 0L)));
    }

    [Fact]
    public void KernelLoggerQuery_NonElevated_DoesNotThrow()
    {
        // Non-elevated: either "query failed" or a result; must never throw.
        KernelLoggerOwnership.TryQueryKernelLogger("NT Kernel Logger", out _);
        KernelLoggerOwnership.TryQueryKernelLogger("47ZenkaiBooster-DoesNotExist", out var none);
        Assert.Null(none);
    }

    [Fact]
    public void RestoreCoordinator_UsesVerifiedMutex()
    {
        var j = new ChangeJournal(Path.Combine(_root, "j2.json"));
        var report = RestoreCoordinator.RestoreAll(j, Array.Empty<IRestoreHandler>());
        Assert.Equal(0, report.Failed);
        var create = typeof(RestoreCoordinator).GetMethod("CreateRestoreMutex",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        using var m1 = (Mutex?)create.Invoke(null, null);
        Assert.NotNull(m1);
        Assert.True(m1!.WaitOne(1000));
        // second open of the same (now existing) object is trusted too and waits on the same mutex
        using var m2 = (Mutex?)create.Invoke(null, null);
        Assert.NotNull(m2);
        // Mutexes are thread-affine: wait on a dedicated thread (not the pool) so m1 is released by its owner thread.
        Assert.False(OnOtherThread(() => m2!.WaitOne(200)));
        m1.ReleaseMutex();
        Assert.True(OnOtherThread(() => { bool ok = m2!.WaitOne(1000); if (ok) m2.ReleaseMutex(); return ok; }));
    }

    private static bool OnOtherThread(Func<bool> body)
    {
        bool result = false;
        var t = new Thread(() => result = body()) { IsBackground = true };
        t.Start();
        Assert.True(t.Join(5000), "worker thread did not finish");
        return result;
    }
}

[CollectionDefinition("DataDirGuard", DisableParallelization = true)]
public class DataDirGuardCollection { }
