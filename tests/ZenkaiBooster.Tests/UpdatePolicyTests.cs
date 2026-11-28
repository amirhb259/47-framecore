using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ZenkaiBooster.Tools.ManifestSigner;
using ZenkaiBooster.Update;

namespace ZenkaiBooster.Tests;

/// <summary>Downgrade, replay and freeze protection of the auto-updater (UpdatePolicy, VersionFloorStore, helper re-check).</summary>
public class UpdatePolicyTests
{
    private const string Sha = "4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea";

    private static string Url(string version) =>
        $"https://github.com/amirhb259/47-zenkai-booster/releases/download/v{version}/47ZenkaiBooster-Setup-x64.exe";

    private static UpdateManifest Manifest(string version, string? url = null, string name = "47ZenkaiBooster-Setup-x64.exe") =>
        new(version, DateTimeOffset.UnixEpoch, "stable", new UpdateAsset(name, url ?? Url(version), 1, Sha), "", null);

    // ------------------------------------------------------------------ rule 1: strictly newer

    [Theory]
    [InlineData("2.1.0", "2.0.1", true)]
    [InlineData("2.0.2", "2.0.1", true)]
    [InlineData("2.1.0", "2.1.0-beta.1", true)]
    [InlineData("2.0.1", "2.0.1", false)]
    [InlineData("2.0.0", "2.0.1", false)]
    [InlineData("1.9.9", "2.0.1", false)]
    [InlineData("2.1.0-beta.1", "2.1.0", false)]
    public void Only_strictly_newer_versions_are_accepted(string candidate, string installed, bool accepted)
    {
        void Check() => UpdatePolicy.EnsureAcceptable(Manifest(candidate), installed, null);
        if (accepted) Check();
        else Assert.Throws<UpdateVerificationException>(Check);
    }

    // ------------------------------------------------------------------ rule 2: exact installer URL

    [Fact]
    public void Expected_installer_url_is_repo_tag_and_asset_name()
    {
        Assert.Equal(Url("2.1.0"), UpdatePolicy.ExpectedInstallerUrl("2.1.0"));
        UpdatePolicy.EnsureExpectedInstaller(Manifest("2.1.0"));
        UpdatePolicy.EnsureExpectedInstaller(Manifest("2.1.0-beta.1"));
    }

