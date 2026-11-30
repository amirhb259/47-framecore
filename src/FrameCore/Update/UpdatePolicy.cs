using System.IO;
using System.Text.Json;
using FrameCore.Core;

namespace FrameCore.Update;

/// <summary>
/// Downgrade, replay and freeze rules every signed manifest must pass before it is offered, downloaded or installed.
/// The signature proves a manifest came from the release key – these rules make sure an old (validly signed) manifest
/// cannot be replayed to push an older version or to point at a different file.
/// <list type="bullet">
/// <item>The version must be strictly newer than the installed version.</item>
/// <item>The installer URL must be exactly
///   <c>https://github.com/amirhb259/47-framecore/releases/download/v{version}/47FrameCore-Setup-x64.exe</c>
///   (repository, tag and asset name fixed) and the installer name must be the stable asset name.</item>
/// <item>The version must not be lower than the highest version ever seen in a verified manifest
///   (<see cref="VersionFloorStore"/>), so a stale "latest" response cannot pull the offer back down.</item>
/// </list>
/// All checks throw <see cref="UpdateVerificationException"/> with a German message.
/// </summary>
internal static class UpdatePolicy
{
    /// <summary>Stable asset name of the installer in every release.</summary>
    public const string InstallerAssetName = "47FrameCore-Setup-x64.exe";

    /// <summary>The only installer URL accepted for <paramref name="version"/> (SemVer without "v").</summary>
    public static string ExpectedInstallerUrl(string version) =>
        $"https://github.com/{AppInfo.GitHubOwner}/{AppInfo.GitHubRepo}/releases/download/v{version}/{InstallerAssetName}";

    /// <summary>
    /// Transition form after the rebranding: clients up to 2.5.0 only accept the old repository path and asset name, so
    /// releases also carry the identical installer under <see cref="LegacyIdentity.InstallerAssetName"/> and their signed
    /// manifest names it (GitHub redirects the old repository URL). Same owner, same tag – nothing else is accepted.
    /// </summary>
    public static string LegacyInstallerUrl(string version) =>
        $"https://github.com/{AppInfo.GitHubOwner}/{LegacyIdentity.GitHubRepo}/releases/download/v{version}/{LegacyIdentity.InstallerAssetName}";

    /// <summary>Runs every rule. <paramref name="highestSeen"/> may be null (nothing recorded yet).</summary>
    public static void EnsureAcceptable(UpdateManifest manifest, string installedVersion, string? highestSeen)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        EnsureStrictlyNewer(manifest.Version, installedVersion);
        EnsureExpectedInstaller(manifest);
        EnsureNotBelowHighestSeen(manifest.Version, highestSeen);
    }

    /// <summary>Only strictly newer versions are installed – never the same or an older one.</summary>
    public static void EnsureStrictlyNewer(string candidate, string installedVersion)
    {
        if (!SemVer.TryParse(candidate, out _))
            throw new UpdateVerificationException($"Ungültige Version '{candidate}' im Update-Manifest.");
        if (SemVer.Compare(candidate, installedVersion) <= 0)
            throw new UpdateVerificationException(
                $"Version {candidate} ist nicht neuer als die installierte Version {installedVersion} – Update abgelehnt.");
    }

    /// <summary>Exact repository, tag (= manifest version) and asset name; nothing else is downloaded.</summary>
    public static void EnsureExpectedInstaller(UpdateManifest manifest)
    {
        bool current = string.Equals(manifest.Installer.Name, InstallerAssetName, StringComparison.Ordinal);
        bool legacy = string.Equals(manifest.Installer.Name, LegacyIdentity.InstallerAssetName, StringComparison.Ordinal);
        if (!current && !legacy)
            throw new UpdateVerificationException(
                $"Das Update-Manifest nennt den Installer '{manifest.Installer.Name}' statt '{InstallerAssetName}' – Update abgelehnt.");
        // Name and URL must belong together: new name ↔ new repository path, old name ↔ old repository path.
        string expected = current ? ExpectedInstallerUrl(manifest.Version) : LegacyInstallerUrl(manifest.Version);
        if (!string.Equals(manifest.Installer.Url, expected, StringComparison.Ordinal))
            throw new UpdateVerificationException(
                $"Die Installer-Adresse im Update-Manifest gehört nicht zu Release v{manifest.Version} dieses Projekts – Update abgelehnt.");
    }

    /// <summary>Refuses anything lower than the highest version already seen in a verified manifest.</summary>
    public static void EnsureNotBelowHighestSeen(string candidate, string? highestSeen)
    {
        if (highestSeen is null || !SemVer.TryParse(highestSeen, out _)) return;
        if (SemVer.Compare(candidate, highestSeen) < 0)
            throw new UpdateVerificationException(
                $"GitHub bietet v{candidate} an, obwohl bereits die signierte Version v{highestSeen} gesehen wurde. " +
                "Ältere Versionen werden nicht angeboten (Schutz vor Downgrade/Replay).");
    }
}

