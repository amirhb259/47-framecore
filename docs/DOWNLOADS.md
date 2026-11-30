# Stabile Download-Schnittstelle

Für Webseiten, Launcher und andere externe Integrationen. Alles hier ist öffentlich, ohne Token abrufbar und bleibt
über alle Versionen stabil.

## Stabile URLs

| Zweck | URL |
|---|---|
| Installer, neueste **stabile** Version | `https://github.com/amirhb259/47-framecore/releases/latest/download/47FrameCore-Setup-x64.exe` – funktioniert, sobald die erste stabile Version ab 2.5.1 veröffentlicht ist (siehe unten) |
| Update-Manifest der neuesten Version | `https://github.com/amirhb259/47-framecore/releases/latest/download/update-manifest.json` |
| Signatur dazu | `https://github.com/amirhb259/47-framecore/releases/latest/download/update-manifest.json.sig` |
| Bestimmte Version | `https://github.com/amirhb259/47-framecore/releases/download/v<VERSION>/<DATEINAME>` |
| Release-Übersicht | `https://github.com/amirhb259/47-framecore/releases` |
| Metadaten per API | `https://api.github.com/repos/amirhb259/47-framecore/releases/latest` |

- `/releases/latest/download/…` antwortet mit einer Weiterleitung (HTTP 302) auf die Datei der neuesten
  **stabilen** Version. Vorabversionen (`v2.1.0-beta.1`) sind nie „latest“.
- Jedes Release ab 2.5.1 enthält **genau vier Dateien**: `47FrameCore-Setup-x64.exe`, `47ZenkaiBooster-Setup-x64.exe`
  (byte-identisch, Übergangsname), `update-manifest.json`,
  `update-manifest.json.sig`. Es gibt keine weiteren Pakete (keine ZIP-Version, keine Prüfsummendatei – die Prüfsumme
  steht im signierten Manifest).
- **Umbenennung (2.5.1):** Bis 2.5.0 hieß das Projekt „47 ZENKAI BOOSTER“ (Repository `47-zenkai-booster`, das GitHub
  weiterleitet). Diese Versionen akzeptieren im signierten Manifest nur den alten Repository-Pfad und den alten
  Asset-Namen. Deshalb nennt das Manifest während der Übergangszeit `47ZenkaiBooster-Setup-x64.exe` unter
  `https://github.com/amirhb259/47-zenkai-booster/releases/download/v<VERSION>/…`; ab 2.5.1 werden beide Formen
  akzeptiert. Öffentlich verlinkt wird nur `47FrameCore-Setup-x64.exe`; der Übergangsname ist ausschließlich für den
  Updater älterer Installationen da.
- **Derzeit (Stand 2.7.0):** Die neueste *stabile* Version ist noch 2.4.0 aus der Zeit vor der Umbenennung; sie hat nur
  `47ZenkaiBooster-Setup-x64.exe`. Bis eine FRAMECORE-Version als stabil freigegeben ist, liefert der
  `latest`-Link für `47FrameCore-Setup-x64.exe` deshalb 404. Das README verlinkt so lange direkt die aktuelle
  Vorabversion: `https://github.com/amirhb259/47-framecore/releases/download/v<VERSION>/47FrameCore-Setup-x64.exe`.
- Tags haben immer die Form `v<SemVer>` (z. B. `v2.0.1`) und entsprechen exakt der Programmversion. Veröffentlichte
  Releases werden nie überschrieben; eine fehlerhafte Version wird durch eine höhere ersetzt.
- Die GitHub-API erlaubt ohne Anmeldung 60 Anfragen pro Stunde und IP. Für reine Downloads die
  `/releases/latest/download/…`-Links verwenden (zählen nicht zum API-Limit), API-Antworten mit `ETag`/`If-None-Match`
  zwischenspeichern.

## Manifest (`update-manifest.json`)

UTF-8 ohne BOM, LF-Zeilenenden, Eigenschaftsnamen exakt so geschrieben:

```json
{
  "version": "2.0.1",
  "publishedAt": "2026-11-28T18:30:00Z",
  "channel": "stable",
  "installer": {
    "name": "47FrameCore-Setup-x64.exe",
    "url": "https://github.com/amirhb259/47-framecore/releases/download/v2.0.1/47FrameCore-Setup-x64.exe",
    "size": 61465425,
    "sha256": "4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea"
  },
  "changelog": "### Neu\n- …",
  "minimumVersion": null
}
```

