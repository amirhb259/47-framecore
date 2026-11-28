using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Engine;

// =====================================================================================
//  Pure validation building blocks of the game detector. Everything here is free of process
//  handles and unit-tested with temp-directory fixtures; nothing throws.
// =====================================================================================

/// <summary>Result of the install-layout check of one image path.</summary>
internal sealed record GameLayoutResult(bool IsValid, string? NormalizedPath, string? InstallRoot, string Reason);

/// <summary>
/// Hard check of the Unreal install layout:
/// <c>&lt;root&gt;\NanosWorld\Binaries\Win64\&lt;exe&gt;</c> with <c>&lt;root&gt;\Engine</c> present and either the launcher
/// stub <c>&lt;root&gt;\NanosWorld.exe</c> or <c>&lt;root&gt;\NanosWorld\Content</c>. Any root works (Steam library on any
/// drive, non-Steam copy) – no path is hard-coded.
/// </summary>
internal static class GameInstallValidator
{
    public const string DefaultExeName = "NanosWorld-Win64-Shipping.exe";
    public const string ProjectFolder = "NanosWorld";
    public const string LauncherStub = "NanosWorld.exe";

    /// <summary>Files that share the "NanosWorld" prefix or live next to the game but are never the game client.</summary>
    private static readonly (string File, string Reason)[] LookAlikes =
    {
        ("NanosWorld.exe", "Launcher-Stub (BootstrapPackagedGame) – startet nur das eigentliche Spiel"),
        ("NanosWorldServer.exe", "dedizierter Server, nicht der Spiel-Client"),
        ("NanosWorldCrashHelper.exe", "Absturz-Hilfsprogramm des Spiels"),
        ("NanosWorldWebUIHelper.exe", "Web-UI-Hilfsprozess (CEF) des Spiels"),
        ("crashpad_handler.exe", "Absturzmelder (Crashpad)"),
        ("CrashReportClient.exe", "Unreal-Absturzmelder"),
        ("steam.exe", "Steam-Client"),
        ("steamwebhelper.exe", "Steam-Hilfsprozess"),
    };

    /// <summary>"NanosWorld-Win64-Shipping" or "...exe" → "NanosWorld-Win64-Shipping.exe".</summary>
    public static string NormalizeExeName(string? configured)
    {
        string n = (configured ?? "").Trim();
        if (n.Length == 0) return DefaultExeName;
        return BoosterConfig.StripExe(n) + ".exe";
    }

    /// <summary>German reason when <paramref name="fileName"/> is a known look-alike, otherwise null.</summary>
    public static string? DescribeLookAlike(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        foreach (var (file, reason) in LookAlikes)
            if (string.Equals(file, fileName, StringComparison.OrdinalIgnoreCase)) return reason;
        return null;
    }

