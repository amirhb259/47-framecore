using System.IO;
using System.Globalization;
using System.Text.Json;

namespace ZenkaiBooster.Update;

/// <summary>Installer asset of a release as described by the signed manifest. <paramref name="Sha256"/> is lowercase hex.</summary>
public sealed record UpdateAsset(string Name, string Url, long Size, string Sha256);

/// <summary>
/// Signed update manifest (<c>update-manifest.json</c>, signature in <c>update-manifest.json.sig</c>).
/// JSON property names are camelCase exactly: <c>version, publishedAt, channel, installer{name,url,size,sha256},
/// changelog, minimumVersion</c>.
/// </summary>
public sealed record UpdateManifest(
    string Version,
    DateTimeOffset PublishedAt,
    string Channel,
    UpdateAsset Installer,
    string Changelog,
    string? MinimumVersion)
{
    /// <summary>Upper bound for the manifest file (a changelog section is a few KB).</summary>
    internal const int MaxManifestBytes = 256 * 1024;

    /// <summary>
    /// Parses and validates the manifest. Property names are matched case-sensitively; unknown properties are ignored.
    /// </summary>
    /// <exception cref="FormatException">Malformed JSON, missing/invalid field.</exception>
    public static UpdateManifest Parse(byte[] utf8Json)
    {
        if (utf8Json is null || utf8Json.Length == 0) throw new FormatException("Update-Manifest ist leer.");
        if (utf8Json.Length > MaxManifestBytes) throw new FormatException("Update-Manifest ist zu groß.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        }
        catch (JsonException ex)
        {
            throw new FormatException("Update-Manifest ist kein gültiges JSON: " + ex.Message, ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("Update-Manifest: Objekt erwartet.");

            string version = RequireString(root, "version");
            if (!SemVer.TryParse(version, out _)) throw new FormatException($"Update-Manifest: ungültige Version '{version}'.");

            string publishedText = RequireString(root, "publishedAt");
            if (!DateTimeOffset.TryParse(publishedText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var publishedAt))
                throw new FormatException($"Update-Manifest: ungültiges Datum '{publishedText}'.");

            string channel = RequireString(root, "channel");
            if (channel.Length is 0 or > 32) throw new FormatException("Update-Manifest: ungültiger Kanal.");

            if (!root.TryGetProperty("installer", out var inst) || inst.ValueKind != JsonValueKind.Object)
                throw new FormatException("Update-Manifest: Feld 'installer' fehlt.");

            string name = RequireString(inst, "name");
            if (name.Length > 128 || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"Update-Manifest: ungültiger Installer-Name '{name}'.");

            string url = RequireString(inst, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new FormatException("Update-Manifest: Installer-URL muss eine absolute https-Adresse sein.");

            if (!inst.TryGetProperty("size", out var sizeEl) || sizeEl.ValueKind != JsonValueKind.Number ||
                !sizeEl.TryGetInt64(out long size) || size <= 0 || size > 4L * 1024 * 1024 * 1024)
                throw new FormatException("Update-Manifest: ungültige Installer-Größe.");

            string sha = RequireString(inst, "sha256");
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
                throw new FormatException("Update-Manifest: ungültiger SHA-256-Wert.");
            sha = sha.ToLowerInvariant();

            string changelog = "";
            if (root.TryGetProperty("changelog", out var cl))
            {
                if (cl.ValueKind == JsonValueKind.String) changelog = cl.GetString() ?? "";
                else if (cl.ValueKind != JsonValueKind.Null) throw new FormatException("Update-Manifest: 'changelog' muss Text sein.");
            }

            string? minimum = null;
            if (root.TryGetProperty("minimumVersion", out var mv) && mv.ValueKind != JsonValueKind.Null)
            {
                if (mv.ValueKind != JsonValueKind.String) throw new FormatException("Update-Manifest: 'minimumVersion' muss Text sein.");
                minimum = mv.GetString();
                if (string.IsNullOrWhiteSpace(minimum)) minimum = null;
                else if (!SemVer.TryParse(minimum, out _))
                    throw new FormatException($"Update-Manifest: ungültige Mindestversion '{minimum}'.");
            }

            return new UpdateManifest(version, publishedAt, channel, new UpdateAsset(name, url, size, sha), changelog, minimum);
        }
    }

    private static string RequireString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            throw new FormatException($"Update-Manifest: Feld '{name}' fehlt oder ist kein Text.");
        string? s = el.GetString();
        if (string.IsNullOrWhiteSpace(s)) throw new FormatException($"Update-Manifest: Feld '{name}' ist leer.");
        return s.Trim();
    }
}

/// <summary>A verified, newer release.</summary>
public sealed record UpdateInfo(UpdateManifest Manifest, string TagName, string ReleaseUrl);

/// <summary>Download progress. <paramref name="BytesPerSecond"/> is a moving average over the last seconds.</summary>
public sealed record DownloadProgress(long BytesReceived, long TotalBytes, double BytesPerSecond, TimeSpan? Eta);

public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Verifying, ReadyToInstall, Installing, Failed }

/// <summary>How the running copy was installed (decides whether and how it can update itself).</summary>
public enum InstallKind
{
    /// <summary>Not registered by the installer (portable zip, build output) – updates are installed manually.</summary>
    Portable,
    /// <summary>Installed for the current user only (Inno Setup /CURRENTUSER) – no administrator rights needed.</summary>
    PerUser,
    /// <summary>Installed for all users (Program Files) – the installer needs administrator rights.</summary>
    PerMachine
}

/// <summary>Update failure with a German, user-presentable message.</summary>
public class UpdateException : Exception
{
    public UpdateException(string message, Exception? inner = null, bool isTransient = false) : base(message, inner)
    {
        IsTransient = isTransient;
    }

    /// <summary>Network/server/rate-limit problems that resolve by themselves – automatic checks stay quiet about them.</summary>
    public bool IsTransient { get; }
}

/// <summary>Signature, size or hash verification failed. The offending file has already been deleted.</summary>
public sealed class UpdateVerificationException : UpdateException
{
    public UpdateVerificationException(string message, Exception? inner = null) : base(message, inner) { }
}
