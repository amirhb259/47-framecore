using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using FrameCore.Core;

[assembly: InternalsVisibleTo("FrameCore.Tests")]

namespace FrameCore.Update;

/// <summary>
/// Checks GitHub Releases for a newer signed release, downloads and verifies the installer and hands over to the
/// update helper. Unauthenticated (no tokens): 60 API requests/hour per IP, conditional requests (ETag) that return
/// 304 do not count. Never installs anything by itself – <see cref="StartInstall"/> is only called after user consent.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private const string Src = "Update";
    private const int MaxRedirects = 5;
    private const int MaxSignatureBytes = 4 * 1024;
    private const int MaxApiResponseBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan IdleReportInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultRateLimitPause = TimeSpan.FromMinutes(30);

    private static readonly string[] ProductionDownloadHosts =
        { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };

    private readonly Options _opt;
    private readonly HttpClient _http;
    private readonly object _cacheLock = new();
    // Raw manifest + signature of verified results: the helper re-verifies them, so they travel with the plan.
    private readonly ConditionalWeakTable<UpdateInfo, SignedManifest> _signed = new();
    private bool _disposed;

    /// <summary>Production instance (github.com, embedded public key, current app version).</summary>
    public UpdateService() : this(Options.Production()) { }

    /// <summary>Test hook (internal): alternative endpoints/keys/version. Not reachable from production code paths.</summary>
    internal UpdateService(Options options)
    {
        _opt = options;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, // every redirect target is checked against the allow-list
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"47FrameCore/{_opt.CurrentVersion}");
    }

    /// <summary>German text of the last failure of <see cref="StartInstall"/>.</summary>
    public string? LastError { get; private set; }

    /// <summary>Install kind of the running copy (decides whether updates can be installed automatically).</summary>
    public InstallKind InstallKind => _installKind.Value;
    private readonly Lazy<InstallKind> _installKind = new(() => InstallLocator.Detect(UpdatePaths.CurrentInstallDir));

    /// <summary>Release page of the repository (fallback when no release is known).</summary>
    public static string ReleasesPageUrl => $"https://github.com/{AppInfo.GitHubOwner}/{AppInfo.GitHubRepo}/releases";

    /// <summary>
    /// Null when the update can be installed automatically, otherwise the German reason (portable copy, version too old
    /// for a direct update).
    /// </summary>
    public string? GetManualInstallReason(UpdateInfo info)
    {
        if (InstallKind == InstallKind.Portable)
            return "Diese Kopie ist nicht über das Setup installiert. Bitte das neue Setup manuell herunterladen und ausführen.";
        if (info.Manifest.MinimumVersion is { } min && SemVer.Compare(_opt.CurrentVersion, min) < 0)
            return $"Ein direktes Update ist erst ab Version {min} möglich. Bitte das Setup manuell herunterladen.";
        return null;
    }

    // =============================================================================================== check

    /// <summary>
    /// Asks GitHub for the latest release. Returns null when there is no release yet (404), when it is a draft/prerelease
    /// or not newer than the running version. Otherwise downloads <c>update-manifest.json</c> + <c>.sig</c>, verifies the
    /// signature and returns the update.
    /// </summary>
    /// <exception cref="UpdateException">Network/API/rate-limit problem (IsTransient) or an invalid release.</exception>
    /// <exception cref="UpdateVerificationException">The manifest signature is invalid.</exception>
    /// <exception cref="OperationCanceledException"></exception>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        var cache = LoadCache();
        if (cache.RateLimitedUntilUtc is { } until && until > DateTime.UtcNow)
            throw RateLimitException(until);

        var apiUri = new Uri(_opt.ApiBase, $"repos/{AppInfo.GitHubOwner}/{AppInfo.GitHubRepo}/releases/latest");
        string body;

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(ApiTimeout);
            HttpResponseMessage resp;
            try
            {
                resp = await SendAsync(apiUri, IsAllowedApiUri, req =>
                {
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                    req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                    if (!string.IsNullOrEmpty(cache.ETag) && !string.IsNullOrEmpty(cache.Body) &&
                        EntityTagHeaderValue.TryParse(cache.ETag, out var etag))
                        req.Headers.IfNoneMatch.Add(etag);
                }, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new UpdateException("GitHub antwortet nicht (Zeitüberschreitung).", isTransient: true);
            }
            catch (HttpRequestException ex)
            {
                throw new UpdateException("Keine Verbindung zu GitHub: " + ex.Message, ex, isTransient: true);
            }

            using (resp)
            {
                switch (resp.StatusCode)
                {
                    case HttpStatusCode.NotModified when !string.IsNullOrEmpty(cache.Body):
                        Log.Debug(Src, "Release-Informationen unverändert (304, zählt nicht zum API-Limit)");
                        body = cache.Body!;
                        break;

                    case HttpStatusCode.NotFound:
                        // Repository without any published release (or not public yet) – nothing to update to.
                        Log.Info(Src, "Noch kein Release auf GitHub veröffentlicht");
                        SaveCache(new CacheFile());
                        return null;

                    case HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests:
                        {
                            DateTime? limitedUntil = GetRateLimitEnd(resp);
                            if (limitedUntil is { } u)
                            {
                                cache.RateLimitedUntilUtc = u;
                                SaveCache(cache);
                                Log.Warn(Src, $"GitHub-API-Limit erreicht – nächste Prüfung frühestens {u.ToLocalTime():HH:mm} Uhr");
                                throw RateLimitException(u);
                            }
                            throw new UpdateException($"GitHub verweigert die Anfrage (HTTP {(int)resp.StatusCode}).", isTransient: true);
                        }

                    case HttpStatusCode.OK:
                        body = await ReadLimitedStringAsync(resp, MaxApiResponseBytes, cts.Token).ConfigureAwait(false);
                        cache.ETag = resp.Headers.ETag?.ToString();
                        cache.Body = body;
                        cache.RateLimitedUntilUtc = null;
                        SaveCache(cache);
                        break;

                    default:
                        throw new UpdateException($"GitHub-Fehler HTTP {(int)resp.StatusCode}.",
                            isTransient: (int)resp.StatusCode >= 500);
                }
            }
        }

        var release = ParseRelease(body);
        if (release.Draft || release.Prerelease)
        {
            Log.Info(Src, $"Release {release.TagName} ist Entwurf/Vorabversion – ignoriert");
            return null;
        }
        if (!SemVer.TryParse(release.TagName, out _))
        {
            Log.Warn(Src, $"Release-Tag '{release.TagName}' ist keine gültige Version – ignoriert");
            return null;
        }
        // Freeze protection: "latest" must never fall below a version already seen in a verified manifest – a stale or
        // replayed API response would otherwise keep this copy on an old version without anyone noticing.
        var floorStore = new VersionFloorStore(_opt.DataDir);
        string? highestSeen = floorStore.Read();
        if (highestSeen != null && SemVer.Compare(release.TagName, highestSeen) < 0)
        {
            Log.Error(Src, $"GitHub meldet {release.TagName} als neuestes Release, bereits signiert gesehen: v{highestSeen}");
            throw new UpdateVerificationException(
                $"GitHub meldet {release.TagName} als neueste Version, obwohl bereits die signierte Version v{highestSeen} " +
                "veröffentlicht war. Ältere Versionen werden nicht angeboten (Schutz vor Downgrade/Replay).");
        }
        if (SemVer.Compare(release.TagName, _opt.CurrentVersion) <= 0)
        {
            Log.Info(Src, $"Aktuell: installiert v{_opt.CurrentVersion}, neuestes Release {release.TagName}");
            return null;
        }

        var manifestAsset = release.Assets.FirstOrDefault(a => a.Name == UpdatePaths.ManifestAssetName);
        var sigAsset = release.Assets.FirstOrDefault(a => a.Name == UpdatePaths.SignatureAssetName);
        if (manifestAsset == null || sigAsset == null)
            throw new UpdateException($"Release {release.TagName} enthält kein signiertes Update-Manifest – bitte manuell aktualisieren.");

        byte[] manifestBytes = await DownloadSmallAsync(manifestAsset.Url, UpdateManifest.MaxManifestBytes, ct).ConfigureAwait(false);
        byte[] sigBytes = await DownloadSmallAsync(sigAsset.Url, MaxSignatureBytes, ct).ConfigureAwait(false);
        string signature = System.Text.Encoding.ASCII.GetString(sigBytes).Trim();

        if (!ManifestVerifier.TryVerifyAny(manifestBytes, signature, _opt.TrustedKeys, out int keyIndex))
        {
            Log.Error(Src, $"Signatur des Update-Manifests von {release.TagName} ist UNGÜLTIG – Update verworfen");
            throw new UpdateVerificationException("Die Signatur des Update-Manifests ist ungültig. Das Update wurde verworfen.");
        }

        UpdateManifest manifest;
        try { manifest = UpdateManifest.Parse(manifestBytes); }
        catch (FormatException ex) { throw new UpdateVerificationException(ex.Message, ex); }

        if (SemVer.Compare(manifest.Version, release.TagName) != 0)
            throw new UpdateVerificationException($"Manifest-Version {manifest.Version} passt nicht zum Release {release.TagName}.");
        if (!string.Equals(manifest.Channel, "stable", StringComparison.OrdinalIgnoreCase))
        {
            Log.Info(Src, $"Release {release.TagName} gehört zum Kanal '{manifest.Channel}' – ignoriert");
            return null;
        }
        if (!Uri.TryCreate(manifest.Installer.Url, UriKind.Absolute, out var installerUri) || !IsAllowedDownloadUri(installerUri))
            throw new UpdateVerificationException("Die Installer-Adresse im Manifest ist nicht zulässig.");
        try
        {
            UpdatePolicy.EnsureAcceptable(manifest, _opt.CurrentVersion, highestSeen);
        }
        catch (UpdateVerificationException ex)
        {
            Log.Error(Src, $"Signiertes Manifest {manifest.Version} verworfen: {ex.Message}");
            throw;
        }
        // Only a manifest that passed every check may raise the floor.
        floorStore.Raise(manifest.Version);

        string releaseUrl = Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var html) && html.Scheme == Uri.UriSchemeHttps &&
                            html.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            ? html.AbsoluteUri
            : ReleasesPageUrl;

        var info = new UpdateInfo(manifest, release.TagName, releaseUrl);
        _signed.AddOrUpdate(info, new SignedManifest(manifestBytes, signature));
        Log.Info(Src, $"Update verfügbar: v{_opt.CurrentVersion} → {manifest.Version} (Signatur gültig mit Schlüssel " +
                      $"{keyIndex + 1}/{_opt.TrustedKeys.Count}, Installer {manifest.Installer.Size / 1048576.0:0.0} MB)");
        return info;
    }

    private static UpdateException RateLimitException(DateTime untilUtc) =>
        new($"GitHub-Abfragelimit erreicht – nächste Prüfung ab {untilUtc.ToLocalTime():HH:mm} Uhr.", isTransient: true);

    private static DateTime? GetRateLimitEnd(HttpResponseMessage resp)
    {
        // Secondary limits: Retry-After (seconds). Primary limit: x-ratelimit-remaining 0 + x-ratelimit-reset (epoch s).
        if (resp.Headers.RetryAfter is { } ra)
        {
            if (ra.Delta is { } d) return DateTime.UtcNow + d;
            if (ra.Date is { } date) return date.UtcDateTime;
        }
        string? remaining = Header(resp, "x-ratelimit-remaining");
        if (remaining == "0")
        {
            if (long.TryParse(Header(resp, "x-ratelimit-reset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long reset))
            {
                var t = DateTimeOffset.FromUnixTimeSeconds(reset).UtcDateTime;
                return t > DateTime.UtcNow ? t : DateTime.UtcNow + TimeSpan.FromMinutes(1);
            }
            return DateTime.UtcNow + DefaultRateLimitPause;
        }
        return resp.StatusCode == HttpStatusCode.TooManyRequests ? DateTime.UtcNow + DefaultRateLimitPause : null;
    }

    private static string? Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private async Task<byte[]> DownloadSmallAsync(string url, int maxBytes, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAllowedDownloadUri(uri))
            throw new UpdateException($"Unzulässige Download-Adresse im Release: {url}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ApiTimeout);
        try
        {
            using var resp = await SendAsync(uri, IsAllowedDownloadUri,
                req => req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream")), cts.Token)
                .ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK)
                throw new UpdateException($"Download von '{Path.GetFileName(uri.LocalPath)}' fehlgeschlagen (HTTP {(int)resp.StatusCode}).",
                    isTransient: true);
            return await ReadLimitedBytesAsync(resp, maxBytes, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateException("Zeitüberschreitung beim Laden des Update-Manifests.", isTransient: true);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateException("Update-Manifest konnte nicht geladen werden: " + ex.Message, ex, isTransient: true);
        }
    }

    // =============================================================================================== download

    /// <summary>
    /// Streams the installer to <c>%LOCALAPPDATA%\47FrameCore\updates\&lt;version&gt;\</c> with real progress, speed
    /// (moving average over 3 s) and ETA. Size and SHA-256 are checked against the signed manifest while streaming; on a
    /// mismatch the file is deleted and <see cref="UpdateVerificationException"/> is thrown. Returns the verified path.
    /// </summary>
    /// <exception cref="UpdateVerificationException"></exception>
    /// <exception cref="UpdateException">Network, disk or server problem.</exception>
    /// <exception cref="OperationCanceledException"></exception>
    public async Task<string> DownloadAsync(UpdateInfo info, IProgress<DownloadProgress> progress, CancellationToken ct)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(info);
        var asset = info.Manifest.Installer;
        UpdatePolicy.EnsureAcceptable(info.Manifest, _opt.CurrentVersion, new VersionFloorStore(_opt.DataDir).Read());
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) || !IsAllowedDownloadUri(uri))
            throw new UpdateVerificationException("Die Installer-Adresse ist nicht zulässig.");

        string dir = Path.Combine(UpdatePaths.UpdatesDir(_opt.DataDir), info.Manifest.Version);
        string target = Path.Combine(dir, asset.Name);
        string partial = target + ".partial";
        try
        {
            Directory.CreateDirectory(dir);
            if (!UpdatePaths.IsPlainDirectoryBelow(dir, _opt.DataDir))
                throw new UpdateException($"Der Download-Ordner '{dir}' ist eine Verknüpfung (Junction/Symlink) – Download abgelehnt.");
            DeleteOtherVersionDirs(info.Manifest.Version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException("Download-Ordner kann nicht angelegt werden: " + ex.Message, ex);
        }

        // Already downloaded and intact (e.g. second attempt after a cancelled UAC prompt).
        if (File.Exists(target) && await Task.Run(() => FileHash.Matches(target, asset.Size, asset.Sha256), ct).ConfigureAwait(false))
        {
            Log.Info(Src, $"Installer {info.Manifest.Version} bereits geprüft vorhanden – kein erneuter Download");
            progress?.Report(new DownloadProgress(asset.Size, asset.Size, 0, TimeSpan.Zero));
            return target;
        }

        EnsureFreeSpace(dir, asset.Size);
        Log.Info(Src, $"Lade Installer {asset.Name} ({asset.Size} Bytes) von {uri.Host}");

        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stallCts.CancelAfter(StallTimeout);
        try
        {
            using var resp = await SendAsync(uri, IsAllowedDownloadUri,
                req => req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream")), stallCts.Token)
                .ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK)
                throw new UpdateException($"Download fehlgeschlagen (HTTP {(int)resp.StatusCode}).", isTransient: true);
            if (resp.Content.Headers.ContentLength is { } len && len != asset.Size)
                throw new UpdateVerificationException($"Der Server liefert {len} Bytes, das signierte Manifest erwartet {asset.Size} Bytes.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            var meter = new SpeedMeter(SpeedWindow);
            var meterLock = new object();
            bool finished = false;
            var lastReport = Stopwatch.StartNew();
            byte[] buffer = new byte[128 * 1024];

            // Every figure shown (bytes, speed, ETA) comes from bytes actually written. While no data arrives, the idle
            // ticker keeps sampling the unchanged byte count, so speed and ETA fall to zero during a stall instead of
            // freezing at the last value.
            void ReportIdle()
            {
                lock (meterLock)
                {
                    if (finished || lastReport.Elapsed < IdleReportInterval) return;
                    meter.Add(received);
                    lastReport.Restart();
                    progress?.Report(meter.ToProgress(received, asset.Size));
                }
            }

            try
            {
                await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var net = await resp.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false))
                using (new Timer(_ => ReportIdle(), null, IdleReportInterval, IdleReportInterval))
                {
                    progress?.Report(new DownloadProgress(0, asset.Size, 0, null));
                    while (true)
                    {
                        int n = await net.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
                        if (n == 0) break;
                        stallCts.CancelAfter(StallTimeout); // data arrived – re-arm the stall timer
                        if (received + n > asset.Size)
                            throw new UpdateVerificationException("Der Download ist größer als im signierten Manifest angegeben.");
                        hash.AppendData(buffer, 0, n);
                        await file.WriteAsync(buffer.AsMemory(0, n), stallCts.Token).ConfigureAwait(false);

                        lock (meterLock)
                        {
                            received += n;
                            meter.Add(received);
                            if (lastReport.Elapsed >= ProgressInterval)
                            {
                                lastReport.Restart();
                                progress?.Report(meter.ToProgress(received, asset.Size));
                            }
                        }
                    }
                    await file.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }
            }
            finally
            {
                lock (meterLock) finished = true; // no idle report after the final one / after a failure
            }

            progress?.Report(new DownloadProgress(received, asset.Size, meter.BytesPerSecond, TimeSpan.Zero));

            if (received != asset.Size)
                throw new UpdateVerificationException($"Download unvollständig: {received} von {asset.Size} Bytes.");
            string actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, asset.Sha256, StringComparison.Ordinal))
            {
                Log.Error(Src, $"SHA-256 stimmt nicht: erwartet {asset.Sha256}, erhalten {actual}");
                throw new UpdateVerificationException("Die Prüfsumme (SHA-256) des Installers stimmt nicht mit dem signierten Manifest überein.");
            }

            File.Move(partial, target, true);
            Log.Info(Src, $"Installer geladen und geprüft (SHA-256 {actual})");
            return target;
        }
        catch (UpdateVerificationException)
        {
            TryDelete(partial);
            TryDelete(target);
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDelete(partial);
            throw new UpdateException($"Der Download hängt – seit {StallTimeout.TotalSeconds:0} s keine Daten.", isTransient: true);
        }
        catch (OperationCanceledException)
        {
            TryDelete(partial);
            Log.Info(Src, "Download abgebrochen");
            throw;
        }
        catch (UpdateException)
        {
            TryDelete(partial);
            throw;
        }
        catch (HttpRequestException ex)
        {
            TryDelete(partial);
            throw new UpdateException("Download fehlgeschlagen: " + ex.Message, ex, isTransient: true);
        }
        catch (IOException ex)
        {
            TryDelete(partial);
            throw new UpdateException("Download fehlgeschlagen (Datenträger/Netzwerk): " + ex.Message, ex, isTransient: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDelete(partial);
            throw new UpdateException("Download-Datei kann nicht geschrieben werden: " + ex.Message, ex);
        }
    }

    private void DeleteOtherVersionDirs(string keepVersion)
    {
        string root = UpdatePaths.UpdatesDir(_opt.DataDir);
        // Recursive deletes (possibly with administrator rights) only below a real folder, never through a junction.
        if (!UpdatePaths.IsPlainDirectoryBelow(root, _opt.DataDir))
        {
            Log.Warn(Src, $"Update-Ordner '{root}' ist eine Verknüpfung (Junction/Symlink) – alte Downloads werden nicht gelöscht");
            return;
        }
        foreach (string d in Directory.EnumerateDirectories(root))
        {
            if (string.Equals(Path.GetFileName(d), keepVersion, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(d, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(Src, $"Alter Update-Ordner '{d}' nicht löschbar: {ex.Message}");
            }
        }
    }

    private static void EnsureFreeSpace(string dir, long needed)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < needed + 64L * 1024 * 1024)
                throw new UpdateException(
                    $"Nicht genug Speicherplatz auf {drive.Name} ({drive.AvailableFreeSpace / 1048576} MB frei, {needed / 1048576 + 64} MB nötig).");
        }
        catch (ArgumentException) { /* UNC or unusual path – the write itself will report problems */ }
    }

    // =============================================================================================== install

    /// <summary>
    /// Writes the update plan and starts the update helper. Per-machine installs: the helper is started from the install
    /// directory with "runas" (UAC prompt) unless this process is already elevated; it then copies itself to an
    /// admin-only staging folder and runs from there, so the installer can replace every file. Returns false (see
    /// <see cref="LastError"/>) when the update cannot be started, e.g. UAC was cancelled. On true the caller must shut
    /// the app down promptly (the helper waits for this process to exit).
    /// </summary>
    public bool StartInstall(UpdateInfo info, string verifiedInstallerPath)
    {
        LastError = null;
        try
        {
            ThrowIfDisposed();
            if (GetManualInstallReason(info) is { } manual) return Fail(manual);
            if (!_signed.TryGetValue(info, out var signed))
                return Fail("Interner Fehler: Update-Informationen stammen nicht aus einer geprüften Abfrage.");
            try { UpdatePolicy.EnsureAcceptable(info.Manifest, _opt.CurrentVersion, new VersionFloorStore(_opt.DataDir).Read()); }
            catch (UpdateVerificationException ex) { return Fail(ex.Message); }

            var asset = info.Manifest.Installer;
            if (!FileHash.Matches(verifiedInstallerPath, asset.Size, asset.Sha256))
            {
                TryDelete(verifiedInstallerPath);
                return Fail("Der heruntergeladene Installer ist nicht mehr unverändert. Bitte erneut herunterladen.");
            }

            string installDir = UpdatePaths.CurrentInstallDir;
            var kind = InstallKind;
            var plan = new UpdatePlan
            {
                OldVersion = _opt.CurrentVersion,
                NewVersion = info.Manifest.Version,
                InstallDir = installDir,
                PerUser = kind == InstallKind.PerUser,
                InstallerPath = Path.GetFullPath(verifiedInstallerPath),
                ManifestBase64 = Convert.ToBase64String(signed.ManifestBytes),
                SignatureBase64 = signed.Signature,
                ReleaseUrl = info.ReleaseUrl,
                AppPid = Environment.ProcessId,
                AppStartTime = ProcessIdentity.GetStartTime(Environment.ProcessId),
                DataDir = _opt.DataDir,
                CreatedUtc = DateTime.UtcNow
            };
            string planPath = Path.Combine(Path.GetDirectoryName(plan.InstallerPath)!, UpdatePaths.PlanFileName);
            plan.Save(planPath);

            string exe = Path.Combine(installDir, UpdatePaths.AppExeName);
            var args = new[] { UpdateHelper.Argument, planPath };
            bool needAdmin = kind == InstallKind.PerMachine && !InstallLocator.IsWritable(installDir);

            if (needAdmin && !Elevation.IsElevated)
            {
                var psi = new ProcessStartInfo(exe, ProcessLauncher.BuildArguments(args))
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = installDir
                };
                try
                {
                    using var p = Process.Start(psi);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    Log.Info(Src, "Update: Benutzerkontensteuerung abgebrochen");
                    return Fail("Die Installation wurde abgebrochen (Administratorrechte nicht erteilt).");
                }
            }
            else if (kind == InstallKind.PerUser && Elevation.IsElevated)
            {
                // A per-user install must be updated as the desktop user, not as the (possibly different) admin account.
                // Never fall back to an elevated start: the helper would then stage and run its copy below the
                // user-writable %LOCALAPPDATA% with administrator rights.
                using var p = ProcessLauncher.StartUnelevated(exe, args, installDir, allowElevatedFallback: false);
                if (p == null)
                    return Fail("Der Update-Helfer konnte nicht ohne Administratorrechte gestartet werden. " +
                                "Bitte 47 FRAMECORE ohne Administratorrechte starten und das Update erneut versuchen.");
            }
            else
            {
                using var p = ProcessLauncher.StartDirect(exe, args, installDir);
                if (p == null) return Fail("Der Update-Helfer konnte nicht gestartet werden.");
            }

            Log.Info(Src, $"Update-Helfer gestartet ({kind}, Administratorrechte: {(needAdmin || (Elevation.IsElevated && kind != InstallKind.PerUser) ? "ja" : "nein")}) – " +
                          $"v{plan.OldVersion} → {plan.NewVersion}, Plan {planPath}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Update-Installation konnte nicht gestartet werden", ex);
            return Fail("Die Installation konnte nicht gestartet werden: " + ex.Message);
        }
    }

    private bool Fail(string message)
    {
        LastError = message;
        Log.Warn(Src, "Update nicht gestartet: " + message);
        return false;
    }

    // =============================================================================================== maintenance

    /// <summary>
    /// Removes leftovers of earlier updates: downloads of versions that are not newer than the running one, helper
    /// staging copies older than two hours (never while an update helper runs) and old health markers. Never throws.
    /// </summary>
    public static void CleanupStaleArtifacts()
    {
        try
        {
            if (Mutex.TryOpenExisting(UpdatePaths.HelperMutexName, out var running))
            {
                running.Dispose();
                Log.Debug(Src, "Update-Helfer aktiv – Aufräumen übersprungen");
                return;
            }

            string data = AppPaths.DataDir;
            string installDir = UpdatePaths.CurrentInstallDir;
            string updates = UpdatePaths.UpdatesDir(data);
            // This may run elevated: recursive deletes only below real folders, never through a planted junction.
            if (Directory.Exists(updates) && UpdatePaths.IsPlainDirectoryBelow(updates, data))
            {
                foreach (string d in Directory.EnumerateDirectories(updates))
                {
                    string v = Path.GetFileName(d);
                    if (!SemVer.TryParse(v, out _) || SemVer.Compare(v, AppInfo.Version) <= 0) TryDeleteDir(d);
                }
            }

            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(2);
            foreach (var (root, below) in new[]
                     {
                         (UpdatePaths.UserStagingRoot(data), data),
                         (Path.Combine(installDir, UpdatePaths.InstallDirStagingFolder), installDir)
                     })
            {
                if (!Directory.Exists(root) || !UpdatePaths.IsPlainDirectoryBelow(root, below)) continue;
                foreach (string d in Directory.EnumerateDirectories(root))
                {
                    // The rollback copy of the previous version (elevated updates) is kept until the next update.
                    if (string.Equals(Path.GetFileName(d), UpdatePaths.RollbackFolder, StringComparison.OrdinalIgnoreCase)) continue;
                    if (Directory.GetCreationTimeUtc(d) < cutoff) TryDeleteDir(d);
                }
                try { if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            foreach (string marker in Directory.EnumerateFiles(data, "health-*.ok"))
                if (File.GetLastWriteTimeUtc(marker) < cutoff) TryDelete(marker);
        }
        catch (Exception ex)
        {
            Log.Debug(Src, "Aufräumen alter Update-Dateien unvollständig: " + ex.Message);
        }
    }

    /// <summary>Writes the health marker the update helper waits for (called by the new version after its window is shown).</summary>
    public static void WriteHealthMarker()
    {
        try
        {
            string path = UpdatePaths.HealthMarker(AppPaths.DataDir, AppInfo.Version);
            File.WriteAllText(path, $"{AppInfo.Version} {Environment.ProcessId} {DateTime.UtcNow:O}");
            Log.Info(Src, $"Health-Marker für v{AppInfo.Version} geschrieben");
            // Update from a version before the rebranding: its (older) update helper waits for the marker in the old data
            // folder. Non-elevated only (the post-update start runs as the desktop user) – never written through a junction.
            string legacy = LegacyIdentity.DataDir;
            if (!Elevation.IsElevated && Directory.Exists(legacy) &&
                (File.GetAttributes(legacy) & FileAttributes.ReparsePoint) == 0)
            {
                File.WriteAllText(UpdatePaths.HealthMarker(legacy, AppInfo.Version), $"{AppInfo.Version} {Environment.ProcessId} {DateTime.UtcNow:O}");
                Log.Info(Src, "Health-Marker auch im alten Datenordner geschrieben (Update von „47 ZENKAI BOOSTER“).");
            }
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Health-Marker konnte nicht geschrieben werden", ex);
        }
    }

    // =============================================================================================== HTTP plumbing

    private async Task<HttpResponseMessage> SendAsync(Uri uri, Func<Uri, bool> allowed, Action<HttpRequestMessage> configure,
        CancellationToken ct)
    {
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!allowed(uri)) throw new UpdateException($"Unzulässige Adresse: {uri.Scheme}://{uri.Host}");
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            configure(req);
            var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } location)
            {
                resp.Dispose();
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            return resp;
        }
        throw new UpdateException("Zu viele Weiterleitungen.");
    }

    private bool IsAllowedApiUri(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals(_opt.ApiBase.Host, StringComparison.OrdinalIgnoreCase)) ||
        IsTestLoopback(uri);

    /// <summary>Downloads only from GitHub's release hosts over https (plus loopback in the internal test configuration).</summary>
    internal bool IsAllowedDownloadUri(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
         _opt.DownloadHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase))) ||
        IsTestLoopback(uri);

    private bool IsTestLoopback(Uri uri) => _opt.AllowLoopbackForTests && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp;

    private static async Task<byte[]> ReadLimitedBytesAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new UpdateException("Antwort des Servers ist unerwartet groß.");
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buf = new byte[16 * 1024];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > maxBytes) throw new UpdateException("Antwort des Servers ist unerwartet groß.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static async Task<string> ReadLimitedStringAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct) =>
        System.Text.Encoding.UTF8.GetString(await ReadLimitedBytesAsync(resp, maxBytes, ct).ConfigureAwait(false));

    private sealed record ReleaseAsset(string Name, string Url, long Size);
    private sealed record Release(string TagName, string HtmlUrl, bool Draft, bool Prerelease, IReadOnlyList<ReleaseAsset> Assets);

    private static Release ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string tag = r.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            string html = r.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? "" : "";
            bool draft = r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
            bool pre = r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
            var assets = new List<ReleaseAsset>();
            if (r.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    string? name = a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    string? url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    long size = a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out long sz) ? sz : 0;
                    if (name != null && url != null) assets.Add(new ReleaseAsset(name, url, size));
                }
            }
            if (string.IsNullOrWhiteSpace(tag)) throw new UpdateException("Ungültige Antwort von GitHub (kein Release-Tag).");
            return new Release(tag.Trim(), html, draft, pre, assets);
        }
        catch (JsonException ex)
        {
            throw new UpdateException("Ungültige Antwort von GitHub: " + ex.Message, ex, isTransient: true);
        }
    }

    // =============================================================================================== ETag cache

    private sealed class CacheFile
    {
        public string? ETag { get; set; }
        public string? Body { get; set; }
        public DateTime? RateLimitedUntilUtc { get; set; }
    }

    private static readonly JsonSerializerOptions CacheJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private CacheFile LoadCache()
    {
        lock (_cacheLock)
        {
            try
            {
                string path = UpdatePaths.CachePath(_opt.DataDir);
                if (!File.Exists(path) || new FileInfo(path).Length > MaxApiResponseBytes * 2L) return new CacheFile();
                return JsonSerializer.Deserialize<CacheFile>(File.ReadAllBytes(path), CacheJson) ?? new CacheFile();
            }
            catch (Exception ex)
            {
                Log.Debug(Src, "Update-Cache unlesbar – wird neu angelegt: " + ex.Message);
                return new CacheFile();
            }
        }
    }

    private void SaveCache(CacheFile cache)
    {
        lock (_cacheLock)
        {
            try
            {
                Directory.CreateDirectory(_opt.DataDir);
                string path = UpdatePaths.CachePath(_opt.DataDir);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(cache, CacheJson));
                File.Move(tmp, path, true);
            }
            catch (Exception ex)
            {
                Log.Debug(Src, "Update-Cache nicht speicherbar: " + ex.Message);
            }
        }
    }

    // =============================================================================================== misc

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(Src, $"Datei '{path}' konnte nicht gelöscht werden: {ex.Message}");
        }
    }

    private static void TryDeleteDir(string path)
    {
        try { Directory.Delete(path, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(Src, $"Ordner '{path}' nicht löschbar: {ex.Message}");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }

    private sealed record SignedManifest(byte[] ManifestBytes, string Signature);

    /// <summary>Moving-average download speed over a fixed time window.</summary>
    private sealed class SpeedMeter
    {
        private readonly TimeSpan _window;
        private readonly Queue<(long Ticks, long Bytes)> _samples = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public SpeedMeter(TimeSpan window)
        {
            _window = window;
            _samples.Enqueue((0, 0));
        }

        public double BytesPerSecond { get; private set; }

        private long _lastSampleTicks;

        public void Add(long totalBytes)
        {
            long now = _clock.Elapsed.Ticks;
            if (now - _lastSampleTicks < TimeSpan.TicksPerMillisecond * 100) return; // ≤ 10 samples/s keeps the queue tiny
            _lastSampleTicks = now;
            _samples.Enqueue((now, totalBytes));
            // Keep one sample at/just before the window start as the reference point.
            while (_samples.Count > 2 && now - _samples.ElementAt(1).Ticks >= _window.Ticks) _samples.Dequeue();
            var first = _samples.Peek();
            double seconds = (now - first.Ticks) / (double)TimeSpan.TicksPerSecond;
            if (seconds >= 0.2) BytesPerSecond = (totalBytes - first.Bytes) / seconds;
        }

        public DownloadProgress ToProgress(long received, long total)
        {
            TimeSpan? eta = BytesPerSecond >= 1 ? TimeSpan.FromSeconds(Math.Max(0, total - received) / BytesPerSecond) : null;
            return new DownloadProgress(received, total, BytesPerSecond, eta);
        }
    }

    /// <summary>Endpoints and trust settings. Only <see cref="Production"/> is used by the app.</summary>
    internal sealed class Options
    {
        public Uri ApiBase { get; init; } = new("https://api.github.com/");
        public IReadOnlyList<string> DownloadHosts { get; init; } = ProductionDownloadHosts;
        /// <summary>Accepted signing keys, current first (production: <see cref="ManifestVerifier.TrustedPublicKeys"/>).</summary>
        public IReadOnlyList<string> TrustedKeys { get; init; } = ManifestVerifier.TrustedPublicKeys;
        public string CurrentVersion { get; init; } = AppInfo.Version;
        public string DataDir { get; init; } = AppPaths.DataDir;
        /// <summary>Allows plain-http loopback URLs. Test configurations only.</summary>
        public bool AllowLoopbackForTests { get; init; }

        public static Options Production() => new();
    }
}
