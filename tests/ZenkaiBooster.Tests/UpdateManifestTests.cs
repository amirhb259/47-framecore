using System.Security.Cryptography;
using System.Text;
using ZenkaiBooster.Tools.ManifestSigner;
using ZenkaiBooster.Update;

namespace ZenkaiBooster.Tests;

/// <summary>
/// End-to-end contract between the release tool (ManifestSigner) and the app's updater (UpdateManifest.Parse +
/// ManifestVerifier): what CI signs must be accepted by the app, and nothing else.
/// </summary>
public class UpdateManifestTests
{
    private const string InstallerUrl =
        "https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe";

    private static ManifestDocument SampleManifest(string? minimum = null) => new(
        "2.1.0",
        new DateTimeOffset(2026, 12, 1, 18, 30, 0, TimeSpan.Zero),
        "stable",
        new ManifestInstaller("47ZenkaiBooster-Setup-x64.exe", InstallerUrl, 61_465_425,
            "4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea"),
        "### Neu\n- **Schneller:** Änderungen – mit Umlauten äöü ß und \"Anführungszeichen\".",
        minimum);

    private static (ECDsa Key, string Spki) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    [Fact]
    public void Signed_manifest_from_release_tool_is_accepted_by_the_app()
    {
        var (key, spki) = NewKey();
        using (key)
        {
            byte[] bytes = ManifestFormat.Serialize(SampleManifest());
            string sig = ManifestSignature.Sign(bytes, key);

            Assert.True(ManifestVerifier.Verify(bytes, sig, spki));
            Assert.True(ManifestSignature.Verify(bytes, sig, spki));

            var m = UpdateManifest.Parse(bytes);
            Assert.Equal("2.1.0", m.Version);
            Assert.Equal(new DateTimeOffset(2026, 12, 1, 18, 30, 0, TimeSpan.Zero), m.PublishedAt);
            Assert.Equal("stable", m.Channel);
            Assert.Equal("47ZenkaiBooster-Setup-x64.exe", m.Installer.Name);
            Assert.Equal(InstallerUrl, m.Installer.Url);
            Assert.Equal(61_465_425, m.Installer.Size);
            Assert.Equal("4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea", m.Installer.Sha256);
            Assert.Contains("äöü ß", m.Changelog);
            Assert.Null(m.MinimumVersion);
        }
    }

    [Fact]
    public void Manifest_bytes_are_utf8_without_bom_with_lf_and_exact_camelCase_names()
    {
        byte[] bytes = ManifestFormat.Serialize(SampleManifest("2.0.0"));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain((byte)'\r', bytes);

        string json = Encoding.UTF8.GetString(bytes);
        foreach (string name in new[] { "\"version\"", "\"publishedAt\"", "\"channel\"", "\"installer\"", "\"name\"", "\"url\"",
                     "\"size\"", "\"sha256\"", "\"changelog\"", "\"minimumVersion\"" })
            Assert.Contains(name, json);
        Assert.Equal("2.0.0", UpdateManifest.Parse(bytes).MinimumVersion);
        // Serialisation is deterministic – signing the same content twice yields identical bytes.
        Assert.Equal(bytes, ManifestFormat.Serialize(SampleManifest("2.0.0")));
    }

    [Fact]
    public void Tampered_manifest_is_rejected()
    {
        var (key, spki) = NewKey();
        using (key)
        {
            byte[] bytes = ManifestFormat.Serialize(SampleManifest());
            string sig = ManifestSignature.Sign(bytes, key);

            // 1) Different download URL (the classic attack) – still valid JSON, but the signature must fail.
            byte[] evil = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes)
                .Replace(InstallerUrl, "https://github.com/attacker/repo/releases/download/v9/47ZenkaiBooster-Setup-x64.exe"));
            Assert.False(ManifestVerifier.Verify(evil, sig, spki));

            // 2) Single flipped bit anywhere.
            for (int pos = 0; pos < bytes.Length; pos += Math.Max(1, bytes.Length / 16))
            {
                byte[] flipped = (byte[])bytes.Clone();
                flipped[pos] ^= 0x01;
                Assert.False(ManifestVerifier.Verify(flipped, sig, spki), $"bit flip at {pos} accepted");
            }