| Feld | Typ | Bedeutung |
|---|---|---|
| `version` | String | SemVer 2.0 ohne führendes `v`, gleich dem Tag ohne `v` |
| `publishedAt` | String | Zeitpunkt der Erstellung, ISO 8601 in UTC |
| `channel` | String | `stable` für Releases, `beta` für Vorabversionen |
| `installer.name` | String | immer `47FrameCore-Setup-x64.exe` |
| `installer.url` | String | immer exakt `https://github.com/amirhb259/47-framecore/releases/download/v{version}/47FrameCore-Setup-x64.exe` |
| `installer.size` | Zahl | Größe des Installers in Bytes |
| `installer.sha256` | String | SHA-256 des Installers, 64 Hex-Zeichen in Kleinbuchstaben |
| `changelog` | String | Versionshinweise (Markdown) aus `CHANGELOG.md` |
| `minimumVersion` | String oder `null` | ältere Installationen können nicht direkt aktualisieren und müssen das Setup manuell ausführen |

Unbekannte zusätzliche Felder müssen ignoriert werden; neue Felder werden nur ergänzt, bestehende nie umbenannt.

## Signatur prüfen

`update-manifest.json.sig` enthält Base64 einer ECDSA-Signatur (Kurve P-256, Hash SHA-256, DER-Kodierung
`SEQUENCE { INTEGER r, INTEGER s }`) über **die exakten Bytes** von `update-manifest.json`. Die Datei darf vor der
Prüfung nicht verändert werden (auch nicht Zeilenenden oder Leerzeichen).

Aktueller öffentlicher Schlüssel (SubjectPublicKeyInfo, Base64; maßgeblich ist die Liste `TrustedPublicKeySpkis` in
[`src/FrameCore/Update/ManifestVerifier.cs`](../src/FrameCore/Update/ManifestVerifier.cs)):

```
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==
```

Während einer Schlüsselrotation (siehe [SECURITY.md](../SECURITY.md)) enthält die Liste zwei Schlüssel; ein Manifest ist
gültig, wenn **einer** davon die Signatur bestätigt. Integrationen sollten die Schlüssel als Liste hinterlegen.

### Mit OpenSSL

```sh
base=https://github.com/amirhb259/47-framecore/releases/latest/download
curl -sSLO "$base/update-manifest.json"
curl -sSLO "$base/update-manifest.json.sig"

printf '%s\n' '-----BEGIN PUBLIC KEY-----' \
  'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7' \
  'Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==' \
  '-----END PUBLIC KEY-----' > framecore-release.pem
base64 -d update-manifest.json.sig > update-manifest.sig.der
openssl dgst -sha256 -verify framecore-release.pem -signature update-manifest.sig.der update-manifest.json
# Ausgabe "Verified OK" – sonst ist das Manifest nicht vertrauenswürdig.
```

### Mit .NET (5 oder neuer)

```csharp
using System.Security.Cryptography;

static bool VerifyManifest(byte[] manifestBytes, string sigFileText, IEnumerable<string> trustedSpkis)
{
    byte[] signature = Convert.FromBase64String(sigFileText.Trim());
    foreach (string spki in trustedSpkis)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki), out _);
        if (key.ExportParameters(false).Curve.Oid?.Value == "1.2.840.10045.3.1.7" && // nur P-256
            key.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            return true;
    }
    return false;
}
```

Alternativ aus einem Klon des Repositorys:
`dotnet run --project tools/ManifestSigner -- verify --manifest update-manifest.json --sig update-manifest.json.sig --trust-source src/FrameCore/Update/ManifestVerifier.cs --installer 47FrameCore-Setup-x64.exe`

## Installer prüfen

Nach erfolgreicher Signaturprüfung:

1. `installer.url` muss exakt dem oben genannten Muster mit `v{version}` entsprechen.
2. Den Installer herunterladen (nur HTTPS; Weiterleitungen gehen auf `objects.githubusercontent.com` bzw.
   `release-assets.githubusercontent.com`).
3. Größe in Bytes muss `installer.size` entsprechen, SHA-256 muss `installer.sha256` entsprechen, z. B.
   `sha256sum 47FrameCore-Setup-x64.exe` oder `Get-FileHash .\47FrameCore-Setup-x64.exe -Algorithm SHA256`.
4. Nur Versionen anbieten, die neuer sind als die bereits bekannte – nie auf eine ältere `version` zurückfallen
   (so verhält sich auch der eingebaute Updater).

Eine Authenticode-Signatur des Installers ist optional (nur wenn für das Release ein Zertifikat hinterlegt ist) und
lässt sich mit `Get-AuthenticodeSignature` anzeigen. Maßgeblich für die Integrität ist immer das signierte Manifest.

## Stille Installation

Der Installer ist ein Inno-Setup-6-Installer:

| Aufruf | Wirkung |
|---|---|
| `47FrameCore-Setup-x64.exe` | interaktiv; Standard für alle Benutzer (Administratorrechte) |
| `… /VERYSILENT /SUPPRESSMSGBOXES /NORESTART` | still für alle Benutzer |
| `… /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER` | still nur für den aktuellen Benutzer, ohne Administratorrechte |
| `… /DIR="C:\Pfad"` | Installationsordner festlegen |

Einstellungen und Protokolle unter `%LOCALAPPDATA%\47FrameCore` bleiben bei Updates und bei der Deinstallation
erhalten.
