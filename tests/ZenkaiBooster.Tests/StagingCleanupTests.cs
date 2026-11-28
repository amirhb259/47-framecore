using System.IO;
using Xunit;
using ZenkaiBooster.Update;

namespace ZenkaiBooster.Tests;

public class StagingCleanupTests
{
    [Fact]
    public void CleanupCommand_IsFullyQualified_AndRunsFromSystemDir()
    {
        string sys = Environment.SystemDirectory;
        var psi = UpdateHelper.BuildStagingCleanupStartInfo(@"C:\Program Files\47 Zenkai\.update-staging\abc");
        Assert.Equal(Path.Combine(sys, "cmd.exe"), psi.FileName);
        Assert.Equal(sys, psi.WorkingDirectory);
        Assert.Equal("1", psi.Environment["NoDefaultCurrentDirectoryInExePath"]);
        Assert.StartsWith("/d /s /c \"\"" + Path.Combine(sys, "PING.EXE") + "\" -n 6 127.0.0.1 >nul & rmdir /s /q \"C:\\Program Files\\47 Zenkai\\.update-staging\\abc\" & rmdir \"C:\\Program Files\\47 Zenkai\\.update-staging\" 2>nul\"", psi.Arguments);
        Assert.DoesNotContain(" ping ", psi.Arguments);
        Assert.False(psi.UseShellExecute);
    }
}