    [Theory]
    [InlineData("https://github.com/attacker/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://github.com/amirhb259/other-repo/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.0.1/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://github.com/amirhb259/47-zenkai-booster/releases/download/2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Portable-x64.exe")]
    [InlineData("https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://github.com/AMIRHB259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("http://github.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://objects.githubusercontent.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://github.com:8443/amirhb259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    [InlineData("https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe?x=1")]
    [InlineData("https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe#a")]
    [InlineData("https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/../v2.1.0/47ZenkaiBooster-Setup-x64.exe")]
    public void Installer_url_other_than_the_exact_release_asset_is_refused(string url)
    {
        Assert.Throws<UpdateVerificationException>(() => UpdatePolicy.EnsureAcceptable(Manifest("2.1.0", url), "2.0.1", null));
    }

    [Fact]
    public void Installer_name_must_be_the_stable_asset_name()
    {
        Assert.Throws<UpdateVerificationException>(() =>
            UpdatePolicy.EnsureExpectedInstaller(Manifest("2.1.0", name: "Setup.exe")));
    }

    // ------------------------------------------------------------------ rule 3: never below the highest version seen

    [Theory]
    [InlineData("2.1.0", null, true)]
    [InlineData("2.1.0", "2.1.0", true)]
    [InlineData("2.2.0", "2.1.0", true)]
    [InlineData("2.1.0", "2.2.0", false)]
    [InlineData("2.1.0", "2.1.1-beta.1", false)]
    [InlineData("2.1.0", "kaputt", true)] // an unparsable stored value is ignored
    public void Versions_below_the_highest_verified_version_are_refused(string candidate, string? highestSeen, bool accepted)
    {
        void Check() => UpdatePolicy.EnsureAcceptable(Manifest(candidate), "2.0.1", highestSeen);
        if (accepted) Check();
        else Assert.Throws<UpdateVerificationException>(Check);
    }

    [Fact]
    public void Version_floor_is_persisted_only_increases_and_survives_corruption()
    {
        using var tmp = new TempDir();
        string data = Path.Combine(tmp.Path, "47ZenkaiBooster");
        Directory.CreateDirectory(data);
        var store = new VersionFloorStore(data);

        Assert.Null(store.Read());
        Assert.True(store.Raise("2.1.0"));
        Assert.Equal("2.1.0", store.Read());
        Assert.True(store.Raise("2.0.5")); // lower: kept at 2.1.0
        Assert.Equal("2.1.0", new VersionFloorStore(data).Read()); // persisted, new instance
        Assert.True(store.Raise("2.2.0-beta.1"));
        Assert.Equal("2.2.0-beta.1", store.Read());
        Assert.False(store.Raise("keine Version"));
        Assert.Equal("2.2.0-beta.1", store.Read());
        Assert.False(File.Exists(store.FilePath + ".tmp"));

        File.WriteAllText(store.FilePath, "{ kaputt");
        Assert.Null(store.Read());
        File.WriteAllText(store.FilePath, "{\"highestVerifiedVersion\":\"zwei\"}");
        Assert.Null(store.Read());
        Assert.True(store.Raise("2.0.0")); // a corrupt file is replaced by the next verified version
        Assert.Equal("2.0.0", store.Read());
    }

    // ------------------------------------------------------------------ end to end: UpdateService.CheckAsync

    [Fact]
    public async Task Check_offers_a_verified_newer_release_and_refuses_replays_afterwards()
    {
        using var tmp = new TempDir();
        string data = Path.Combine(tmp.Path, "47ZenkaiBooster");
        Directory.CreateDirectory(data);
        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var server = new FakeGitHub();

        UpdateService Service() => new(new UpdateService.Options
        {
            ApiBase = server.BaseUri,
            AllowLoopbackForTests = true,
            DataDir = data,
            CurrentVersion = "2.0.1",
            // Mid-rotation key set: new key first, old key still trusted.
            TrustedKeys = new[] { Convert.ToBase64String(newKey.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(oldKey.ExportSubjectPublicKeyInfo()) }
        });

        // 1. v2.1.0 signed with the old (second) key: offered, floor raised.
        server.Publish("2.1.0", oldKey);
        using (var svc = Service())
        {
            var info = await svc.CheckAsync(CancellationToken.None);
            Assert.NotNull(info);
            Assert.Equal("2.1.0", info!.Manifest.Version);
        }
        Assert.Equal("2.1.0", new VersionFloorStore(data).Read());

        // 2. A validly signed but older release is replayed as "latest": refused, not reported as "up to date".
        server.Publish("2.0.5", newKey);
        using (var svc = Service())
            await Assert.ThrowsAsync<UpdateVerificationException>(() => svc.CheckAsync(CancellationToken.None));
        server.Publish("2.0.1", newKey);
        using (var svc = Service())
            await Assert.ThrowsAsync<UpdateVerificationException>(() => svc.CheckAsync(CancellationToken.None));

        // 3. Signed manifest whose installer points elsewhere: refused, floor unchanged.
        server.Publish("2.3.0", newKey, installerUrl: "https://github.com/attacker/repo/releases/download/v2.3.0/47ZenkaiBooster-Setup-x64.exe");
        using (var svc = Service())
            await Assert.ThrowsAsync<UpdateVerificationException>(() => svc.CheckAsync(CancellationToken.None));
        Assert.Equal("2.1.0", new VersionFloorStore(data).Read());

        // 4. Signed by a key that is not (or no longer) trusted: refused.
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        server.Publish("2.4.0", stranger);
        using (var svc = Service())
            await Assert.ThrowsAsync<UpdateVerificationException>(() => svc.CheckAsync(CancellationToken.None));

        // 5. Regular newer release signed with the new key: offered, floor raised again.
        server.Publish("2.2.0", newKey);
        using (var svc = Service())
            Assert.Equal("2.2.0", (await svc.CheckAsync(CancellationToken.None))!.Manifest.Version);
        Assert.Equal("2.2.0", new VersionFloorStore(data).Read());
    }

    // ------------------------------------------------------------------ helper: re-check before running the installer

    [Theory]
    [InlineData("2.0.1", "2.1.0", true)]
    [InlineData("2.1.0", "2.1.0", false)]
    [InlineData("2.2.0", "2.1.0", false)]
    [InlineData("2.1.0", "2.1.0-beta.2", false)]
    [InlineData(null, "2.1.0", false)]
    [InlineData("", "2.1.0", false)]
    [InlineData("1.0.0.0", "2.1.0", false)]
    public void Helper_installs_only_over_an_older_installed_version(string? installed, string newVersion, bool allowed)
    {
        void Check() => UpdateHelper.EnsureInstallIsUpgrade(installed, newVersion);
        if (allowed) Check();
        else Assert.Throws<UpdateVerificationException>(Check);
    }

    [Fact]
    public void Helper_aborts_before_the_installer_when_the_installed_version_is_not_older()
    {
        using var tmp = new TempDir();
        const string newVersion = "9.8.7";
        string install = Path.Combine(tmp.Path, "install");
        string data = Path.Combine(tmp.Path, "47ZenkaiBooster");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(install, "47ZenkaiBooster.exe"), "alte Version");
        File.WriteAllText(Path.Combine(install, "app.dll"), "bibliothek");

        // Not an executable: if the helper ever started it, the failure reason would be a start error instead.
        byte[] installer = RandomNumberGenerator.GetBytes(4096);
        string installerPath = Path.Combine(tmp.Path, "47ZenkaiBooster-Setup-x64.exe");
        File.WriteAllBytes(installerPath, installer);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] manifest = ManifestFormat.Serialize(new ManifestDocument(newVersion, DateTimeOffset.UtcNow, "stable",
            new ManifestInstaller(ManifestFormat.InstallerAssetName, ManifestFormat.ExpectedInstallerUrl(newVersion), installer.Length,
                Convert.ToHexString(SHA256.HashData(installer)).ToLowerInvariant()), "x", null));

        var plan = new UpdatePlan
        {
            OldVersion = "9.8.6",
            NewVersion = newVersion,
            InstallDir = install,
            InstallerPath = installerPath,
            ManifestBase64 = Convert.ToBase64String(manifest),
            SignatureBase64 = ManifestSignature.Sign(manifest, key),
            DataDir = data,
            // Inside the admin-only staging root, so the test behaves the same with and without elevation.
            StagingDir = Path.Combine(install, ".update-helper", "test")
        };

        var launches = new List<IReadOnlyList<string>>();
        var opt = new UpdateHelper.HelperOptions
        {
            TrustedKeys = new[] { Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) },
            CurrentVersion = "9.8.6",
            // Someone installed the same version in the meantime.
            ReadInstalledVersion = _ => newVersion,
            AppExitTimeout = TimeSpan.FromSeconds(1),
            OtherProcessesTimeout = TimeSpan.FromSeconds(1),
            ScheduleStagingCleanup = false,
            LaunchApp = (_, args, _) => { launches.Add(args); return null; }
        };

        int code = UpdateHelper.RunInstallPhase(plan, opt, null);

        Assert.Equal(UpdateHelper.ExitFailedRolledBack, code);
        var launch = Assert.Single(launches);
        Assert.Equal("--update-failed", launch[0]);
        Assert.Contains("nicht neuer", launch[1]);
        Assert.Equal("alte Version", File.ReadAllText(Path.Combine(install, "47ZenkaiBooster.exe")));
        Assert.Equal("bibliothek", File.ReadAllText(Path.Combine(install, "app.dll")));
    }

