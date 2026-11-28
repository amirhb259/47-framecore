using ZenkaiBooster.Core;
using ZenkaiBooster.Engine;

namespace ZenkaiBooster.Tests;

/// <summary>Builds a fake nanos world install (Unreal layout) in a temp directory.</summary>
internal sealed class FakeInstall : IDisposable
{
    private readonly TempDir _dir = new();

    public FakeInstall(string folder = "nanos-world-playtest", bool engine = true, bool stub = true, bool content = true,
        string exe = GameInstallValidator.DefaultExeName)
    {
        Root = Path.Combine(_dir.Path, "Steam Library", "steamapps", "common", folder);
        Win64 = Path.Combine(Root, "NanosWorld", "Binaries", "Win64");
        Directory.CreateDirectory(Win64);
        if (engine) Directory.CreateDirectory(Path.Combine(Root, "Engine"));
        if (content) Directory.CreateDirectory(Path.Combine(Root, "NanosWorld", "Content"));
        if (stub) File.WriteAllText(Path.Combine(Root, "NanosWorld.exe"), "stub");
        GameExe = Path.Combine(Win64, exe);
        File.WriteAllText(GameExe, "game");
        File.WriteAllText(Path.Combine(Win64, "NanosWorldCrashHelper.exe"), "x");
        File.WriteAllText(Path.Combine(Win64, "NanosWorldWebUIHelper.exe"), "x");
        Directory.CreateDirectory(Path.Combine(Root, "Server"));
        File.WriteAllText(Path.Combine(Root, "Server", "NanosWorldServer.exe"), "x");
    }

    public string Library => Path.Combine(_dir.Path, "Steam Library");
    public string Root { get; }
    public string Win64 { get; }
    public string GameExe { get; }

    public void Dispose() => _dir.Dispose();
}