    /// <summary>
    /// Converts a QueryFullProcessImageName result into a normal full path (strips <c>\\?\</c> / <c>\\?\UNC\</c>).
    /// Null when the path is not fully qualified or malformed.
    /// </summary>
    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string p = path.Trim();
            if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
            else if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
            if (!Path.IsPathFullyQualified(p)) return null;
            return Path.GetFullPath(p);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static GameLayoutResult ValidateLayout(string? imagePath, string? expectedExeName)
    {
        try
        {
            string expected = NormalizeExeName(expectedExeName);
            if (string.IsNullOrWhiteSpace(imagePath))
                return Fail(null, "vollständiger Programmpfad nicht lesbar");

            string? path = NormalizePath(imagePath);
            if (path is null) return Fail(null, $"Programmpfad '{imagePath}' ist kein vollständiger Pfad");

            string fileName = Path.GetFileName(path);
            if (!string.Equals(fileName, expected, StringComparison.OrdinalIgnoreCase))
            {
                string? lookAlike = DescribeLookAlike(fileName);
                return Fail(path, lookAlike != null
                    ? $"{fileName}: {lookAlike}"
                    : $"Dateiname '{fileName}' entspricht nicht '{expected}' (umbenannte oder fremde Datei)");
            }

            // <root>\NanosWorld\Binaries\Win64\<exe>
            var win64 = Directory.GetParent(path);
            var binaries = win64?.Parent;
            var project = binaries?.Parent;
            var root = project?.Parent;
            if (win64 is null || binaries is null || project is null || root is null ||
                !win64.Name.Equals("Win64", StringComparison.OrdinalIgnoreCase) ||
                !binaries.Name.Equals("Binaries", StringComparison.OrdinalIgnoreCase) ||
                !project.Name.Equals(ProjectFolder, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(path, $"kein Unreal-Installationslayout (erwartet: <Installationsordner>\\{ProjectFolder}\\Binaries\\Win64\\{expected})");
            }

            if (!File.Exists(path)) return Fail(path, "Programmdatei existiert nicht (mehr) am gemeldeten Pfad");

            string rootPath = root.FullName;
            if (!Directory.Exists(Path.Combine(rootPath, "Engine")))
                return Fail(path, $"Ordner 'Engine' fehlt im Installationsordner {rootPath}");

            bool hasStub = File.Exists(Path.Combine(rootPath, LauncherStub));
            bool hasContent = Directory.Exists(Path.Combine(project.FullName, "Content"));
            if (!hasStub && !hasContent)
                return Fail(path, $"weder '{LauncherStub}' noch '{ProjectFolder}\\Content' im Installationsordner {rootPath}");

            return new GameLayoutResult(true, path, rootPath, hasStub
                ? "Unreal-Layout gültig (Engine, Launcher-Stub)"
                : "Unreal-Layout gültig (Engine, Content)");
        }
        catch (Exception ex)
        {
            return Fail(null, "Pfadprüfung fehlgeschlagen: " + ex.Message);
        }

        static GameLayoutResult Fail(string? path, string reason) => new(false, path, null, reason);
    }
}

// ------------------------------------------------------------------ version resource (soft signal)
internal enum GameMetadataVerdict { Confirmed, Unknown, Contradicting }

/// <summary>Relevant fields of an exe's version resource.</summary>
internal sealed record GameFileMetadata(
    string? ProductName,
    string? InternalName,
    string? OriginalFilename,
    string? CompanyName,
    string? FileDescription,
    string? ProductVersion,
    string? FileVersion)
{
    /// <summary>FileVersionInfo of <paramref name="path"/>, null when unreadable. Never throws.</summary>
    public static GameFileMetadata? TryRead(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return new GameFileMetadata(Clean(v.ProductName), Clean(v.InternalName), Clean(v.OriginalFilename),
                Clean(v.CompanyName), Clean(v.FileDescription), Clean(v.ProductVersion), Clean(v.FileVersion));
        }
        catch (Exception)
        {
            return null;
        }

        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public string Describe() =>
        $"Produkt='{ProductName}', InternalName='{InternalName}', OriginalFilename='{OriginalFilename}', " +
        $"Firma='{CompanyName}', Version='{ProductVersion}'";
}

/// <summary>
/// Evaluates the version resource. The real client (UE 5.7 build) carries ProductName "nanos world", InternalName
/// "NanosWorld", OriginalFilename "NanosWorld-Win64-Shipping.exe". A missing resource is only a soft signal
/// (<see cref="GameMetadataVerdict.Unknown"/>); a resource that names a DIFFERENT program (renamed launcher, crash
/// handler, …) contradicts the file name and rejects the candidate.
/// </summary>
internal static class GameMetadataCheck
{
    public static (GameMetadataVerdict Verdict, string Note) Evaluate(GameFileMetadata? md, string? expectedExeName)
    {
        string expected = GameInstallValidator.NormalizeExeName(expectedExeName);
        if (md is null || (md.ProductName is null && md.InternalName is null && md.OriginalFilename is null))
            return (GameMetadataVerdict.Unknown, "keine Versionsinformationen in der Programmdatei");

        if (md.OriginalFilename is not null &&
            !string.Equals(md.OriginalFilename, expected, StringComparison.OrdinalIgnoreCase))
        {
            return (GameMetadataVerdict.Contradicting,
                $"Versionsinformationen gehören zu '{md.OriginalFilename}' (Produkt '{md.ProductName}') – umbenannte Datei");
        }

        bool nanosRef = ReferencesNanosWorld(md.ProductName) ||
                        string.Equals(md.InternalName, GameInstallValidator.ProjectFolder, StringComparison.OrdinalIgnoreCase);
        if (nanosRef)
            return (GameMetadataVerdict.Confirmed, $"bestätigt ({md.ProductName ?? md.InternalName})");

        if (md.ProductName is not null && md.InternalName is not null)
            return (GameMetadataVerdict.Contradicting,
                $"Versionsinformationen nennen '{md.ProductName}' / '{md.InternalName}' statt nanos world");

        return (GameMetadataVerdict.Unknown, "Versionsinformationen unvollständig");
    }