    /// <summary>
    /// Minimal loopback HTTP/1.1 server that plays GitHub: <c>/repos/…/releases/latest</c> plus the two manifest assets.
    /// </summary>
    private sealed class FakeGitHub : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private volatile Dictionary<string, byte[]> _routes = new();

        public FakeGitHub()
        {
            _listener.Start();
            BaseUri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _ = Task.Run(AcceptLoop);
        }

        public Uri BaseUri { get; }

        public void Publish(string version, ECDsa key, string? installerUrl = null)
        {
            // Built like the release tool would, but with an arbitrary URL when a test needs a forged one.
            var doc = new ManifestDocument(version, DateTimeOffset.UtcNow, "stable",
                new ManifestInstaller(ManifestFormat.InstallerAssetName, ManifestFormat.ExpectedInstallerUrl(version), 1000, Sha), "x", null);
            byte[] manifest = ManifestFormat.Serialize(doc);
            if (installerUrl != null)
                manifest = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(manifest).Replace(ManifestFormat.ExpectedInstallerUrl(version), installerUrl));
            string sig = ManifestSignature.Sign(manifest, key);
            string release = $$"""
                {"tag_name":"v{{version}}","html_url":"https://github.com/amirhb259/47-zenkai-booster/releases/tag/v{{version}}",
                 "draft":false,"prerelease":false,"assets":[
                  {"name":"update-manifest.json","browser_download_url":"{{BaseUri}}m/{{version}}.json","size":{{manifest.Length}}},
                  {"name":"update-manifest.json.sig","browser_download_url":"{{BaseUri}}m/{{version}}.sig","size":{{sig.Length}}}]}
                """;
            _routes = new Dictionary<string, byte[]>
            {
                ["/repos/amirhb259/47-zenkai-booster/releases/latest"] = Encoding.UTF8.GetBytes(release),
                [$"/m/{version}.json"] = manifest,
                [$"/m/{version}.sig"] = Encoding.ASCII.GetBytes(sig)
            };
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (Exception) { return; }
                _ = Task.Run(() => Serve(client));
            }
        }

        private async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var header = new StringBuilder();
                    var buf = new byte[1];
                    var sw = Stopwatch.StartNew();
                    while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && sw.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        if (await stream.ReadAsync(buf) == 0) return;
                        header.Append((char)buf[0]);
                    }
                    string path = header.ToString().Split(' ')[1];
                    bool found = _routes.TryGetValue(path, out var body);
                    body ??= Encoding.ASCII.GetBytes("not found");
                    string head = $"HTTP/1.1 {(found ? "200 OK" : "404 Not Found")}\r\nContent-Length: {body.Length}\r\n" +
                                  "Content-Type: application/octet-stream\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(body);
                }
                catch (Exception) { /* client went away */ }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }
}
