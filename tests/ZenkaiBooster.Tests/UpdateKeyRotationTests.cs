using System.Security.Cryptography;
using ZenkaiBooster.Tools.ManifestSigner;
using ZenkaiBooster.Update;

namespace ZenkaiBooster.Tests;

/// <summary>
/// Key rotation: the app accepts a manifest signed by any trusted key, and the release tooling verifies against exactly
/// the key set compiled into the app (extracted from ManifestVerifier.cs).
/// </summary>
public class UpdateKeyRotationTests
{
    private static string VerifierSourcePath =>
        Path.Combine(RepoPaths.Root, "src", "ZenkaiBooster", "Update", "ManifestVerifier.cs");

    private static ManifestDocument Sample() => new(
        "2.1.0", new DateTimeOffset(2026, 12, 1, 18, 30, 0, TimeSpan.Zero), "stable",
        new ManifestInstaller(ManifestFormat.InstallerAssetName, ManifestFormat.ExpectedInstallerUrl("2.1.0"), 1234,
            new string('a', 64)),
        "Hinweise", null);

    private static string Spki(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    private static string SourceWith(params string[] keys) =>
        "namespace X;\npublic static class ManifestVerifier\n{\n    private static readonly string[] TrustedPublicKeySpkis =\n    {\n" +
        string.Concat(keys.Select(k => $"        \"{k}\",\n")) + "    };\n}\n";

    [Fact]
    public void Manifest_signed_by_any_trusted_key_is_accepted_and_the_key_is_reported()
    {
        using var current = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] bytes = ManifestFormat.Serialize(Sample());
        var keys = new[] { Spki(current), Spki(next) };

        Assert.True(ManifestVerifier.TryVerifyAny(bytes, ManifestSignature.Sign(bytes, current), keys, out int i1));
        Assert.Equal(0, i1);
        // Phase 2 of a rotation: the secret already signs with the new key, older installs still list it second.
        Assert.True(ManifestVerifier.TryVerifyAny(bytes, ManifestSignature.Sign(bytes, next), keys, out int i2));
        Assert.Equal(1, i2);

        Assert.False(ManifestVerifier.TryVerifyAny(bytes, ManifestSignature.Sign(bytes, stranger), keys, out int i3));
        Assert.Equal(-1, i3);
        Assert.False(ManifestVerifier.TryVerifyAny(bytes, ManifestSignature.Sign(bytes, current), Array.Empty<string>(), out _));
        // A key removed from the list (retired after a rotation / compromise) no longer verifies anything.
        Assert.False(ManifestVerifier.TryVerifyAny(bytes, ManifestSignature.Sign(bytes, current), new[] { Spki(next) }, out _));
    }

    [Fact]
    public void Compiled_trust_anchors_are_distinct_and_read_only()
    {
        var keys = ManifestVerifier.TrustedPublicKeys;
        Assert.NotEmpty(keys);
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.IsNotType<string[]>(keys);
        Assert.True(((ICollection<string>)keys).IsReadOnly);
    }

    [Fact]
    public void Release_workflow_extraction_yields_exactly_the_compiled_trust_anchors()
    {
        var extracted = TrustAnchorSource.ExtractTrustedKeys(File.ReadAllText(VerifierSourcePath));
        Assert.Equal(ManifestVerifier.TrustedPublicKeys, extracted);
    }

    [Fact]
    public void Extraction_ignores_comments_and_keeps_order()
    {
        using var a = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var b = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var c = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string src =
            "// TrustedPublicKeySpkis = { \"" + Spki(c) + "\" };\n" +
            "/* private static readonly string[] TrustedPublicKeySpkis = { \"" + Spki(c) + "\" }; */\n" +
            // "//" inside a string must not start a comment: the declaration on the same line must still be found.
            "class V { const string U = \"https://example.com\"; private static readonly string[] TrustedPublicKeySpkis = new string[] {\n" +
            "  // retired: \"" + Spki(c) + "\",\n" +
            "  \"" + Spki(a) + "\", /* next */ \"" + Spki(b) + "\"\n" +
            "}; static bool Q => TrustedPublicKeySpkis == null; }";
        Assert.Equal(new[] { Spki(a), Spki(b) }, TrustAnchorSource.ExtractTrustedKeys(src));
    }

    [Fact]
    public void Extraction_rejects_anything_that_is_not_a_plain_list_of_P256_keys()
    {
        using var a = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        string ka = Spki(a);
        string half1 = ka[..20], half2 = ka[20..];

        string[] bad =
        {
            "class V { }",                                                                       // no declaration
            SourceWith(),                                                                        // empty
            SourceWith(ka, ka),                                                                  // duplicate
            SourceWith("AAAA"),                                                                  // not a key
            SourceWith(Spki(p384)),                                                              // wrong curve
            SourceWith(ka) + SourceWith(ka),                                                     // declared twice
            $"class V {{ static readonly string[] TrustedPublicKeySpkis = {{ \"{half1}\" + \"{half2}\" }}; }}", // concatenation
            $"class V {{ const string K = \"{ka}\"; static readonly string[] TrustedPublicKeySpkis = {{ K }}; }}", // constant
            $"class V {{ static readonly string[] TrustedPublicKeySpkis = {{ @\"{ka}\" }}; }}",   // verbatim literal
            $"class V {{ static readonly string[] TrustedPublicKeySpkis = {{ \"{ka}\" }} }}",     // missing ';'
            $"class V {{ static readonly string[] TrustedPublicKeySpkis = {{ \"{ka}\" ",          // unterminated
        };
        foreach (string src in bad)
            Assert.Throws<FormatException>(() => TrustAnchorSource.ExtractTrustedKeys(src));
    }

    [Fact]
    public void Signer_verify_with_trust_source_accepts_any_listed_key_and_rejects_others()
    {
        using var tmp = new TempDir();
        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] bytes = ManifestFormat.Serialize(Sample());
        File.WriteAllBytes(tmp.File("update-manifest.json"), bytes);
        File.WriteAllText(tmp.File("update-manifest.json.sig"), ManifestSignature.Sign(bytes, oldKey));

        File.WriteAllText(tmp.File("both.cs"), SourceWith(Spki(newKey), Spki(oldKey)));
        File.WriteAllText(tmp.File("new-only.cs"), SourceWith(Spki(newKey)));

        string[] Args(string source) => new[]
        {
            "verify", "--manifest", tmp.File("update-manifest.json"), "--sig", tmp.File("update-manifest.json.sig"),
            "--trust-source", tmp.File(source)
        };
        Assert.Equal(0, Program.Main(Args("both.cs")));
        Assert.Equal(1, Program.Main(Args("new-only.cs")));
        // Exactly one key source.
        Assert.Equal(2, Program.Main(Args("both.cs").Concat(new[] { "--pub", Spki(oldKey) }).ToArray()));
    }

    [Fact]
    public void Release_tool_only_builds_manifests_for_the_exact_release_asset()
    {
        var good = Sample();
        ManifestFormat.Serialize(good); // accepted
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with
        {
            Installer = good.Installer with { Url = "https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.0.9/47ZenkaiBooster-Setup-x64.exe" }
        }));
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with
        {
            Installer = good.Installer with { Url = "https://github.com/someone/47-zenkai-booster/releases/download/v2.1.0/47ZenkaiBooster-Setup-x64.exe" }
        }));
        Assert.Throws<FormatException>(() => ManifestFormat.Serialize(good with
        {
            Installer = good.Installer with { Name = "Setup.exe", Url = "https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.1.0/Setup.exe" }
        }));
    }
}