public class GameInstallValidatorTests
{
    [Fact]
    public void ValidLayout_WithStubAndContent_IsAccepted()
    {
        using var inst = new FakeInstall();
        var r = GameInstallValidator.ValidateLayout(inst.GameExe, "NanosWorld-Win64-Shipping");
        Assert.True(r.IsValid, r.Reason);
        Assert.Equal(inst.Root, r.InstallRoot);
        Assert.Equal(inst.GameExe, r.NormalizedPath);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void EitherStubOrContentIsEnough(bool stub, bool content)
    {
        using var inst = new FakeInstall(stub: stub, content: content);
        Assert.True(GameInstallValidator.ValidateLayout(inst.GameExe, null).IsValid);
    }

    [Fact]
    public void NeitherStubNorContent_IsRejected()
    {
        using var inst = new FakeInstall(stub: false, content: false);
        var r = GameInstallValidator.ValidateLayout(inst.GameExe, null);
        Assert.False(r.IsValid);
        Assert.Contains("Content", r.Reason);
    }

    [Fact]
    public void MissingEngineFolder_IsRejected()
    {
        using var inst = new FakeInstall(engine: false);
        var r = GameInstallValidator.ValidateLayout(inst.GameExe, null);
        Assert.False(r.IsValid);
        Assert.Contains("Engine", r.Reason);
    }

    [Fact]
    public void AnyInstallFolderAndDrive_Works_AndExtendedPrefixIsStripped()
    {
        using var inst = new FakeInstall(folder: "Meine Spiele (non-Steam) ÄÖÜ");
        Assert.True(GameInstallValidator.ValidateLayout(inst.GameExe, null).IsValid);
        Assert.True(GameInstallValidator.ValidateLayout(@"\\?\" + inst.GameExe, null).IsValid);
        Assert.True(GameInstallValidator.ValidateLayout(inst.GameExe.ToUpperInvariant(), null).IsValid);
    }

    [Fact]
    public void ExeOutsideUnrealLayout_IsRejected()
    {
        using var dir = new TempDir();
        string exe = dir.File(GameInstallValidator.DefaultExeName);
        File.WriteAllText(exe, "x");
        Directory.CreateDirectory(dir.File("Engine"));
        var r = GameInstallValidator.ValidateLayout(exe, null);
        Assert.False(r.IsValid);
        Assert.Contains("Unreal-Installationslayout", r.Reason);
    }

    [Fact]
    public void ExeFileMissing_IsRejected()
    {
        using var inst = new FakeInstall();
        File.Delete(inst.GameExe);
        Assert.False(GameInstallValidator.ValidateLayout(inst.GameExe, null).IsValid);
    }

    [Fact]
    public void LookAlikes_AreRejectedWithReason()
    {
        using var inst = new FakeInstall();
        var launcher = GameInstallValidator.ValidateLayout(Path.Combine(inst.Root, "NanosWorld.exe"), null);
        var server = GameInstallValidator.ValidateLayout(Path.Combine(inst.Root, "Server", "NanosWorldServer.exe"), null);
        var crash = GameInstallValidator.ValidateLayout(Path.Combine(inst.Win64, "NanosWorldCrashHelper.exe"), null);
        var webui = GameInstallValidator.ValidateLayout(Path.Combine(inst.Win64, "NanosWorldWebUIHelper.exe"), null);
        Assert.False(launcher.IsValid);
        Assert.Contains("Launcher", launcher.Reason);
        Assert.False(server.IsValid);
        Assert.Contains("Server", server.Reason);
        Assert.False(crash.IsValid);
        Assert.Contains("Absturz", crash.Reason);
        Assert.False(webui.IsValid);
        Assert.Contains("Web-UI", webui.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NanosWorld-Win64-Shipping.exe")]
    [InlineData(@"relative\NanosWorld\Binaries\Win64\NanosWorld-Win64-Shipping.exe")]
    [InlineData("C:\\bad<>|path\\NanosWorld-Win64-Shipping.exe")]
    public void UnusablePaths_AreRejected_WithoutThrowing(string? path)
    {
        var r = GameInstallValidator.ValidateLayout(path, null);
        Assert.False(r.IsValid);
        Assert.False(string.IsNullOrEmpty(r.Reason));
    }

    [Theory]
    [InlineData("NanosWorld-Win64-Shipping", "NanosWorld-Win64-Shipping.exe")]
    [InlineData("NanosWorld-Win64-Shipping.EXE", "NanosWorld-Win64-Shipping.exe")]
    [InlineData("  ", "NanosWorld-Win64-Shipping.exe")]
    [InlineData(null, "NanosWorld-Win64-Shipping.exe")]
    public void ExeNameNormalization(string? configured, string expected) =>
        Assert.Equal(expected, GameInstallValidator.NormalizeExeName(configured));
}

public class GameMetadataCheckTests
{
    // Values read from the real NanosWorld-Win64-Shipping.exe / NanosWorld.exe (UE 5.7 playtest build).
    private static readonly GameFileMetadata RealGame = new("nanos world", "NanosWorld", "NanosWorld-Win64-Shipping.exe",
        "Go Horse Studios", "nanos world", "++UE5+Release-5.7-CL-51494982", "++UE5+Release-5.7-CL-51494982");
    private static readonly GameFileMetadata RealLauncher = new("BootstrapPackagedGame", "UnrealEngine",
        "BootstrapPackagedGame-Win64-Shipping.exe", "Epic Games, Inc.", "BootstrapPackagedGame", "++UE5+Release-5.7-CL-51494982", null);

    [Fact]
    public void RealGameMetadata_IsConfirmed() =>
        Assert.Equal(GameMetadataVerdict.Confirmed, GameMetadataCheck.Evaluate(RealGame, null).Verdict);

    [Fact]
    public void LauncherRenamedToGameExe_Contradicts() =>
        Assert.Equal(GameMetadataVerdict.Contradicting, GameMetadataCheck.Evaluate(RealLauncher, null).Verdict);

    [Fact]
    public void CrashpadRenamed_Contradicts()
    {
        var crashpad = new GameFileMetadata("Sentry Native SDK", "sentry-native", "crashpad_handler.exe", null, "Crashpad Handler", "0.16.8", "0.16.8");
        Assert.Equal(GameMetadataVerdict.Contradicting, GameMetadataCheck.Evaluate(crashpad, null).Verdict);
    }

    [Fact]
    public void MissingResource_IsOnlySoft()
    {
        Assert.Equal(GameMetadataVerdict.Unknown, GameMetadataCheck.Evaluate(null, null).Verdict);
        Assert.Equal(GameMetadataVerdict.Unknown,
            GameMetadataCheck.Evaluate(new GameFileMetadata(null, null, null, null, null, null, null), null).Verdict);
    }

    [Fact]
    public void ForeignProduct_Contradicts() =>
        Assert.Equal(GameMetadataVerdict.Contradicting,
            GameMetadataCheck.Evaluate(new GameFileMetadata("Notepad", "notepad", null, null, null, null, null), null).Verdict);

    [Fact]
    public void TryRead_OnTextFile_ReturnsEmptyFields_AndUnknownVerdict()
    {
        using var inst = new FakeInstall();
        var md = GameFileMetadata.TryRead(inst.GameExe);
        Assert.Equal(GameMetadataVerdict.Unknown, GameMetadataCheck.Evaluate(md, null).Verdict);
        Assert.Null(GameFileMetadata.TryRead(null));
    }
}

public class GameExitClassifierTests
{
    [Fact]
    public void ExitCodeZero_IsNormal()
    {
        var e = GameExitClassifier.Classify(0, null);
        Assert.Equal(GameExitKind.Normal, e.Kind);
        Assert.False(e.IsCrash);
    }

    [Fact]
    public void AccessViolation_IsCrash_WithGermanName()
    {
        var e = GameExitClassifier.Classify(unchecked((int)0xC0000005), null);
        Assert.Equal(GameExitKind.Crash, e.Kind);
        Assert.Contains("0xC0000005", e.Reason);
        Assert.Contains("Zugriffsverletzung", e.Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(-1)]
    public void NonZeroExitCode_IsCrash(int code) =>
        Assert.Equal(GameExitKind.Crash, GameExitClassifier.Classify(code, null).Kind);

    [Fact]
    public void CrashReporter_MakesEvenExitCodeZeroACrash()
    {
        var e = GameExitClassifier.Classify(0, "NanosWorldCrashHelper.exe");
        Assert.Equal(GameExitKind.Crash, e.Kind);
        Assert.Contains("NanosWorldCrashHelper.exe", e.Reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(259)] // STILL_ACTIVE
    public void UnreadableExitCode_IsUnknown(int? code) =>
        Assert.Equal(GameExitKind.Unknown, GameExitClassifier.Classify(code, null).Kind);

    [Fact]
    public void CrashReporterPolicy_IgnoresCompanionsAndOlderProcesses()
    {
        var baseline = new HashSet<(int, long)> { (50, 1_500) };
        var atExit = new[]
        {
            new CrashReporterProcess(40, 500, "crashpad_handler"),        // older than the game → unrelated
            new CrashReporterProcess(50, 1_500, "NanosWorldCrashHelper"), // companion already running while healthy
        };
        Assert.Null(CrashReporterPolicy.FindNewReporter(atExit, 1_000, baseline));

        var withNew = atExit.Append(new CrashReporterProcess(60, 9_000, "NanosWorldCrashHelper"));
        Assert.Equal("NanosWorldCrashHelper.exe", CrashReporterPolicy.FindNewReporter(withNew, 1_000, baseline));
    }
}

public class GameWindowPolicyTests
{
    [Fact]
    public void UnrealWindow_IsEligibleImmediately() =>
        Assert.True(GameWindowPolicy.IsEligible(new GameWindowInfo(new IntPtr(1), "UnrealWindow"), TimeSpan.Zero));

    [Fact]
    public void SplashOrNoWindow_IsNeverEligible()
    {
        Assert.False(GameWindowPolicy.IsEligible(null, TimeSpan.FromHours(1)));
        Assert.False(GameWindowPolicy.IsEligible(new GameWindowInfo(new IntPtr(1), "SplashScreenClass"), TimeSpan.FromHours(1)));
        Assert.False(GameWindowPolicy.IsEligible(new GameWindowInfo(IntPtr.Zero, "UnrealWindow"), TimeSpan.Zero));
    }

    [Fact]
    public void OtherWindowClass_OnlyAfterGrace()
    {
        var w = new GameWindowInfo(new IntPtr(1), "SomeOtherClass");
        Assert.False(GameWindowPolicy.IsEligible(w, TimeSpan.FromSeconds(10)));
        Assert.True(GameWindowPolicy.IsEligible(w, GameWindowPolicy.FallbackGrace));
    }
}

public class SteamLibraryLocatorTests
{
    [Fact]
    public void ParsesLibraryFoldersVdf()
    {
        const string vdf = "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\"\n\t}\n" +
                           "\t\"1\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\SteamLibrary\"\n\t\t\"label\"\t\t\"\"\n\t}\n}";
        var libs = SteamLibraryLocator.ParseLibraryFolders(vdf);
        Assert.Equal(new[] { @"C:\Program Files (x86)\Steam", @"D:\SteamLibrary" }, libs);
        Assert.Empty(SteamLibraryLocator.ParseLibraryFolders(null));
        Assert.Empty(SteamLibraryLocator.ParseLibraryFolders("garbage {"));
    }

    [Fact]
    public void FindsInstallsInLibraries_AnyFolderName()
    {
        using var inst = new FakeInstall(folder: "irgendein Ordner");
        var roots = SteamLibraryLocator.FindInstallsInLibraries(new[] { inst.Library, @"Z:\does\not\exist" }, null);
        Assert.Equal(new[] { inst.Root }, roots);
    }
}

/// <summary>Scriptable OS probe: processes, windows and exits are simulated.</summary>
internal sealed class FakeProbe : IGameProcessProbe
{
    public sealed class Proc
    {
        public int Pid;
        public long Start;
        public string Name = "NanosWorld-Win64-Shipping";
        public string? Path;
        public GameFileMetadata? Metadata;
        public GameWindowInfo? Window;
        public FakeWatch? Watch;
        /// <summary>Start time reported on the second query (simulates pid recycling during validation).</summary>
        public long? StartAfterFirstQuery;
        public int StartQueries;
    }

    public readonly List<Proc> Procs = new();
    public readonly List<CrashReporterProcess> Reporters = new();
    public bool ExitWatchAvailable = true;

    public Proc Add(int pid, long start, string? path, GameFileMetadata? md = null)
    {
        var p = new Proc { Pid = pid, Start = start, Path = path, Metadata = md };
        Procs.Add(p);
        return p;
    }

    public IReadOnlyList<int> FindProcessIds(string processName) =>
        Procs.Where(p => string.Equals(p.Name, processName, StringComparison.OrdinalIgnoreCase)).Select(p => p.Pid).ToList();

    public long GetStartTime(int pid)
    {
        var p = Procs.FirstOrDefault(x => x.Pid == pid);
        if (p is null) return 0;
        p.StartQueries++;
        if (p.StartAfterFirstQuery is long s && p.StartQueries > 1) return s;
        return p.Start;
    }

    public string? GetImagePath(int pid) => Procs.FirstOrDefault(x => x.Pid == pid)?.Path;
    public GameFileMetadata? ReadMetadata(string imagePath) => Procs.FirstOrDefault(x => x.Path == imagePath)?.Metadata;
    public GameWindowInfo? FindGameWindow(int pid) => Procs.FirstOrDefault(x => x.Pid == pid)?.Window;

    public IGameExitWatch? OpenExitWatch(int pid)
    {
        if (!ExitWatchAvailable) return null;
        var p = Procs.FirstOrDefault(x => x.Pid == pid);
        if (p is null) return null;
        p.Watch = new FakeWatch();
        return p.Watch;
    }

    public IReadOnlyList<CrashReporterProcess> FindCrashReporters() => Reporters.ToList();
    public double? SampleRenderActivity(int pid, TimeSpan interval) => null;
    public IReadOnlyList<string> FindKnownInstalls(string? expectedExeName) => Array.Empty<string>();

    /// <summary>Simulates the process ending with <paramref name="code"/> (signals the watch, removes the process).</summary>
    public void Exit(Proc p, int? code)
    {
        Procs.Remove(p);
        p.Watch?.Signal(code);
    }

    internal sealed class FakeWatch : IGameExitWatch
    {
        private readonly ManualResetEvent _ev = new(false);
        private int? _code;
        public WaitHandle Handle => _ev;
        public bool HasExited => _ev.WaitOne(0);
        public int? TryGetExitCode() => HasExited ? _code : null;
        public void Signal(int? code) { _code = code; _ev.Set(); }
        public void Dispose() { /* the ManualResetEvent may still be waited on by the thread pool in tests */ }
    }
}

public class GameDetectorPipelineTests
{
    private static readonly GameFileMetadata RealMd = new("nanos world", "NanosWorld", "NanosWorld-Win64-Shipping.exe",
        "Go Horse Studios", "nanos world", "++UE5+Release-5.7-CL-51494982", null);

    private sealed class Recorder
    {
        public readonly List<GameProcessInfo> Started = new(), Stage = new(), Exited = new();
        public readonly SemaphoreSlim ExitSignal = new(0);

        public Recorder(GameDetector d)
        {
            d.GameStarted += g => { lock (this) Started.Add(g); };
            d.GameStageChanged += g => { lock (this) Stage.Add(g); };
            d.GameExited += g => { lock (this) Exited.Add(g); ExitSignal.Release(); };
        }
    }

    private static (GameDetector, FakeProbe, Recorder, Func<DateTime> , Action<TimeSpan>) Create()
    {
        var probe = new FakeProbe();
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var det = new GameDetector(new BoosterConfig(), probe, () => now);
        return (det, probe, new Recorder(det), () => now, ts => now += ts);
    }

    [Fact]
    public void LoadingGame_IsStarting_ThenRunningWhenUnrealWindowAppears()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            var p = probe.Add(1234, 1000, inst.GameExe, RealMd);
            det.PollNow();
            var started = Assert.Single(rec.Started);
            Assert.Equal(GameDetectionStage.Starting, started.Stage);
            Assert.False(started.IsReadyForBoost);
            Assert.True(started.IsPathValidated);
            Assert.Equal(inst.Root, started.InstallRoot);
            Assert.Equal("++UE5+Release-5.7-CL-51494982", started.ProductVersion);
            Assert.Equal(GameDetectionStage.Starting, det.Stage);

            p.Window = new GameWindowInfo(new IntPtr(42), "SplashScreenClass");
            det.PollNow();
            Assert.Empty(rec.Stage);

            p.Window = new GameWindowInfo(new IntPtr(43), "UnrealWindow");
            det.PollNow();
            var running = Assert.Single(rec.Stage);
            Assert.Equal(GameDetectionStage.Running, running.Stage);
            Assert.Equal(new IntPtr(43), running.WindowHandle);
            Assert.True(det.Current!.IsReadyForBoost);

            // Minimised / occluded / window gone: stays Running, no further events.
            p.Window = null;
            det.PollNow();
            Assert.Equal(GameDetectionStage.Running, det.Stage);
            Assert.Single(rec.Started);
            Assert.Single(rec.Stage);
            Assert.Empty(rec.Exited);
        }
    }

    [Fact]
    public void WindowAlreadyPresent_StartsAsRunning()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            probe.Add(10, 5, inst.GameExe, RealMd).Window = new GameWindowInfo(new IntPtr(7), "UnrealWindow");
            det.PollNow();
            Assert.Equal(GameDetectionStage.Running, Assert.Single(rec.Started).Stage);
            Assert.Empty(rec.Stage);
        }
    }

    [Fact]
    public void NonUnrealWindow_AcceptedOnlyAfterGrace()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, advance) = Create();
        using (det)
        {
            probe.Add(10, 5, inst.GameExe, RealMd).Window = new GameWindowInfo(new IntPtr(7), "OtherClass");
            det.PollNow();
            det.PollNow();
            Assert.Empty(rec.Stage);
            advance(GameWindowPolicy.FallbackGrace);
            det.PollNow();
            Assert.Equal("OtherClass", Assert.Single(rec.Stage).WindowClass);
        }
    }

    [Fact]
    public void LookAlikesAndInvalidCandidates_AreNeverReported()
    {
        using var inst = new FakeInstall();
        using var outside = new TempDir();
        string loose = outside.File(GameInstallValidator.DefaultExeName);
        File.WriteAllText(loose, "x");
        var launcherMd = new GameFileMetadata("BootstrapPackagedGame", "UnrealEngine", "BootstrapPackagedGame-Win64-Shipping.exe", null, null, null, null);

        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            probe.Add(20, 1, loose, RealMd);                    // wrong layout
            probe.Add(21, 2, null, RealMd);                     // path not readable
            probe.Add(22, 3, inst.GameExe, launcherMd);         // renamed launcher in the right place
            probe.Add(23, 0, inst.GameExe, RealMd);             // start time unreadable
            det.PollNow();
            det.PollNow();   // rejected instances are remembered (logged once), not re-validated
            Assert.Empty(rec.Started);
            Assert.Null(det.Current);
            Assert.Equal(GameDetectionStage.Searching, det.Stage);
        }
    }