/// <summary>
/// Persists the highest version seen in a verified manifest in <c>%LOCALAPPDATA%\47FrameCore\update-version-floor.json</c>.
/// Written like the other files in the data dir: folder chain pinned and temp file opened through <see cref="DataDirGuard"/>
/// (no junctions/hard links when the app runs elevated), then atomically replaced. The value only ever increases.
/// Unreadable or malformed files count as "nothing recorded" (the data dir is writable by the user anyway – this guards
/// against replayed network responses, not against local tampering).
/// </summary>
internal sealed class VersionFloorStore
{
    public const string FileName = "update-version-floor.json";
    private const string Src = "Update";
    private const int MaxFileBytes = 4 * 1024;
    private static readonly object Gate = new();

    private readonly string _dataDir;

    public VersionFloorStore(string dataDir) => _dataDir = dataDir;

    public string FilePath => Path.Combine(_dataDir, FileName);

    /// <summary>The recorded version, or null when nothing (valid) is recorded.</summary>
    public string? Read()
    {
        lock (Gate)
        {
            try
            {
                var fi = new FileInfo(FilePath);
                if (!fi.Exists) return null;
                if (fi.Length > MaxFileBytes)
                {
                    Log.Warn(Src, $"{FileName} ist unerwartet groß – ignoriert");
                    return null;
                }
                using var doc = JsonDocument.Parse(File.ReadAllBytes(FilePath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("highestVerifiedVersion", out var v) && v.ValueKind == JsonValueKind.String &&
                    v.GetString() is { } s && SemVer.TryParse(s, out _))
                    return s;
                Log.Warn(Src, $"{FileName} enthält keine gültige Version – ignoriert");
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn(Src, $"{FileName} nicht lesbar – ignoriert: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// Raises the recorded version to <paramref name="verifiedVersion"/> if it is higher. Returns true when the file holds
    /// at least that version afterwards. Never throws.
    /// </summary>
    public bool Raise(string verifiedVersion)
    {
        if (!SemVer.TryParse(verifiedVersion, out _)) return false;
        lock (Gate)
        {
            string? current = Read();
            if (current != null && SemVer.Compare(current, verifiedVersion) >= 0) return true;
            try
            {
                using var pin = DataDirGuard.Pin(_dataDir, _dataDir, log: true)
                    ?? throw new IOException("Datenordner hat die Sicherheitsprüfung nicht bestanden.");
                string tmp = FilePath + ".tmp";
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
                {
                    ["highestVerifiedVersion"] = verifiedVersion,
                    ["updatedUtc"] = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                }, new JsonSerializerOptions { WriteIndented = true });
                using (var fs = DataDirGuard.OpenWrite(pin, tmp, FileMode.Create, FileShare.None, writeThrough: true))
                    fs.Write(json);
                File.Move(tmp, FilePath, true);
                Log.Info(Src, $"Höchste geprüfte Version: v{verifiedVersion}" + (current != null ? $" (vorher v{current})" : ""));
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn(Src, $"{FileName} konnte nicht gespeichert werden: {ex.Message}");
                return false;
            }
        }
    }
}
