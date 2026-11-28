using System.Security.Cryptography;
using System.Text;

namespace ZenkaiBooster.Tools.ManifestSigner;

/// <summary>
/// ECDSA P-256 / SHA-256 signatures over the exact manifest file bytes. The signature is the base64 of the DER encoding
/// (<see cref="DSASignatureFormat.Rfc3279DerSequence"/>) – the format the app's ManifestVerifier expects.
/// </summary>
public static class ManifestSignature
{
    private const string P256Oid = "1.2.840.10045.3.1.7";

    /// <summary>Creates a new P-256 key pair: PKCS#8 PEM private key and SubjectPublicKeyInfo (base64) public key.</summary>
    public static (string PrivateKeyPem, string PublicKeySpkiBase64) GenerateKeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>
    /// Loads a private key from PEM ("PRIVATE KEY" / "EC PRIVATE KEY") or from bare base64 PKCS#8 (convenient for CI
    /// secrets stored on one line). Throws <see cref="CryptographicException"/> for anything that is not a P-256 key.
    /// </summary>
    public static ECDsa LoadPrivateKey(string keyText)
    {
        if (string.IsNullOrWhiteSpace(keyText)) throw new CryptographicException("Kein privater Schlüssel angegeben.");
        var key = ECDsa.Create();
        try
        {
            string t = keyText.Trim();
            if (t.Contains("-----BEGIN", StringComparison.Ordinal)) key.ImportFromPem(t);
            else key.ImportPkcs8PrivateKey(Convert.FromBase64String(t), out _);
            EnsureP256(key, includePrivate: true);
            return key;
        }
        catch (FormatException ex)
        {
            key.Dispose();
            throw new CryptographicException("Privater Schlüssel ist weder PEM noch Base64-PKCS#8.", ex);
        }
        catch (ArgumentException ex)
        {
            // ImportFromPem: no supported PEM label, several keys, or an encrypted key (no password support by design).
            // The message never contains key material.
            key.Dispose();
            throw new CryptographicException("Privater Schlüssel konnte nicht gelesen werden (unverschlüsseltes PKCS#8-/EC-PEM erwartet): " + ex.Message, ex);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>SubjectPublicKeyInfo (base64) belonging to a private key.</summary>
    public static string GetPublicKeySpki(ECDsa privateKey) => Convert.ToBase64String(privateKey.ExportSubjectPublicKeyInfo());

    /// <summary>Signs <paramref name="data"/> and returns base64(DER signature).</summary>
    public static string Sign(byte[] data, ECDsa privateKey)
    {
        ArgumentNullException.ThrowIfNull(data);
        byte[] sig = privateKey.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Convert.ToBase64String(sig);
    }

    /// <summary>Verifies base64(DER) <paramref name="signatureBase64"/> over <paramref name="data"/>. Never throws.</summary>
    public static bool Verify(byte[] data, string signatureBase64, string publicKeySpkiBase64)
    {
        try
        {
            if (data is null || string.IsNullOrWhiteSpace(signatureBase64) || string.IsNullOrWhiteSpace(publicKeySpkiBase64)) return false;
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpkiBase64.Trim()), out _);
            EnsureP256(key, includePrivate: false);
            byte[] sig = Convert.FromBase64String(signatureBase64.Trim());
            return key.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when any of <paramref name="publicKeySpkis"/> verifies the signature (the app's acceptance rule);
    /// <paramref name="keyIndex"/> is the index of the first matching key, −1 otherwise. Never throws.
    /// </summary>
    public static bool VerifyAny(byte[] data, string signatureBase64, IReadOnlyList<string> publicKeySpkis, out int keyIndex)
    {
        keyIndex = -1;
        if (publicKeySpkis is null) return false;
        for (int i = 0; i < publicKeySpkis.Count; i++)
        {
            if (!Verify(data, signatureBase64, publicKeySpkis[i])) continue;
            keyIndex = i;
            return true;
        }
        return false;
    }

    /// <summary>Reads a .sig file (ASCII base64, surrounding whitespace ignored).</summary>
    public static string ReadSignatureFile(string path) => File.ReadAllText(path, Encoding.ASCII).Trim();

    private static void EnsureP256(ECDsa key, bool includePrivate)
    {
        var p = key.ExportParameters(includePrivate);
        if (p.Curve.Oid?.Value != P256Oid && p.Curve.Oid?.FriendlyName is not ("nistP256" or "ECDSA_P256" or "secp256r1"))
            throw new CryptographicException("Schlüssel ist kein ECDSA-P-256-Schlüssel.");
    }
}
