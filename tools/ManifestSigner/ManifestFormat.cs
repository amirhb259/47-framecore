using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FrameCore.Tools.ManifestSigner;

/// <summary>Installer entry of the update manifest. <see cref="Sha256"/> is lowercase hex.</summary>
public sealed record ManifestInstaller(string Name, string Url, long Size, string Sha256);

/// <summary>
/// The update manifest exactly as consumed by the app (<c>FrameCore.Update.UpdateManifest.Parse</c>):
/// camelCase properties <c>version, publishedAt, channel, installer{name,url,size,sha256}, changelog, minimumVersion</c>.
/// </summary>
public sealed record ManifestDocument(
    string Version,
    DateTimeOffset PublishedAt,
    string Channel,
    ManifestInstaller Installer,
    string Changelog,
    string? MinimumVersion);

public static partial class ManifestFormat
{
    /// <summary>Hosts the app's updater accepts for installer downloads (see UpdateService).</summary>
    public static readonly IReadOnlyList<string> AllowedDownloadHosts = new[]
    {
        "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"
    };

    /// <summary>The only repository the app accepts releases from (AppInfo.GitHubOwner/GitHubRepo).</summary>
    public const string Repository = "amirhb259/47-framecore";

    /// <summary>Stable asset name of the installer (also the only installer name the app accepts).</summary>
    public const string InstallerAssetName = "47FrameCore-Setup-x64.exe";

    /// <summary>
    /// The exact installer URL the app accepts for <paramref name="version"/> (repository, tag <c>v&lt;version&gt;</c> and
    /// asset name are all fixed – see UpdatePolicy in the app).
    /// </summary>
    public static string ExpectedInstallerUrl(string version) =>
        $"https://github.com/{Repository}/releases/download/v{version}/{InstallerAssetName}";

    /// <summary>
    /// Transition form after the rebranding (2.5.1): clients up to 2.5.0 ("47 ZENKAI BOOSTER") only accept the old
    /// repository path and asset name. Releases carry the identical installer under both names and the manifest names the
    /// old one; the app (UpdatePolicy) accepts both pairs. GitHub redirects the old repository URL.
    /// </summary>
    public const string LegacyRepository = "amirhb259/47-zenkai-booster";
    public const string LegacyInstallerAssetName = "47ZenkaiBooster-Setup-x64.exe";

    public static string LegacyInstallerUrl(string version) =>
        $"https://github.com/{LegacyRepository}/releases/download/v{version}/{LegacyInstallerAssetName}";

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$")]
    private static partial Regex SemVerRegex();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex ChannelRegex();

    /// <summary>Strips a leading "v" and validates SemVer 2.0 (without build metadata). Throws <see cref="FormatException"/>.</summary>
    public static string NormalizeVersion(string version)
    {
        string v = (version ?? "").Trim();
        if (v.StartsWith('v') || v.StartsWith('V')) v = v[1..];
        if (!SemVerRegex().IsMatch(v))
            throw new FormatException($"Ungültige Version '{version}' (erwartet SemVer, z. B. 2.0.0 oder 2.1.0-beta.1).");
        return v;
    }

    /// <summary>
    /// Serialises the manifest to UTF-8 (no BOM), indented, LF line endings. The signature is computed over exactly these
    /// bytes, so the file must be uploaded unchanged.
    /// </summary>
    public static byte[] Serialize(ManifestDocument m)
    {
        Validate(m);
        using var ms = new MemoryStream();
        // Relaxed escaping keeps umlauts readable; the JSON is never embedded into HTML/JS by the app.
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("version", m.Version);
            w.WriteString("publishedAt", m.PublishedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            w.WriteString("channel", m.Channel);
            w.WriteStartObject("installer");
            w.WriteString("name", m.Installer.Name);
            w.WriteString("url", m.Installer.Url);
            w.WriteNumber("size", m.Installer.Size);
            w.WriteString("sha256", m.Installer.Sha256);
            w.WriteEndObject();
            w.WriteString("changelog", m.Changelog);
            if (m.MinimumVersion is null) w.WriteNull("minimumVersion");
            else w.WriteString("minimumVersion", m.MinimumVersion);
            w.WriteEndObject();
        }
        // Utf8JsonWriter uses Environment.NewLine for indentation on .NET 8; normalise to LF so the bytes are identical on every OS.
        string text = Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n") + "\n";
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
    }