    [Fact]
    public void PidRecycledDuringValidation_IsRejected_TheNewProcessIsValidatedOnItsOwn()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            var p = probe.Add(24, 4, inst.GameExe, RealMd);
            p.StartAfterFirstQuery = 99;   // identity changes between enumeration and the end of validation
            det.PollNow();
            Assert.Empty(rec.Started);

            det.PollNow();                 // the pid now denotes the new process (start 99) – a separate instance
            Assert.Equal(99, Assert.Single(rec.Started).StartTime);
        }
    }

    [Fact]
    public void Evaluate_ReportsGermanReasons()
    {
        using var inst = new FakeInstall();
        var (det, probe, _, _, _) = Create();
        using (det)
        {
            probe.Add(30, 1, Path.Combine(inst.Root, "NanosWorld.exe"));
            Assert.Null(det.Evaluate(30, 1, "NanosWorld-Win64-Shipping", out string reason));
            Assert.Contains("Launcher", reason);
        }
    }

    [Fact]
    public async Task NormalExit_ThenRestartWithSamePid_IsNewGame()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            var p = probe.Add(1234, 1000, inst.GameExe, RealMd);
            p.Window = new GameWindowInfo(new IntPtr(1), "UnrealWindow");
            det.PollNow();
            Assert.Single(rec.Started);

            probe.Exit(p, 0);
            Assert.True(await rec.ExitSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            var exited = Assert.Single(rec.Exited);
            Assert.Equal(GameExitKind.Normal, exited.Exit!.Kind);
            Assert.Equal(0, exited.Exit.ExitCode);
            Assert.Null(det.Current);

            // Same pid, new creation time → a new game instance (pid reuse is never the old game).
            var p2 = probe.Add(1234, 2000, inst.GameExe, RealMd);
            p2.Window = new GameWindowInfo(new IntPtr(2), "UnrealWindow");
            det.PollNow();
            Assert.Equal(2, rec.Started.Count);
            Assert.Equal(2000, rec.Started[1].StartTime);
        }
    }

    [Fact]
    public async Task ExitedInstanceStillEnumerated_IsNotRedetected()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            var p = probe.Add(77, 500, inst.GameExe, RealMd);
            det.PollNow();
            p.Watch!.Signal(0);   // exited, but still listed (another process holds a handle)
            Assert.True(await rec.ExitSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            det.PollNow();
            Assert.Single(rec.Started);
        }
    }

    [Fact]
    public async Task CrashExitCode_IsReportedAsCrash()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            var p = probe.Add(5, 100, inst.GameExe, RealMd);
            det.PollNow();
            probe.Exit(p, unchecked((int)0xC0000005));
            Assert.True(await rec.ExitSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            var e = Assert.Single(rec.Exited).Exit!;
            Assert.True(e.IsCrash);
            Assert.Contains("Zugriffsverletzung", e.Reason);
        }
    }

    [Fact]
    public async Task CrashHelperAppearing_IsCrash_ButCompanionIsNot()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            probe.Reporters.Add(new CrashReporterProcess(900, 150, "NanosWorldCrashHelper")); // companion, already running
            var p = probe.Add(5, 100, inst.GameExe, RealMd);
            p.Window = new GameWindowInfo(new IntPtr(1), "UnrealWindow");
            det.PollNow();
            probe.Exit(p, 0);
            Assert.True(await rec.ExitSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(GameExitKind.Normal, rec.Exited[0].Exit!.Kind);

            var p2 = probe.Add(6, 300, inst.GameExe, RealMd);
            p2.Window = new GameWindowInfo(new IntPtr(2), "UnrealWindow");
            det.PollNow();
            probe.Reporters.Add(new CrashReporterProcess(901, 400, "NanosWorldCrashHelper")); // appears at the crash
            probe.Exit(p2, 0);
            Assert.True(await rec.ExitSignal.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(GameExitKind.Crash, rec.Exited[1].Exit!.Kind);
        }
    }

    [Fact]
    public void WithoutExitHandle_FallsBackToIdentityCheck_ExitCodeUnknown()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            probe.ExitWatchAvailable = false;
            var p = probe.Add(5, 100, inst.GameExe, RealMd);
            det.PollNow();
            Assert.Single(rec.Started);
            det.PollNow();
            Assert.Empty(rec.Exited);
            probe.Procs.Remove(p);
            det.PollNow();
            Assert.Equal(GameExitKind.Unknown, Assert.Single(rec.Exited).Exit!.Kind);
        }
    }

    [Fact]
    public void NewestValidInstanceWins()
    {
        using var inst = new FakeInstall();
        var (det, probe, rec, _, _) = Create();
        using (det)
        {
            probe.Add(5, 100, inst.GameExe, RealMd);
            probe.Add(6, 200, inst.GameExe, RealMd);
            det.PollNow();
            Assert.Equal(6, Assert.Single(rec.Started).Pid);
        }
    }

    [Fact]
    public void SetIdle_AndDisposedDetector_NeverThrow()
    {
        var (det, _, _, _, _) = Create();
        det.SetIdle(true);
        Assert.True(det.IsIdle);
        det.SetIdle(false);
        det.Dispose();
        det.SetIdle(true);
        det.Start();
        det.PollNow();
        Assert.Null(det.Current);
    }

    [Fact]
    public void LegacyGameProcessInfo_DefaultsToRunning()
    {
        var g = new GameProcessInfo(1, "NanosWorld-Win64-Shipping", null, 1);
        Assert.True(g.IsReadyForBoost);
        Assert.Null(g.Exit);
    }
}
