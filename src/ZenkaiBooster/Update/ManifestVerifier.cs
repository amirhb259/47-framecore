using System.Security.Cryptography;

namespace ZenkaiBooster.Update;

/// <summary>
/// Verifies the detached signature of <c>update-manifest.json</c>: ECDSA P-256 / SHA-256, signature = base64 of the DER
/// (RFC 3279 SEQUENCE) encoding, computed over the exact bytes of the manifest file. The private key exists only as the
/// CI secret <c>UPDATE_SIGNING_KEY</c>; this public key is the trust anchor of the auto-updater.
/// </summary>
public static class ManifestVerifier
{
    /// <summary>SubjectPublicKeyInfo (base64) of the release signing key.</summary>
    public const string PublicKeySpki =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==";

    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const int MaxSignatureChars = 1024;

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

            // Pin the curve: a key on another curve must never be accepted, even if someone swapped the constant.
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
