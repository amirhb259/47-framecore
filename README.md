# 47 ZENKAI BOOSTER

[![CI](https://github.com/amirhb259/47-zenkai-booster/actions/workflows/ci.yml/badge.svg)](https://github.com/amirhb259/47-zenkai-booster/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/amirhb259/47-zenkai-booster?label=Version&color=E10600)](https://github.com/amirhb259/47-zenkai-booster/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/amirhb259/47-zenkai-booster/total?color=7A0010)](https://github.com/amirhb259/47-zenkai-booster/releases)

Adaptiver Leistungs-Booster für **nanos world / Zenkai RP** (Unreal Engine 5) unter Windows 10/11 – abgestimmt auf
Ryzen 7 7800X3D + Radeon RX 9070 XT, funktioniert aber auf jedem x64-System.

Statt pauschaler „Tweaks“ **misst** der Booster, was dein Spiel tatsächlich bremst, probiert gezielte Gegenmaßnahmen aus
und behält nur, was nachweislich mehr FPS oder bessere 1 % Lows bringt (ohne FPS-Messung: messbar weniger
Scheduler-Wartezeit bzw. Verdrängung der Spiel-Threads, siehe unten). Jede Änderung wird vorab protokolliert und
zuverlässig zurückgesetzt – auch nach einem Absturz.

---

## Download

| Datei | Link (immer die neueste Version) |
|---|---|
| **Installer** (empfohlen) | [47ZenkaiBooster-Setup-x64.exe](https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Setup-x64.exe) |
| Portable (ZIP) | [47ZenkaiBooster-Portable-x64.zip](https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Portable-x64.zip) |
| Prüfsummen | [SHA256SUMS.txt](https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/SHA256SUMS.txt) |
| Alle Versionen & Changelog | [Releases](https://github.com/amirhb259/47-zenkai-booster/releases) · [CHANGELOG.md](CHANGELOG.md) |

**Voraussetzungen:** Windows 10 Version 2004 (Build 19041) oder neuer bzw. Windows 11, 64 Bit. Eine .NET-Installation
ist nicht nötig (die Laufzeit ist enthalten). Für den Boost selbst sind Administratorrechte nötig (UAC-Abfrage).

## Installation

1. `47ZenkaiBooster-Setup-x64.exe` starten.
2. Installationsmodus wählen:
   - **Für alle Benutzer** (Standard, `C:\Program Files\47 ZENKAI BOOSTER`, Administratorrechte).
   - **Nur für mich** (`%LOCALAPPDATA%\Programs\47 ZENKAI BOOSTER`, keine Administratorrechte für Installation und Updates).
3. Optional Desktop-Verknüpfung, fertig.

Unbeaufsichtigte Installation (z. B. für Skripte):

```powershell
.\47ZenkaiBooster-Setup-x64.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART              # für alle Benutzer (Admin)
.\47ZenkaiBooster-Setup-x64.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER # nur aktueller Benutzer
```

**Portable:** ZIP entpacken und `47ZenkaiBooster.exe` starten. Die portable Version prüft auf Updates, installiert sie
aber nicht selbst – lade dann einfach die neue ZIP herunter.

> **SmartScreen:** Ist ein Release nicht mit einem Code-Signing-Zertifikat signiert, zeigt Windows beim ersten Start
> „Der Computer wurde durch Windows geschützt“. Über *Weitere Informationen → Trotzdem ausführen* geht es weiter. Die
> Echtheit lässt sich unabhängig davon prüfen:
> `Get-FileHash .\47ZenkaiBooster-Setup-x64.exe -Algorithm SHA256` muss mit `SHA256SUMS.txt` übereinstimmen.

## So funktioniert es

1. App starten – sie wartet auf `NanosWorld-Win64-Shipping.exe`.
2. Sobald das Spiel läuft: **Vorab-Diagnose** – welche GPU rendert das Spiel (iGPU-Falle), Windows-Grafikeinstellung,
   Energieplan, Radeon Chill / FPS-Limit im Treiber. Kritisches lässt sich per Klick beheben.
3. **START** → Warnhinweis bestätigen → UAC → die App startet mit Adminrechten neu und beginnt den Boost.
4. Im Dashboard siehst du live FPS, Frametimes, 1 %/0,1 % Lows, CPU/GPU-Last, Temperaturen, die Engpass-Analyse und
   die Arbeit der **Adaptive Core Engine**. FPS-Overlay im Spiel ein/aus: Schalter im Dashboard oder `Strg+O` im
   Booster-Fenster (kein globaler Hotkey – solange das Spiel den Fokus hat, kommt `Strg+O` beim Spiel an).
5. Spiel beenden oder **BOOST BEENDEN & WIEDERHERSTELLEN** → alles wird zurückgesetzt.

### Adaptive Core Engine

- **Messen:** In kurzen Kernel-ETW-Fenstern (je ca. 3 s, danach Pause – kaum Eigenlast) wertet die Engine den
  Windows-Scheduler aus: Context Switches der Spiel-Threads, unfreiwillige Verdrängungen durch andere Prozesse,
  Ready-Latenz (p50/p99), DPC/ISR-Zeit je Treiber und je CPU sowie die Prozesse, die dem Spiel Rechenzeit wegnehmen.
- **Ausprobieren (A/B/A):** 15 s Basislinie → Maßnahme anwenden → 15 s Testphase → Maßnahme zurücknehmen → 10 s
  Kontrolle. Behalten wird nur, wenn **Ø FPS ≥ +2 %** (1 % Low nicht schlechter als −1 %) oder **1 % Low ≥ +4 %**
  (Ø FPS nicht schlechter als −1 %) und die Kontrollmessung ohne Maßnahme wieder auf das Ausgangsniveau fällt. Messungen
  mit Ladebildschirm, Rucklern über 250 ms, zu wenig Frames oder Spiel im Hintergrund zählen nicht.
- **Ersatzregel ohne FPS-Daten:** Liefert die Frame-Messung keine Werte, entscheidet die Engine (nur wenn die
  Kernel-ETW-Messung verfügbar ist) anhand der Scheduler-Messwerte der Spiel-Threads – gleicher A/B/A-Ablauf, niedriger
  ist besser.
  Behalten wird nur, wenn die **Ready-Latenz p99 ≥ 10 % sinkt** (Verdrängungen durch andere Prozesse höchstens +5 %)
  oder die **Verdrängungen ≥ 10 % sinken** (Ready-Latenz p99 höchstens +5 %) und die Kontrollmessung wieder zum
  Ausgangsniveau zurückfällt. Messungen mit Spiel im Hintergrund zählen auch hier nicht. Diese Regel belegt weniger
  Wartezeit des Spiels auf die CPU, aber keinen direkten FPS-Gewinn.
- **Maßnahmen:** Energieplan Höchstleistung, Spielpriorität „Höher als normal“, High-QoS für das Spiel, EcoQoS +
  niedrigere Priorität für konkurrierende Hintergrundprozesse (`DeprioritizeBackgroundProcesses`, Standard an),
  Hintergrundprozesse per CPU Sets auf wenige Kerne begrenzen (nur mit `UseCpuSetsForBackground`, Standard aus).
- **Nachprüfen:** Behaltene Änderungen werden alle 10 Minuten erneut geprüft und zurückgenommen, wenn sie nicht mehr helfen.

## Updates

- Die App prüft 10 Sekunden nach dem Start und danach alle 6 Stunden über die GitHub-Releases-API, ob es eine neue
  Version gibt. Ein **pulsierender roter Punkt** am Update-Symbol oben rechts zeigt ein verfügbares Update an; unten
  steht die installierte Version.
- Klick auf das Symbol öffnet das Update-Fenster mit Changelog. **Installiert wird erst nach „Jetzt installieren“.**
- Ablauf: Download mit Fortschritt, Geschwindigkeit und Restzeit → Signatur- und Hash-Prüfung → laufender Boost wird
  zurückgesetzt → Installation → Neustart der App. Startet die neue Version nicht sauber, wird automatisch die
  vorherige Version wiederhergestellt (Rollback).
- Jedes Update ist kryptografisch signiert (ECDSA P-256) – Details in [SECURITY.md](SECURITY.md).

## Was geändert wird – und was nie

| Bereich | Maßnahme | Wann | Schnittstelle |
|---|---|---|---|
| GPU-Treiber | Radeon Chill aus (falls aktiv – Chill begrenzt die FPS) | ab Boost-Start | AMD ADLX |
| Dienste | Hintergrund-Downloads/Indexierung anhalten (Windows Update, BITS, Übermittlungsoptimierung, Suche …; Liste in `config.json`), Starttyp bleibt unverändert | ab Boost-Start | Service Control Manager |
| Energie | Höchstleistungsplan, min./max. Prozessorleistung 100 % (nur Netzbetrieb) | nur wenn messbar besser | `PowerSetActiveScheme`, `PowerWriteACValueIndex` |
| Spiel-CPU | Priorität „Höher als normal“, High-QoS für Prozess und Threads | nur wenn messbar besser | `SetPriorityClass`, `SetProcessInformation`/`SetThreadInformation` |
| OneDrive | Beenden während der Sitzung, danach Neustart ohne Administratorrechte (nur mit `CloseOneDriveDuringSession`, Standard aus) | ab Boost-Start | Desktop-Shell (`OneDrive.exe /shutdown`) |
| Hintergrund | EcoQoS + „Niedriger als normal“ bzw. (optional) CPU Sets für Prozesse, die dem Spiel Rechenzeit wegnehmen | nur wenn messbar besser | `SetProcessInformation`, `SetProcessDefaultCpuSets` |
| Messung | Frametimes (DXGI-Present-Events wie PresentMon), Scheduler/DPC/ISR (Kernel-ETW), CPU/GPU-Telemetrie | während des Boosts | ETW, PDH, ADLX |

**Dauerhaft nur auf ausdrücklichen Klick:** Windows-Grafikeinstellung „Hohe Leistung“ für das Spiel (dasselbe wie
*Einstellungen → System → Anzeige → Grafik*). Das Original wird gesichert und bei der Deinstallation
automatisch wiederhergestellt (jederzeit auch manuell in den Windows-Grafikeinstellungen änderbar).

**Nie:** Echtzeit-Priorität, Übertakten/Undervolting/Power-Limits, Kernel-Treiber oder Kernel-Patches, Änderungen an
Dienst-Starttypen, Eingriffe in Anti-Cheat, Windows Defender oder System-Kernprozesse, die CPU-Affinität des Spiels.

**Zurücksetzen:** Jede Änderung steht **vor** dem Anwenden in `%LOCALAPPDATA%\47ZenkaiBooster\journal.json`. Beim
Beenden des Boosts, durch einen Watchdog-Prozess nach einem Absturz, beim nächsten App-Start und bei der Deinstallation
wird alles wiederhergestellt.

### Dateien

| Pfad (`%LOCALAPPDATA%\47ZenkaiBooster\…`) | Inhalt |
|---|---|
| `logs\` | Protokolle (14 Tage) |
| `sessions\` | Messdaten je Boost als CSV |
| `config.json` | Einstellungen |
| `journal.json` | offene Systemänderungen (leer, wenn nichts aktiv ist) |
| `updates\`, `rollback\`, `update-helper\` | Update-Downloads, Sicherung der Vorversion und temporäre Kopie des Update-Helfers (werden bei der Deinstallation gelöscht) |

**Deinstallation:** über *Einstellungen → Apps*. Läuft der Booster noch, wirst du gebeten, ihn zuerst zu schließen.
Vorher werden alle offenen Änderungen zurückgesetzt (bei einer Installation „Nur für mich“ fragt Windows dafür nur dann
nach Administratorrechten, wenn tatsächlich noch Änderungen offen sind). Logs, Einstellungen
und Journal bleiben erhalten; den Ordner oben kannst du danach von Hand löschen.

## Realistische Erwartungen

Auf einem 7800X3D + RX 9070 XT bringen Systemmaßnahmen typischerweise **wenige Prozent** und vor allem **stabilere
Frametimes** – oft auch gar nichts, dann behält die Adaptive Core Engine auch nichts bei. Sehr niedrige FPS (z. B. 20)
haben fast immer eine konkrete Ursache, die die Diagnose sichtbar macht:

- **Spiel rendert auf der iGPU** (Ryzen-Grafik statt RX 9070 XT) → Diagnose „kritisch“, Fix per Klick, Spiel neu starten.
- **Game-Thread-Limit** (Server-Skripte/Lua, viele Entities, große RP-Maps) → GPU-Auslastung niedrig, ein Kern voll.
  Dann limitiert der Server bzw. die Map, nicht dein PC.
- **FPS-Limit** im Treiber (FRTC/Chill) oder VSync bei niedriger Bildwiederholrate.
- **GPU-Limit** (Auflösung, Lumen/Nanite-Qualität) → GPU ≥ 92 %: Grafikeinstellungen oder FSR anpassen.

---

## Externe Download-Schnittstelle

Für Webseiten, Launcher und Skripte gibt es stabile Adressen und ein signiertes, maschinenlesbares Manifest.

### Stabile Links

Immer die neueste stabile Version (Vorabversionen sind ausgenommen):

```
https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Setup-x64.exe
https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Portable-x64.zip
https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/update-manifest.json
https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/update-manifest.json.sig
https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/SHA256SUMS.txt
```

Eine bestimmte Version: `https://github.com/amirhb259/47-zenkai-booster/releases/download/v<VERSION>/<Dateiname>`
(z. B. `…/download/v2.0.0/47ZenkaiBooster-Setup-x64.exe`). Releases werden nie überschrieben – eine Version hat für
immer dieselben Dateien.

### Releases-API

```http
GET https://api.github.com/repos/amirhb259/47-zenkai-booster/releases/latest
Accept: application/vnd.github+json
X-GitHub-Api-Version: 2022-11-28
User-Agent: <dein-programm>/<version>
```

Relevante Felder: `tag_name` (`v2.0.0`), `html_url`, `published_at`, `body` (Changelog, Markdown) und
`assets[]` mit `name`, `size`, `browser_download_url`. Alle Versionen: `GET /repos/amirhb259/47-zenkai-booster/releases`.
Ohne Token gilt ein Limit von 60 Anfragen pro Stunde und IP – Antworten mit `ETag` zwischenspeichern und mit
`If-None-Match` erneut anfragen (eine `304`-Antwort zählt nicht gegen das Limit). Für die reine Versionsprüfung reicht
auch `update-manifest.json` über den stabilen Link (kein API-Limit).

### Manifest-Format (`update-manifest.json`)

UTF-8 ohne BOM, LF-Zeilenenden, Feldnamen exakt so:

```json
{
  "version": "2.0.0",
  "publishedAt": "2026-11-28T12:00:00Z",
  "channel": "stable",
  "installer": {
    "name": "47ZenkaiBooster-Setup-x64.exe",
    "url": "https://github.com/amirhb259/47-zenkai-booster/releases/download/v2.0.0/47ZenkaiBooster-Setup-x64.exe",
    "size": 61465425,
    "sha256": "4fd4ae870ea5563b3fbec41063cdedca42184eaac49fbbae2a8ffb5654e9f8ea"
  },
  "changelog": "### Neu\n- …",
  "minimumVersion": null
}
```

| Feld | Bedeutung |
|---|---|
| `version` | SemVer ohne „v“ (`2.1.0`, `2.2.0-beta.1`) |
| `publishedAt` | Zeitpunkt der Erstellung, ISO 8601 UTC |
| `channel` | `stable` oder `beta` (Vorabversion) |
| `installer.url` | versionierte HTTPS-URL des Installers auf GitHub |
| `installer.size` / `installer.sha256` | Größe in Bytes / SHA-256 (Hex, Kleinbuchstaben) – nach dem Download prüfen |
| `changelog` | Changelog-Abschnitt dieser Version (Markdown) |
| `minimumVersion` | reserviert für Mindestversionen, sonst `null` |

### Signatur (`update-manifest.json.sig`)

Base64 einer **ECDSA-P-256/SHA-256-Signatur im DER-Format** (RFC 3279) über die **exakten Bytes** der Manifest-Datei.
Öffentlicher Schlüssel (SubjectPublicKeyInfo, Base64):

```
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==
```

Die Datei nie umformatieren oder neu speichern, bevor die Signatur geprüft ist – schon andere Zeilenenden machen sie
ungültig. Erst Signatur prüfen, dann parsen, dann den Installer laden und Größe + SHA-256 vergleichen.

#### Prüfung in C# (.NET 6 oder neuer)

```csharp
using System.Security.Cryptography;
using System.Text.Json;

public static class ZenkaiRelease
{
    public const string LatestBase = "https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/";
    public const string PublicKeySpki =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==";

    /// <summary>ECDSA P-256 / SHA-256, Signatur = Base64(DER) über die exakten Bytes der Manifest-Datei.</summary>
    public static bool VerifyManifest(byte[] manifest, string signatureBase64, string publicKeySpki = PublicKeySpki)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpki), out _);
            if (ecdsa.KeySize != 256) return false;
            return ecdsa.VerifyData(manifest, Convert.FromBase64String(signatureBase64.Trim()),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (FormatException) { return false; }
        catch (CryptographicException) { return false; }
    }

    /// <returns>Pfad des geprüften Installers.</returns>
    public static async Task<string> DownloadVerifiedInstallerAsync(HttpClient http, string targetDir,
        string baseUrl = LatestBase, string publicKeySpki = PublicKeySpki, CancellationToken ct = default)
    {
        byte[] manifest = await http.GetByteArrayAsync(baseUrl + "update-manifest.json", ct);
        string signature = await http.GetStringAsync(baseUrl + "update-manifest.json.sig", ct);
        if (!VerifyManifest(manifest, signature, publicKeySpki))
            throw new CryptographicException("Signatur des Update-Manifests ist ungültig.");

        using var doc = JsonDocument.Parse(manifest);
        var installer = doc.RootElement.GetProperty("installer");
        string name = Path.GetFileName(installer.GetProperty("name").GetString()!);
        string url = installer.GetProperty("url").GetString()!;
        long size = installer.GetProperty("size").GetInt64();
        string sha256 = installer.GetProperty("sha256").GetString()!;

        Directory.CreateDirectory(targetDir);
        string path = Path.Combine(targetDir, name);
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
            }
            string actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (total == size && actual == sha256) return path;
        }
        File.Delete(path);
        throw new CryptographicException("Installer passt nicht zum signierten Manifest (Größe/SHA-256).");
    }
}

// Aufruf:
// using var http = new HttpClient();
// http.DefaultRequestHeaders.UserAgent.ParseAdd("MeinLauncher/1.0");
// string setup = await ZenkaiRelease.DownloadVerifiedInstallerAsync(http, Path.Combine(Path.GetTempPath(), "47zb"));
```

#### Prüfung in PowerShell (Windows PowerShell 5.1 und PowerShell 7+)

Ohne Zusatzmodule. Die Signatur wird von DER in das von `ECDsa.VerifyData` erwartete r‖s-Format umgewandelt, damit das
Skript auch unter .NET Framework läuft; die Meldungen sind bewusst ohne Umlaute (funktioniert in jeder Dateikodierung).

```powershell
param([string]$BaseUrl = 'https://github.com/amirhb259/47-zenkai-booster/releases/latest/download',
      [string]$OutDir = (Join-Path ([IO.Path]::GetTempPath()) '47ZenkaiBooster-download'))
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$PublicKeySpki = 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ=='

function Test-ManifestSignature([byte[]]$Manifest, [string]$SignatureBase64, [string]$Spki) {
    # P-256-SubjectPublicKeyInfo = fester 27-Byte-Header + 0x04 + X(32) + Y(32)
    $key = [Convert]::FromBase64String($Spki)
    $header = '3059301306072A8648CE3D020106082A8648CE3D03010703420004'
    if ($key.Length -ne 91 -or [BitConverter]::ToString($key, 0, 27).Replace('-', '') -ne $header) { throw 'Kein P-256-Schluessel.' }
    $p = [Security.Cryptography.ECParameters]::new()
    $p.Curve = [Security.Cryptography.ECCurve]::CreateFromValue('1.2.840.10045.3.1.7')
    $q = [Security.Cryptography.ECPoint]::new()
    $q.X = [byte[]]$key[27..58]; $q.Y = [byte[]]$key[59..90]; $p.Q = $q
    $ecdsa = [Security.Cryptography.ECDsa]::Create($p)
    # DER SEQUENCE { INTEGER r, INTEGER s } -> r||s (je 32 Byte)
    $der = [Convert]::FromBase64String($SignatureBase64.Trim())
    if ($der.Length -lt 8 -or $der[0] -ne 0x30) { return $false }
    $i = 2; if ($der[1] -band 0x80) { $i = 2 + ($der[1] -band 0x7F) }
    $raw = [byte[]]::new(64)
    foreach ($slot in 0, 1) {
        if ($der[$i] -ne 0x02) { return $false }
        $len = $der[$i + 1]; $int = [byte[]]$der[($i + 2)..($i + 1 + $len)]; $i += 2 + $len
        $start = 0; while ($int.Length - $start -gt 32 -and $int[$start] -eq 0) { $start++ }
        $n = $int.Length - $start; if ($n -gt 32) { return $false }
        [Array]::Copy($int, $start, $raw, $slot * 32 + (32 - $n), $n)
    }
    return $ecdsa.VerifyData($Manifest, $raw, [Security.Cryptography.HashAlgorithmName]::SHA256)
}

New-Item -ItemType Directory -Force $OutDir | Out-Null
$manifestPath = Join-Path $OutDir 'update-manifest.json'
Invoke-WebRequest "$BaseUrl/update-manifest.json" -OutFile $manifestPath -UseBasicParsing
Invoke-WebRequest "$BaseUrl/update-manifest.json.sig" -OutFile "$manifestPath.sig" -UseBasicParsing
$bytes = [IO.File]::ReadAllBytes($manifestPath)
if (-not (Test-ManifestSignature $bytes ([IO.File]::ReadAllText("$manifestPath.sig")) $PublicKeySpki)) { throw 'Signatur des Update-Manifests ist UNGUELTIG.' }

$m = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
$installer = Join-Path $OutDir $m.installer.name
Invoke-WebRequest $m.installer.url -OutFile $installer -UseBasicParsing
$hash = (Get-FileHash $installer -Algorithm SHA256).Hash.ToLowerInvariant()
if ($hash -ne $m.installer.sha256 -or (Get-Item $installer).Length -ne $m.installer.size) {
    Remove-Item $installer -Force; throw 'Installer passt nicht zum signierten Manifest.'
}
"OK: 47 ZENKAI BOOSTER $($m.version) geprueft -> $installer"
```

Zusätzlich lassen sich die Dateien eines Releases mit `SHA256SUMS.txt` prüfen
(`sha256sum -c SHA256SUMS.txt` bzw. `Get-FileHash -Algorithm SHA256`).

---

## Aus dem Quellcode bauen

Voraussetzungen: Windows 10/11 x64, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (die Version legt
`global.json` fest), für den Installer [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
dotnet build ZenkaiBooster.sln -c Release
dotnet test  ZenkaiBooster.sln -c Release

# eigenständige Version (ohne installierte .NET-Laufzeit) nach artifacts\publish
dotnet publish src\ZenkaiBooster\ZenkaiBooster.csproj -c Release -r win-x64 --self-contained true -o artifacts\publish

# Installer nach artifacts\installer
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DAppVersion=2.0.0 "/DSourceDir=$PWD\artifacts\publish" "/O$PWD\artifacts\installer" installer\ZenkaiBooster.iss
```

Die Versionsnummer steht einzig in `Directory.Build.props` und wird von App, Installer und Update-Manifest übernommen.

### Release veröffentlichen (Maintainer)

1. Version in `Directory.Build.props` erhöhen und einen Abschnitt `## [x.y.z] – Datum` in `CHANGELOG.md` anlegen.
2. Committen und Tag pushen: `git tag v2.0.1 && git push origin v2.0.1` – oder den Workflow **Release** manuell mit der
   Version starten.
3. GitHub Actions testet, baut die eigenständige Version, signiert optional per Authenticode, erstellt Installer,
   Portable-ZIP und `SHA256SUMS.txt`, erzeugt und signiert das Update-Manifest, prüft die Signatur gegen den Schlüssel
   in der App und veröffentlicht das Release. Fehlt der Changelog-Abschnitt oder passt der Signaturschlüssel nicht,
   bricht der Workflow ab, bevor etwas veröffentlicht wird.

Benötigte Repository-Secrets: `UPDATE_SIGNING_KEY` (Pflicht, siehe [SECURITY.md](SECURITY.md)); optional
`CODESIGN_PFX_BASE64` + `CODESIGN_PASSWORD` für Authenticode.

### Projektstruktur

```
src/ZenkaiBooster/        App (WPF, .NET 8): Core, Engine, Adaptive, Optimization, Monitoring, Gpu, Update, UI
tests/ZenkaiBooster.Tests xUnit-Tests (Journal, Wiederherstellung, Frame-Statistik, Experiment-Entscheidung, Updates)
tools/ManifestSigner/     erstellt, signiert und prüft das Update-Manifest
installer/                Inno-Setup-Skript und Signier-Hilfe
.github/workflows/        CI (Build + Tests + Installer-Smoke-Test) und Release
docs/                     Architektur und Modulverträge
```

Architektur: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md), [docs/ARCHITECTURE-v2.md](docs/ARCHITECTURE-v2.md) ·
Sicherheit: [SECURITY.md](SECURITY.md) · Änderungen: [CHANGELOG.md](CHANGELOG.md)