            // 3) Line-ending conversion (e.g. a git autocrlf mishap) changes the bytes and must fail.
            byte[] crlf = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\n", "\r\n"));
            Assert.False(ManifestVerifier.Verify(crlf, sig, spki));
        }
    }

    [Fact]
    public void Signature_from_another_key_or_malformed_input_is_rejected()
    {
        var (key, spki) = NewKey();
        var (other, otherSpki) = NewKey();
        using (key)
        using (other)
        {
            byte[] bytes = ManifestFormat.Serialize(SampleManifest());
            string sig = ManifestSignature.Sign(bytes, key);
            string otherSig = ManifestSignature.Sign(bytes, other);

            Assert.False(ManifestVerifier.Verify(bytes, otherSig, spki));
            Assert.False(ManifestVerifier.Verify(bytes, sig, otherSpki));
            Assert.False(ManifestVerifier.Verify(bytes, sig)); // test key ≠ any trusted release key
            Assert.False(ManifestVerifier.Verify(bytes, "", spki));
            Assert.False(ManifestVerifier.Verify(bytes, "not base64 !!!", spki));
            Assert.False(ManifestVerifier.Verify(bytes, sig, "AAAA"));
            Assert.False(ManifestVerifier.Verify(Array.Empty<byte>(), sig, spki));

            // IEEE P1363 (r||s) instead of DER must not be accepted – the format is part of the contract.
            byte[] p1363 = key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            Assert.False(ManifestVerifier.Verify(bytes, Convert.ToBase64String(p1363), spki));
        }
    }

    [Fact]
    public void Keys_on_other_curves_are_rejected_even_with_a_matching_signature()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        byte[] bytes = ManifestFormat.Serialize(SampleManifest());
        string sig = Convert.ToBase64String(p384.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        string spki = Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo());
        Assert.False(ManifestVerifier.Verify(bytes, sig, spki));
    }

    [Fact]
    public void Release_public_keys_are_valid_P256_SubjectPublicKeyInfos()
    {
        Assert.NotEmpty(ManifestVerifier.TrustedPublicKeys);
        foreach (string spki in ManifestVerifier.TrustedPublicKeys)
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki), out int read);
            Assert.Equal(Convert.FromBase64String(spki).Length, read);
            Assert.Equal(256, key.KeySize);
        }
    }

    [Fact]
    public void Pem_private_key_roundtrip_through_release_tool()
    {
        var (pem, spki) = ManifestSignature.GenerateKeyPair();
        using var key = ManifestSignature.LoadPrivateKey(pem);
        Assert.Equal(spki, ManifestSignature.GetPublicKeySpki(key));

        // Bare base64 PKCS#8 (one-line CI secret) is accepted as well.
        string base64 = string.Concat(pem.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal)).Select(l => l.Trim()));
        using var key2 = ManifestSignature.LoadPrivateKey(base64);
        Assert.Equal(spki, ManifestSignature.GetPublicKeySpki(key2));

        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<CryptographicException>(() => ManifestSignature.LoadPrivateKey(p384.ExportPkcs8PrivateKeyPem()));

        // Unusable secrets fail with a clean CryptographicException (exit code 1), never an unhandled crash.
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string encrypted = p256.ExportEncryptedPkcs8PrivateKeyPem("pw",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000));
        Assert.Throws<CryptographicException>(() => ManifestSignature.LoadPrivateKey(encrypted));
        Assert.Throws<CryptographicException>(() => ManifestSignature.LoadPrivateKey("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----"));
        Assert.Throws<CryptographicException>(() => ManifestSignature.LoadPrivateKey("not base64 !!!"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{"version":"2.1.0","publishedAt":"2026-12-01T18:30:00Z","channel":"stable","changelog":"x"}""")]
    [InlineData("""{"version":"zwei","publishedAt":"2026-12-01T18:30:00Z","channel":"stable","installer":{"name":"a.exe","url":"https://github.com/a.exe","size":1,"sha256":"4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea"},"changelog":"x"}""")]
    [InlineData("""{"version":"2.1.0","publishedAt":"2026-12-01T18:30:00Z","channel":"stable","installer":{"name":"a.exe","url":"http://github.com/a.exe","size":1,"sha256":"4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea"},"changelog":"x"}""")]
    [InlineData("""{"version":"2.1.0","publishedAt":"2026-12-01T18:30:00Z","channel":"stable","installer":{"name":"a.exe","url":"https://github.com/a.exe","size":0,"sha256":"4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea"},"changelog":"x"}""")]
    [InlineData("""{"version":"2.1.0","publishedAt":"2026-12-01T18:30:00Z","channel":"stable","installer":{"name":"a.exe","url":"https://github.com/a.exe","size":1,"sha256":"abc"},"changelog":"x"}""")]
    [InlineData("""{"version":"2.1.0","publishedAt":"2026-12-01T18:30:00Z","channel":"stable","installer":{"name":"..\\a.exe","url":"https://github.com/a.exe","size":1,"sha256":"4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea"},"changelog":"x"}""")]
    public void Parse_rejects_malformed_manifests(string json)
    {
        Assert.Throws<FormatException>(() => UpdateManifest.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Release_tool_refuses_to_build_manifests_the_updater_would_reject()
    {
        var good = SampleManifest();
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with { Version = "v2.1.0" }));
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with { Installer = good.Installer with { Url = "https://example.com/x.exe" } }));
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with { Installer = good.Installer with { Url = "http://github.com/x.exe" } }));
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with { Installer = good.Installer with { Sha256 = new string('A', 64) } }));
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with { Installer = good.Installer with { Size = 0 } }));

        // And its own strict parser accepts exactly what it writes.
        Assert.Equal(good, ManifestFormat.Parse(ManifestFormat.Serialize(good)));
    }
}