    private static bool ReferencesNanosWorld(string? s) =>
        s is not null && s.Replace(" ", "", StringComparison.Ordinal).Contains("nanosworld", StringComparison.OrdinalIgnoreCase);
}

// ------------------------------------------------------------------ window
/// <summary>A visible, unowned top-level window of the game process.</summary>
internal readonly record struct GameWindowInfo(IntPtr Handle, string ClassName)
{
    public bool IsUnrealWindow => string.Equals(ClassName, GameWindowPolicy.UnrealWindowClass, StringComparison.Ordinal);
    public bool IsSplash => string.Equals(ClassName, GameWindowPolicy.SplashWindowClass, StringComparison.Ordinal);
}

/// <summary>
/// When a validated process counts as "running" (eligible for a boost). Unreal Engine registers its game/editor window
/// class as "UnrealWindow" and the loading splash as "SplashScreenClass" (both strings are present in the shipping exe).
/// A different visible window is accepted only after <see cref="FallbackGrace"/>, so a future engine change cannot
/// block the boost forever. Once Running, the stage is sticky: minimising, Alt-Tab or occlusion never end it.
/// </summary>
internal static class GameWindowPolicy
{
    public const string UnrealWindowClass = "UnrealWindow";
    public const string SplashWindowClass = "SplashScreenClass";
    public static readonly TimeSpan FallbackGrace = TimeSpan.FromSeconds(90);

    public static bool IsEligible(GameWindowInfo? window, TimeSpan sinceDetected)
    {
        if (window is not { } w || w.Handle == IntPtr.Zero) return false;
        if (w.IsUnrealWindow) return true;
        return !w.IsSplash && sinceDetected >= FallbackGrace;
    }
}

// ------------------------------------------------------------------ exit classification
internal static class GameExitClassifier
{
    private const int StillActive = 259;

    /// <summary>
    /// Crash when a crash reporter appeared for this instance or the exit code is non-zero (NTSTATUS exception codes are
    /// named); Normal for exit code 0; Unknown when the exit code is unreadable.
    /// </summary>
    public static GameExitInfo Classify(int? exitCode, string? crashReporter)
    {
        if (!string.IsNullOrEmpty(crashReporter))
        {
            string code = exitCode is int c ? $", Exit-Code {FormatCode(c)}" : "";
            return new GameExitInfo(GameExitKind.Crash, exitCode, $"Absturzmelder '{crashReporter}' wurde gestartet{code}");
        }
        if (exitCode is not int ec || ec == StillActive)
            return new GameExitInfo(GameExitKind.Unknown, exitCode, "Exit-Code nicht lesbar");
        if (ec == 0)
            return new GameExitInfo(GameExitKind.Normal, 0, "regulär beendet (Exit-Code 0)");

        uint u = unchecked((uint)ec);
        if (u >= 0xC0000000)
        {
            string? name = DescribeNtStatus(u);
            return new GameExitInfo(GameExitKind.Crash, ec,
                name is null ? $"Ausnahme 0x{u:X8}" : $"Ausnahme 0x{u:X8} ({name})");
        }
        return new GameExitInfo(GameExitKind.Crash, ec, $"abnormal beendet (Exit-Code {FormatCode(ec)})");
    }

    public static string FormatCode(int code)
    {
        uint u = unchecked((uint)code);
        return u > 0xFFFF ? $"0x{u:X8}" : code.ToString(CultureInfo.InvariantCulture);
    }