    /// <summary>Strict parse + validation of a manifest file. Throws <see cref="FormatException"/> with a German message.</summary>
    public static ManifestDocument Parse(byte[] utf8Json)
    {
        ArgumentNullException.ThrowIfNull(utf8Json);
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
            throw new FormatException("Manifest enthält ein UTF-8-BOM – erwartet UTF-8 ohne BOM.");
        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("Manifest ist kein JSON-Objekt.");
            var inst = Required(root, "installer", JsonValueKind.Object);
            string? minimum = null;
            if (root.TryGetProperty("minimumVersion", out var mv))
            {
                if (mv.ValueKind == JsonValueKind.String) minimum = mv.GetString();
                else if (mv.ValueKind != JsonValueKind.Null) throw new FormatException("Feld 'minimumVersion' muss String oder null sein.");
            }
            var m = new ManifestDocument(
                Required(root, "version", JsonValueKind.String).GetString()!,
                DateTimeOffset.Parse(Required(root, "publishedAt", JsonValueKind.String).GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                Required(root, "channel", JsonValueKind.String).GetString()!,
                new ManifestInstaller(
                    Required(inst, "name", JsonValueKind.String).GetString()!,
                    Required(inst, "url", JsonValueKind.String).GetString()!,
                    Required(inst, "size", JsonValueKind.Number).GetInt64(),
                    Required(inst, "sha256", JsonValueKind.String).GetString()!),
                Required(root, "changelog", JsonValueKind.String).GetString()!,
                minimum);
            Validate(m);
            return m;
        }
        catch (JsonException ex) { throw new FormatException("Manifest ist kein gültiges JSON: " + ex.Message, ex); }
        catch (InvalidOperationException ex) { throw new FormatException("Manifest hat ein ungültiges Feldformat: " + ex.Message, ex); }
    }

    /// <summary>Validates all fields; throws <see cref="FormatException"/>.</summary>
    public static void Validate(ManifestDocument m)
    {
        if (NormalizeVersion(m.Version) != m.Version)
            throw new FormatException("Feld 'version' darf kein führendes 'v' enthalten.");
        if (m.MinimumVersion is not null && NormalizeVersion(m.MinimumVersion) != m.MinimumVersion)
            throw new FormatException("Feld 'minimumVersion' darf kein führendes 'v' enthalten.");
        if (!ChannelRegex().IsMatch(m.Channel))
            throw new FormatException($"Ungültiger Kanal '{m.Channel}'.");
        if (string.IsNullOrWhiteSpace(m.Installer.Name) || m.Installer.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new FormatException($"Ungültiger Installer-Dateiname '{m.Installer.Name}'.");
        if (m.Installer.Size <= 0)
            throw new FormatException("Installer-Größe muss > 0 sein.");
        if (!Sha256Regex().IsMatch(m.Installer.Sha256))
            throw new FormatException("sha256 muss 64 Hex-Zeichen in Kleinbuchstaben enthalten.");
        ValidateDownloadUrl(m.Installer.Url);
        bool legacy = string.Equals(m.Installer.Name, LegacyInstallerAssetName, StringComparison.Ordinal);
        if (!legacy && !string.Equals(m.Installer.Name, InstallerAssetName, StringComparison.Ordinal))
            throw new FormatException($"Installer muss '{InstallerAssetName}' heißen (ist '{m.Installer.Name}').");
        string expected = legacy ? LegacyInstallerUrl(m.Version) : ExpectedInstallerUrl(m.Version);
        if (!string.Equals(m.Installer.Url, expected, StringComparison.Ordinal))
            throw new FormatException($"Installer-URL muss exakt '{expected}' sein (ist '{m.Installer.Url}') – andere Adressen lehnt der Updater ab.");
        if (m.Changelog is null) throw new FormatException("Feld 'changelog' fehlt.");
    }

    /// <summary>The updater only downloads over HTTPS from GitHub release hosts – reject anything else at build time.</summary>
    public static void ValidateDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new FormatException($"Download-URL muss eine absolute https-URL sein: '{url}'.");
        if (!AllowedDownloadHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
            throw new FormatException($"Download-Host '{uri.Host}' wird vom Updater nicht akzeptiert (erlaubt: {string.Join(", ", AllowedDownloadHosts)}).");
    }

    private static JsonElement Required(JsonElement obj, string name, JsonValueKind kind)
    {
        if (!obj.TryGetProperty(name, out var e)) throw new FormatException($"Pflichtfeld '{name}' fehlt.");
        if (e.ValueKind != kind) throw new FormatException($"Feld '{name}' hat den Typ {e.ValueKind}, erwartet {kind}.");
        return e;
    }
}
