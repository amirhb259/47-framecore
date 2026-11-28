namespace ZenkaiBooster.Tests;

/// <summary>Unique, self-deleting temp directory per test.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "47zb-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (IOException) { /* a file may still be held by AV/indexer – leftovers in %TEMP% are harmless */ }
        catch (UnauthorizedAccessException) { }
    }
}

public static class RepoPaths
{
    /// <summary>Repository root (directory containing ZenkaiBooster.sln), found by walking up from the test output.</summary>
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ZenkaiBooster.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository-Wurzel (ZenkaiBooster.sln) nicht gefunden.");
    }
}