    private static string? DescribeNtStatus(uint status) => status switch
    {
        0xC0000005 => "Zugriffsverletzung",
        0xC000001D => "ungültige Anweisung",
        0xC0000094 => "Division durch null",
        0xC00000FD => "Stapelüberlauf",
        0xC0000142 => "DLL-Initialisierung fehlgeschlagen",
        0xC0000374 => "Heap beschädigt",
        0xC0000409 => "Stapelpuffer-Überlauf / Fail-Fast",
        0xC000013A => "Abbruch per Strg+C",
        0xC0000017 => "kein Speicher verfügbar",
        _ => null
    };
}

// ------------------------------------------------------------------ crash reporters
internal readonly record struct CrashReporterProcess(int Pid, long StartTime, string Name);

/// <summary>
/// Crash reporters that may appear when the client crashes. The client ships NanosWorldCrashHelper.exe next to the game
/// and embeds Sentry/Crashpad; Unreal's CrashReportClient is included for completeness. A reporter is crash evidence only
/// when it was started after the game and was NOT already running while the game was healthy (validation or window
/// appearance) – a companion process launched with the game is therefore never mistaken for a crash.
/// </summary>
internal static class CrashReporterPolicy
{
    public static readonly string[] ProcessNames = { "NanosWorldCrashHelper", "crashpad_handler", "CrashReportClient" };

    public static string? FindNewReporter(IEnumerable<CrashReporterProcess> atExit, long gameStartTime,
        IReadOnlySet<(int Pid, long StartTime)> baseline)
    {
        foreach (var r in atExit)
        {
            if (r.StartTime == 0 || r.StartTime < gameStartTime) continue;
            if (baseline.Contains((r.Pid, r.StartTime))) continue;
            return r.Name + ".exe";
        }
        return null;
    }
}

// ------------------------------------------------------------------ Steam libraries (informational only)
/// <summary>
/// Lists nanos world installs in the Steam libraries (HKCU\Software\Valve\Steam\SteamPath + libraryfolders.vdf).
/// Purely informational for the log – detection never depends on it.
/// </summary>
internal static class SteamLibraryLocator
{
    private static readonly Regex PathEntry = new("\"path\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> ParseLibraryFolders(string? vdf)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(vdf)) return result;
        try
        {
            foreach (Match m in PathEntry.Matches(vdf))
            {
                string p = m.Groups[1].Value.Replace(@"\\", @"\", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal);
                if (p.Length > 0 && !result.Contains(p, StringComparer.OrdinalIgnoreCase)) result.Add(p);
            }
        }
        catch (Exception) { /* malformed – return what we have */ }
        return result;
    }

    /// <summary>Install roots under <c>&lt;library&gt;\steamapps\common\*</c> whose layout validates. Never throws.</summary>
    public static IReadOnlyList<string> FindKnownInstalls(string? expectedExeName)
    {
        var roots = new List<string>();
        try
        {
            string? steam = null;
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                steam = key?.GetValue("SteamPath") as string;
            if (string.IsNullOrWhiteSpace(steam)) return roots;
            steam = GameInstallValidator.NormalizePath(steam.Replace('/', '\\'));
            if (steam is null) return roots;

            var libraries = new List<string> { steam };
            string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (var lib in ParseLibraryFolders(File.ReadAllText(vdf)))
                    if (GameInstallValidator.NormalizePath(lib) is { } n && !libraries.Contains(n, StringComparer.OrdinalIgnoreCase))
                        libraries.Add(n);

            roots.AddRange(FindInstallsInLibraries(libraries, expectedExeName));
        }
        catch (Exception ex)
        {
            Log.Debug("GameDetector", "Steam-Bibliotheken nicht lesbar: " + ex.Message);
        }
        return roots;
    }

    public static IReadOnlyList<string> FindInstallsInLibraries(IEnumerable<string> libraries, string? expectedExeName)
    {
        var roots = new List<string>();
        string exe = GameInstallValidator.NormalizeExeName(expectedExeName);
        foreach (var lib in libraries)
        {
            try
            {
                string common = Path.Combine(lib, "steamapps", "common");
                if (!Directory.Exists(common)) continue;
                foreach (var dir in Directory.EnumerateDirectories(common))
                {
                    string candidate = Path.Combine(dir, GameInstallValidator.ProjectFolder, "Binaries", "Win64", exe);
                    var r = GameInstallValidator.ValidateLayout(candidate, exe);
                    if (r.IsValid && r.InstallRoot is { } root && !roots.Contains(root, StringComparer.OrdinalIgnoreCase))
                        roots.Add(root);
                }
            }
            catch (Exception ex)
            {
                Log.Debug("GameDetector", $"Steam-Bibliothek '{lib}' nicht lesbar: {ex.Message}");
            }
        }
        return roots;
    }
}
