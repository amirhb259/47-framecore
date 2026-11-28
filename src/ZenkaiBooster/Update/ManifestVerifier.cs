using System.Security.Cryptography;

namespace ZenkaiBooster.Update;

/// <summary>
/// Verifies the detached signature of <c>update-manifest.json</c>: ECDSA P-256 / SHA-256, signature = base64 of the DER
/// (RFC 3279 SEQUENCE) encoding, computed over the exact bytes of the manifest file. The private key exists only as the
/// CI secret <c>UPDATE_SIGNING_KEY</c>; the public keys below are the trust anchors of the auto-updater.
/// <para>
/// Key rotation (see SECURITY.md): a manifest is accepted when <b>any</b> trusted key verifies it. A new key is first
/// shipped as an additional entry while releases are still signed with the current one; only after that version has
/// reached the installed base is the secret switched and the new key moved to the front. The release workflow extracts
/// <see cref="TrustedPublicKeySpkis"/> from this file (ManifestSigner <c>verify --trust-source</c>) and refuses to publish
/// a manifest none of them verifies – keep the array a plain list of string literals.
/// </para>
/// </summary>
public static class ManifestVerifier
{
    // Ordered: the key the release secret currently signs with comes first. SubjectPublicKeyInfo, base64, P-256 only.
    private static readonly string[] TrustedPublicKeySpkis =
    {
        // Release signing key since v2.0.0 (current).
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==",
    };

    /// <summary>Trusted release keys (SubjectPublicKeyInfo, base64), current signing key first. Read-only.</summary>
    public static IReadOnlyList<string> TrustedPublicKeys { get; } = Array.AsReadOnly(TrustedPublicKeySpkis);

    /// <summary>Upper bound for the number of keys a caller may pass (a rotation never needs more than a few).</summary>
    private const int MaxKeys = 16;
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const int MaxSignatureChars = 1024;

    /// <summary>True when one of the compiled-in <see cref="TrustedPublicKeys"/> verifies the signature. Never throws.</summary>
    public static bool Verify(byte[] manifestBytes, string signatureBase64) =>
        TryVerifyAny(manifestBytes, signatureBase64, TrustedPublicKeys, out _);

    /// <summary>
    /// True when any key of <paramref name="publicKeySpkis"/> verifies the signature; <paramref name="keyIndex"/> is the
    /// index of the first key that did (−1 otherwise). An empty or oversized key list verifies nothing. Never throws.
    /// </summary>
    public static bool TryVerifyAny(byte[] manifestBytes, string signatureBase64, IReadOnlyList<string> publicKeySpkis,
        out int keyIndex)
    {
        keyIndex = -1;
        if (publicKeySpkis is null || publicKeySpkis.Count is 0 or > MaxKeys) return false;
        for (int i = 0; i < publicKeySpkis.Count; i++)
        {
            if (!Verify(manifestBytes, signatureBase64, publicKeySpkis[i])) continue;
            keyIndex = i;
            return true;
        }
        return false;
    }

    /// <summary>True only for a valid signature by the given P-256 key. Never throws.</summary>
    public static bool Verify(byte[] manifestBytes, string signatureBase64, string publicKeySpkiBase64)
    {
        try
        {
            if (manifestBytes is null || manifestBytes.Length == 0) return false;
            if (string.IsNullOrWhiteSpace(signatureBase64) || signatureBase64.Length > MaxSignatureChars) return false;
            if (string.IsNullOrWhiteSpace(publicKeySpkiBase64)) return false;

            byte[] signature = Convert.FromBase64String(signatureBase64.Trim());
            byte[] spki = Convert.FromBase64String(publicKeySpkiBase64.Trim());

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out int read);
            if (read != spki.Length) return false;

            // Pin the curve: a key on another curve must never be accepted, even if someone swapped a key entry.
            var parameters = ecdsa.ExportParameters(false);
            if (parameters.Curve.Oid?.Value != P256Oid &&
                !string.Equals(parameters.Curve.Oid?.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parameters.Curve.Oid?.FriendlyName, "ECDSA_P256", StringComparison.OrdinalIgnoreCase))
                return false;

            return ecdsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false; // malformed base64 / key / signature
        }
    }
}
