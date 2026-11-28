using System.Security.Cryptography;
using System.Text;

namespace ZenkaiBooster.Tools.ManifestSigner;

/// <summary>
/// Reads the trusted release keys straight from the app's source (<c>src/ZenkaiBooster/Update/ManifestVerifier.cs</c>),
/// so the release workflow verifies every signature against exactly the keys the shipped updater accepts.
/// <para>
/// Expected shape (comments and whitespace anywhere are fine):
/// <code>private static readonly string[] TrustedPublicKeySpkis = { "MFkw…", "MFkw…", };</code>
/// The source is tokenised (comments, regular and verbatim strings, char literals), the declaration must occur exactly
/// once, and its initializer may contain nothing but plain string literals separated by commas – no concatenation,
/// constants or escapes. Every entry must be a distinct, well-formed P-256 SubjectPublicKeyInfo. Anything else fails
/// with a <see cref="FormatException"/> instead of silently extracting the wrong keys.
/// </para>
/// </summary>
public static class TrustAnchorSource
{
    /// <summary>Name of the key array in ManifestVerifier.cs.</summary>
    public const string ArrayName = "TrustedPublicKeySpkis";

    private const int MaxKeys = 16;

    /// <summary>Extracts the ordered key list. Throws <see cref="FormatException"/> (German message).</summary>
    public static IReadOnlyList<string> ExtractTrustedKeys(string csharpSource)
    {
        ArgumentNullException.ThrowIfNull(csharpSource);
        var tokens = Tokenize(csharpSource);

        int start = -1;
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Identifier && tokens[i].Text == ArrayName && tokens[i + 1].Text == "=")
            {
                if (start >= 0) throw new FormatException($"'{ArrayName}' wird mehrfach zugewiesen.");
                start = i + 2;
            }
        }
        if (start < 0) throw new FormatException($"Deklaration von '{ArrayName}' nicht gefunden.");

        int p = start;
        // Optional "new string[]" / "new[]" before the initializer.
        if (Is(tokens, p, "new"))
        {
            p++;
            if (Is(tokens, p, "string")) p++;
            if (!Is(tokens, p, "[") || !Is(tokens, p + 1, "]"))
                throw new FormatException($"'{ArrayName}': unerwartete Initialisierung.");
            p += 2;
        }
        if (!Is(tokens, p, "{")) throw new FormatException($"'{ArrayName}': '{{' erwartet.");
        p++;

        var keys = new List<string>();
        while (true)
        {
            if (p >= tokens.Count) throw new FormatException($"'{ArrayName}': Initialisierung nicht abgeschlossen.");
            var t = tokens[p];
            if (t.Text == "}" && t.Kind == TokenKind.Punctuation) { p++; break; }
            if (t.Kind != TokenKind.PlainString)
                throw new FormatException($"'{ArrayName}' darf nur einfache String-Literale enthalten (gefunden: '{t.Text}').");
            keys.Add(t.Text);
            p++;
            if (Is(tokens, p, ",")) { p++; continue; }
            if (Is(tokens, p, "}")) { p++; break; }
            throw new FormatException($"'{ArrayName}': ',' oder '}}' nach einem Schlüssel erwartet.");
        }
        if (!Is(tokens, p, ";")) throw new FormatException($"'{ArrayName}': ';' nach der Initialisierung erwartet.");

        if (keys.Count == 0) throw new FormatException($"'{ArrayName}' enthält keinen Schlüssel.");
        if (keys.Count > MaxKeys) throw new FormatException($"'{ArrayName}' enthält mehr als {MaxKeys} Schlüssel.");
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
            throw new FormatException($"'{ArrayName}' enthält einen Schlüssel doppelt.");
        for (int i = 0; i < keys.Count; i++)
        {
            if (!IsP256Spki(keys[i]))
                throw new FormatException($"Schlüssel {i + 1} in '{ArrayName}' ist kein gültiger ECDSA-P-256-Schlüssel (SPKI Base64).");
        }
        return keys.AsReadOnly();
    }

    private static bool Is(List<Token> tokens, int i, string text) =>
        i < tokens.Count && tokens[i].Kind != TokenKind.PlainString && tokens[i].Kind != TokenKind.OtherLiteral && tokens[i].Text == text;

    private static bool IsP256Spki(string base64)
    {
        try
        {
            byte[] spki = Convert.FromBase64String(base64);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out int read);
            if (read != spki.Length) return false;
            var p = key.ExportParameters(false);
            return p.Curve.Oid?.Value == "1.2.840.10045.3.1.7" || p.Curve.Oid?.FriendlyName is "nistP256" or "ECDSA_P256" or "secp256r1";
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ minimal C# tokenizer

    private enum TokenKind { Identifier, Punctuation, PlainString, OtherLiteral }

    private readonly record struct Token(TokenKind Kind, string Text);

    private static List<Token> Tokenize(string s)
    {
        var list = new List<Token>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c) || c == '﻿') { i++; continue; }

            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) throw new FormatException("Nicht geschlossener Blockkommentar.");
                i = end + 2;
                continue;
            }

            // String literals: optional $ / @ prefixes. Only a prefix-free literal without escapes counts as "plain".
            int prefixEnd = i;
            while (prefixEnd < s.Length && (s[prefixEnd] == '$' || s[prefixEnd] == '@') && prefixEnd - i < 2) prefixEnd++;
            if (prefixEnd < s.Length && s[prefixEnd] == '"')
            {
                string prefix = s[i..prefixEnd];
                if (prefixEnd + 2 < s.Length && s[prefixEnd + 1] == '"' && s[prefixEnd + 2] == '"')
                    throw new FormatException("Raw-String-Literale werden nicht unterstützt.");
                bool verbatim = prefix.Contains('@');
                var sb = new StringBuilder();
                bool escaped = false;
                int j = prefixEnd + 1;
                while (true)
                {
                    if (j >= s.Length) throw new FormatException("Nicht geschlossenes String-Literal.");
                    char d = s[j];
                    if (verbatim)
                    {
                        if (d == '"' && j + 1 < s.Length && s[j + 1] == '"') { sb.Append('"'); escaped = true; j += 2; continue; }
                        if (d == '"') break;
                    }
                    else
                    {
                        if (d == '\\') { escaped = true; sb.Append(d); if (j + 1 < s.Length) sb.Append(s[j + 1]); j += 2; continue; }
                        if (d == '"') break;
                        if (d == '\n') throw new FormatException("Zeilenumbruch in einem String-Literal.");
                    }
                    sb.Append(d);
                    j++;
                }
                bool plain = prefix.Length == 0 && !escaped;
                list.Add(new Token(plain ? TokenKind.PlainString : TokenKind.OtherLiteral, sb.ToString()));
                i = j + 1;
                continue;
            }

            if (c == '\'')
            {
                int j = i + 1;
                while (j < s.Length && s[j] != '\'')
                {
                    if (s[j] == '\\') j++;
                    j++;
                }
                if (j >= s.Length) throw new FormatException("Nicht geschlossenes Zeichen-Literal.");
                list.Add(new Token(TokenKind.OtherLiteral, s[i..(j + 1)]));
                i = j + 1;
                continue;
            }

            if (char.IsLetterOrDigit(c) || c == '_')
            {
                int j = i;
                while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
                list.Add(new Token(TokenKind.Identifier, s[i..j]));
                i = j;
                continue;
            }

            // Multi-character operators that start with '=' must not be mistaken for an assignment ("==", "=>").
            if (c == '=' && i + 1 < s.Length && (s[i + 1] == '=' || s[i + 1] == '>'))
            {
                list.Add(new Token(TokenKind.Punctuation, s.Substring(i, 2)));
                i += 2;
                continue;
            }
            list.Add(new Token(TokenKind.Punctuation, c.ToString()));
            i++;
        }
        return list;
    }
}
