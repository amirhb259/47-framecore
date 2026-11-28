using ZenkaiBooster.Engine;

namespace ZenkaiBooster.Tests;

/// <summary>
/// File-level checks against a real nanos world install on this machine (found through the Steam libraries – no folder
/// is hard-coded). Does not launch anything. On machines without the game these tests are reported as skipped, never as passed.
/// </summary>
public class GameDetectionRealInstallTests
{
    private static string? FindRealRoot() =>
        SteamLibraryLocator.FindKnownInstalls(GameInstallValidator.DefaultExeName).FirstOrDefault();

    [SkippableFact]
    public void RealGameExe_PassesLayoutAndMetadata()
    {
        string? root = FindRealRoot();
        Skip.If(root is null, "nanos world ist auf diesem Rechner nicht installiert – Prüfung gegen die echte Installation nicht möglich.");

        string exe = Path.Combine(root, "NanosWorld", "Binaries", "Win64", GameInstallValidator.DefaultExeName);
        var layout = GameInstallValidator.ValidateLayout(exe, "NanosWorld-Win64-Shipping");
        Assert.True(layout.IsValid, layout.Reason);
        Assert.Equal(root, layout.InstallRoot, ignoreCase: true);

        var md = GameFileMetadata.TryRead(exe);
        Assert.NotNull(md);
        var (verdict, note) = GameMetadataCheck.Evaluate(md, null);
        Assert.True(verdict == GameMetadataVerdict.Confirmed, note + " – " + md!.Describe());
    }

    [SkippableFact]
    public void RealLookAlikes_AreRejected()
    {
        string? root = FindRealRoot();
        Skip.If(root is null, "nanos world ist auf diesem Rechner nicht installiert – Prüfung gegen die echte Installation nicht möglich.");

        string win64 = Path.Combine(root, "NanosWorld", "Binaries", "Win64");
        var candidates = new[]
        {
            Path.Combine(root, "NanosWorld.exe"),
            Path.Combine(root, "Server", "NanosWorldServer.exe"),
            Path.Combine(win64, "NanosWorldCrashHelper.exe"),
            Path.Combine(win64, "NanosWorldWebUIHelper.exe"),
        };
        foreach (var file in candidates.Where(File.Exists))
        {
            var r = GameInstallValidator.ValidateLayout(file, null);
            Assert.False(r.IsValid, file);
        }

        // The launcher stub's version resource names BootstrapPackagedGame: even renamed it would contradict.
        string stub = Path.Combine(root, "NanosWorld.exe");
        if (File.Exists(stub))
            Assert.Equal(GameMetadataVerdict.Contradicting, GameMetadataCheck.Evaluate(GameFileMetadata.TryRead(stub), null).Verdict);
    }
}
