using System.Diagnostics;
using System.Reflection;

namespace FrameCore.LegacyLauncher;

/// <summary>
/// "47ZenkaiBooster.exe" → "47FrameCore.exe" with the same arguments. Older update helpers (≤ 2.5.0) start this name with
/// <c>--post-update &lt;old version&gt;</c> and treat an early exit without health marker as a failed update; in that case
/// the launcher stays until the new app wrote its marker in the old data folder (or exited). Every other start returns at
/// once. Exit codes: 0 ok, 2 = 47FrameCore.exe missing, 3 = start failed, otherwise the app's own exit code.
/// </summary>
internal static class Program
{
    private const string TargetExe = "47FrameCore.exe";
    private const string LegacyDataDirName = "47ZenkaiBooster";

    private static int Main(string[] args)
    {
        string dir = AppContext.BaseDirectory;
        string exe = Path.Combine(dir, TargetExe);
        if (!File.Exists(exe)) return 2;

        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = dir };
        foreach (string a in args) psi.ArgumentList.Add(a);

        Process? p;
        try { p = Process.Start(psi); }
        catch { return 3; }
        if (p is null) return 3;

        using (p)
        {
            if (!args.Contains("--post-update", StringComparer.OrdinalIgnoreCase)) return 0;

            string version = (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "")
                .Split('+')[0];
            string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                LegacyDataDirName, $"health-{version}.ok");
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromMinutes(10))
            {
                if (File.Exists(marker)) return 0;
                if (p.WaitForExit(250)) return File.Exists(marker) ? 0 : p.ExitCode;
            }
            return 0;
        }
    }
}
