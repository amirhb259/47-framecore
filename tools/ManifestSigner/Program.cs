using System.Security.Cryptography;
using System.Text;

namespace ZenkaiBooster.Tools.ManifestSigner;

/// <summary>
/// Command line front end. Exit codes: 0 = success, 1 = verification failed / operation failed, 2 = usage error.
/// Never prints private key material.
/// </summary>
public static class Program
{
    public const string SigningKeyEnvironmentVariable = "UPDATE_SIGNING_KEY";

    private const string Usage = """
        47 ZENKAI BOOSTER – Manifest Signer

        Befehle:
          make      --version <v> --installer <datei> --url <download-url> --changelog <md-datei>
                    [--channel stable] [--minimum-version <v>] [--published-at <ISO-8601>] --out <update-manifest.json>
          sign      --manifest <datei> --out <datei.sig>
                    Privater Schlüssel (PEM oder Base64-PKCS#8) ausschließlich aus der Umgebungsvariable UPDATE_SIGNING_KEY.
          verify    --manifest <datei> --sig <datei.sig> [--installer <datei>]
                    (--pub <SPKI-Base64> | --pub-file <datei> | --trust-source <ManifestVerifier.cs>)
                    --trust-source: gültig, wenn einer der in der App hinterlegten Schlüssel die Signatur bestätigt.
          keygen    --out-dir <verzeichnis>
          pubkey    Gibt den öffentlichen Schlüssel (SPKI-Base64) zu UPDATE_SIGNING_KEY aus.
          changelog --file <CHANGELOG.md> --version <v> --out <notes.md>
                    Schneidet den Abschnitt einer Version aus dem Changelog aus.

        Exit-Codes: 0 = OK, 1 = Fehler/Signatur ungültig, 2 = falscher Aufruf.
        """;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        Dictionary<string, string> opts;
        try { opts = ParseOptions(args.Skip(1).ToArray()); }
        catch (ArgumentException ex) { return UsageError(ex.Message); }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "make" => Make(opts),
                "sign" => SignCmd(opts),
                "verify" => VerifyCmd(opts),
                "keygen" => Keygen(opts),
                "pubkey" => PubKey(),
                "changelog" => ChangelogCmd(opts),
                _ => UsageError($"Unbekannter Befehl '{args[0]}'.")
            };
        }
        catch (UsageException ex) { return UsageError(ex.Message); }
        catch (Exception ex) when (ex is FormatException or CryptographicException or IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine("FEHLER: " + ex.Message);
            return 1;
        }
    }

    // ------------------------------------------------------------------ make
    private static int Make(Dictionary<string, string> o)
    {
        string version = ManifestFormat.NormalizeVersion(Req(o, "version"));
        string installerPath = Path.GetFullPath(Req(o, "installer"));
        string url = Req(o, "url");
        string changelogPath = Req(o, "changelog");
        string outPath = Req(o, "out");
        string channel = o.GetValueOrDefault("channel", "stable");
        string? minimum = o.TryGetValue("minimum-version", out var mv) ? ManifestFormat.NormalizeVersion(mv) : null;
        DateTimeOffset publishedAt = o.TryGetValue("published-at", out var pa)
            ? DateTimeOffset.Parse(pa, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal)
            : DateTimeOffset.UtcNow;
        publishedAt = new DateTimeOffset(publishedAt.UtcTicks - publishedAt.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

        if (!File.Exists(installerPath)) throw new IOException($"Installer nicht gefunden: {installerPath}");
        ManifestFormat.ValidateDownloadUrl(url);
        string fileName = Path.GetFileName(installerPath);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.AbsolutePath.EndsWith("/" + fileName, StringComparison.Ordinal))
            throw new FormatException($"Download-URL muss auf die Datei '{fileName}' zeigen: {url}");

        string changelog = File.ReadAllText(changelogPath, Encoding.UTF8).Replace("\r\n", "\n").Trim();
        if (changelog.Length == 0) throw new FormatException($"Changelog-Datei ist leer: {changelogPath}");

        long size;
        string sha;
        using (var fs = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
        {
            size = fs.Length;
            sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        var manifest = new ManifestDocument(version, publishedAt, channel, new ManifestInstaller(fileName, url, size, sha), changelog, minimum);
        byte[] bytes = ManifestFormat.Serialize(manifest);
        WriteFileAtomic(outPath, bytes);
        Console.WriteLine($"Manifest geschrieben: {Path.GetFullPath(outPath)}");
        Console.WriteLine($"  Version {version} ({channel}), {fileName}, {size} Bytes, SHA-256 {sha}");
        return 0;
    }

    // ------------------------------------------------------------------ sign
    private static int SignCmd(Dictionary<string, string> o)
    {
        if (o.ContainsKey("key") || o.ContainsKey("key-file"))
            throw new UsageException($"Der private Schlüssel wird nur aus der Umgebungsvariable {SigningKeyEnvironmentVariable} gelesen.");
        string manifestPath = Req(o, "manifest");
        string outPath = Req(o, "out");
        string? keyText = Environment.GetEnvironmentVariable(SigningKeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(keyText))
            throw new CryptographicException($"Umgebungsvariable {SigningKeyEnvironmentVariable} ist nicht gesetzt.");

        byte[] manifestBytes = File.ReadAllBytes(manifestPath);
        ManifestFormat.Parse(manifestBytes); // never sign something the app could not parse

        using var key = ManifestSignature.LoadPrivateKey(keyText);
        string sig = ManifestSignature.Sign(manifestBytes, key);
        string spki = ManifestSignature.GetPublicKeySpki(key);
        if (!ManifestSignature.Verify(manifestBytes, sig, spki))
            throw new CryptographicException("Selbstprüfung der frisch erzeugten Signatur fehlgeschlagen.");

        WriteFileAtomic(outPath, Encoding.ASCII.GetBytes(sig));
        Console.WriteLine($"Signatur geschrieben: {Path.GetFullPath(outPath)}");
        Console.WriteLine($"  Öffentlicher Schlüssel (SPKI): {spki}");
        return 0;
    }

    // ------------------------------------------------------------------ verify
    private static int VerifyCmd(Dictionary<string, string> o)
    {
        string manifestPath = Req(o, "manifest");
        string sigPath = Req(o, "sig");
        int keySources = (o.ContainsKey("pub") ? 1 : 0) + (o.ContainsKey("pub-file") ? 1 : 0) + (o.ContainsKey("trust-source") ? 1 : 0);
        if (keySources != 1) throw new UsageException("Genau eine von --pub, --pub-file oder --trust-source angeben.");

        IReadOnlyList<string> keys;
        string keyOrigin;
        if (o.TryGetValue("trust-source", out var trustSource))
        {
            // The key set the shipped updater accepts, read from ManifestVerifier.cs (see TrustAnchorSource).
            keys = TrustAnchorSource.ExtractTrustedKeys(File.ReadAllText(trustSource, Encoding.UTF8));
            keyOrigin = $"{TrustAnchorSource.ArrayName} in {trustSource}";
        }
        else
        {
            keys = new[] { o.TryGetValue("pub", out var p) ? p : File.ReadAllText(o["pub-file"]).Trim() };
            keyOrigin = "angegebener Schlüssel";
        }

        byte[] manifestBytes = File.ReadAllBytes(manifestPath);
        string sig = ManifestSignature.ReadSignatureFile(sigPath);
        if (!ManifestSignature.VerifyAny(manifestBytes, sig, keys, out int keyIndex))
        {
            Console.Error.WriteLine($"SIGNATUR UNGÜLTIG: Kein vertrauenswürdiger Schlüssel ({keyOrigin}, {keys.Count} Stück) bestätigt Manifest und Signatur.");
            return 1;
        }
        Console.WriteLine($"Signatur gültig mit Schlüssel {keyIndex + 1} von {keys.Count} ({keyOrigin}): {keys[keyIndex]}");
        if (keyIndex > 0)
            Console.WriteLine("Hinweis: Signiert wurde nicht mit dem ersten (aktuellen) Schlüssel der Liste – während einer " +
                              "Schlüsselrotation erwartet, danach die Reihenfolge in ManifestVerifier.cs anpassen (siehe SECURITY.md).");

        ManifestDocument m = ManifestFormat.Parse(manifestBytes);
        if (o.TryGetValue("installer", out var installerPath))
        {
            using var fs = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            long size = fs.Length;
            string sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            if (size != m.Installer.Size || sha != m.Installer.Sha256)
            {
                Console.Error.WriteLine($"INSTALLER PASST NICHT: Manifest {m.Installer.Size} Bytes / {m.Installer.Sha256}, Datei {size} Bytes / {sha}.");
                return 1;
            }
        }
        Console.WriteLine($"OK: Signatur gültig – Version {m.Version} ({m.Channel}), {m.Installer.Name}, SHA-256 {m.Installer.Sha256}");
        return 0;
    }

    // ------------------------------------------------------------------ keygen
    private static int Keygen(Dictionary<string, string> o)
    {
        string dir = Path.GetFullPath(Req(o, "out-dir"));
        Directory.CreateDirectory(dir);
        string privPath = Path.Combine(dir, "signing-key.pem");
        string pubPath = Path.Combine(dir, "public-key.txt");
        if (File.Exists(privPath) || File.Exists(pubPath))
            throw new IOException($"Schlüsseldateien existieren bereits in {dir} – nichts überschrieben.");

        var (pem, spki) = ManifestSignature.GenerateKeyPair();
        // CreateNew: never clobber an existing key, even in a race.
        using (var fs = new FileStream(privPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            byte[] b = Encoding.ASCII.GetBytes(pem.Replace("\r\n", "\n") + "\n");
            fs.Write(b);
        }
        File.WriteAllText(pubPath, spki + "\n", Encoding.ASCII);
        Console.WriteLine($"Privater Schlüssel: {privPath}");
        Console.WriteLine($"Öffentlicher Schlüssel: {pubPath}");
        Console.WriteLine($"  SPKI: {spki}");
        Console.WriteLine("Den privaten Schlüssel NIEMALS committen – als GitHub-Secret UPDATE_SIGNING_KEY hinterlegen und offline sichern.");
        return 0;
    }

    // ------------------------------------------------------------------ pubkey
    private static int PubKey()
    {
        string? keyText = Environment.GetEnvironmentVariable(SigningKeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(keyText))
            throw new CryptographicException($"Umgebungsvariable {SigningKeyEnvironmentVariable} ist nicht gesetzt.");
        using var key = ManifestSignature.LoadPrivateKey(keyText);
        Console.WriteLine(ManifestSignature.GetPublicKeySpki(key));
        return 0;
    }

    // ------------------------------------------------------------------ changelog
    private static int ChangelogCmd(Dictionary<string, string> o)
    {
        string file = Req(o, "file");
        string version = Req(o, "version");
        string outPath = Req(o, "out");
        string? section = ChangelogExtractor.Extract(File.ReadAllText(file, Encoding.UTF8), version);
        if (section is null)
        {
            Console.Error.WriteLine($"FEHLER: Kein Abschnitt für Version {version} in {file}.");
            return 1;
        }
        WriteFileAtomic(outPath, new UTF8Encoding(false).GetBytes(section + "\n"));
        Console.WriteLine($"Changelog-Abschnitt {ManifestFormat.NormalizeVersion(version)} geschrieben: {Path.GetFullPath(outPath)}");
        return 0;
    }

    // ------------------------------------------------------------------ helpers
    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal) || a.Length < 3)
                throw new ArgumentException($"Unerwartetes Argument '{a}'.");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Option '{a}' braucht einen Wert.");
            if (!d.TryAdd(a[2..], args[++i]))
                throw new ArgumentException($"Option '{a}' mehrfach angegeben.");
        }
        return d;
    }

    private static string Req(Dictionary<string, string> o, string name) =>
        o.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw new UsageException($"Option --{name} fehlt.");

    private static void WriteFileAtomic(string path, byte[] bytes)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = full + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, full, overwrite: true);
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine("FEHLER: " + message);
        Console.Error.WriteLine("Hilfe: ManifestSigner --help");
        return 2;
    }

    private sealed class UsageException(string message) : Exception(message);
}
