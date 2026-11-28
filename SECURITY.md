# Sicherheit

47 ZENKAI BOOSTER läuft während eines Boosts mit Administratorrechten und installiert Updates selbstständig (nach
deiner Zustimmung). Deshalb nehmen wir Sicherheitsprobleme sehr ernst.

## Unterstützte Versionen

| Version | Sicherheitsupdates |
|---|---|
| 2.x | ✅ |
| 1.x | ❌ – bitte auf die aktuelle Version aktualisieren |

## Schwachstelle melden

**Bitte keine öffentlichen Issues für Sicherheitslücken.** Melde sie vertraulich über
[GitHub Private Vulnerability Reporting](https://github.com/amirhb259/47-zenkai-booster/security/advisories/new)
(Repository → *Security* → *Report a vulnerability*).

Hilfreich sind: betroffene Version (`vX.Y.Z` unten im Fenster), Windows-Build, Schritte zur Reproduktion, erwartetes und
tatsächliches Verhalten, gegebenenfalls Auszüge aus `%LOCALAPPDATA%\47ZenkaiBooster\logs` (bitte persönliche Daten
entfernen).

Ablauf: Eingangsbestätigung innerhalb von 72 Stunden, erste Einschätzung innerhalb von 7 Tagen. Bestätigte Lücken werden
mit einem neuen Release behoben und anschließend in einem GitHub Security Advisory beschrieben. Auf Wunsch wirst du dort
genannt.

Im Fokus stehen insbesondere: Umgehung der Update-Signaturprüfung, Rechteausweitung über die App, den Watchdog oder den
Update-Helfer, nicht zurückgesetzte Systemänderungen, Eingriffe in Prozesse, die laut Konfiguration nie angefasst werden
dürfen.

## Wie Updates abgesichert sind

```
GitHub Release ──► update-manifest.json      (Version, Installer-URL, Größe, SHA-256, Changelog)
               ──► update-manifest.json.sig  (ECDSA-P-256-Signatur über die exakten Manifest-Bytes)
               ──► 47ZenkaiBooster-Setup-x64.exe
```

1. **Vertrauensanker:** Der öffentliche Schlüssel ist fest in der App kompiliert
   (`src/ZenkaiBooster/Update/ManifestVerifier.cs`, `ManifestVerifier.PublicKeySpki`, SubjectPublicKeyInfo Base64):

   ```
   MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==
   ```

2. **Signatur:** ECDSA mit Kurve P-256 und SHA-256. Die `.sig`-Datei enthält Base64 der DER-kodierten Signatur
   (`SEQUENCE { INTEGER r, INTEGER s }`, RFC 3279) über **die exakten Bytes** von `update-manifest.json`
   (UTF-8 ohne BOM, LF-Zeilenenden). Jede Änderung am Manifest – auch an Leerzeichen oder Zeilenenden – macht die
   Signatur ungültig.
3. **Prüfkette in der App:** Releases-API abfragen → Manifest und Signatur laden → **Signatur prüfen** → Manifest
   parsen → nur wenn die Version neuer ist, wird das Update angeboten. Der Installer wird ausschließlich per HTTPS von
   `github.com`, `objects.githubusercontent.com` oder `release-assets.githubusercontent.com` geladen, Größe und SHA-256
   werden beim Download fortlaufend geprüft; bei Abweichung wird die Datei gelöscht. Unmittelbar vor der Installation
   prüft der Update-Helfer den Hash erneut.
4. **Zustimmung und Rollback:** Installiert wird erst nach einem Klick auf „Jetzt installieren“. Vorher wird ein aktiver
   Boost vollständig zurückgesetzt. Der Update-Helfer sichert die bisherige Installation und stellt sie wieder her, wenn
   die Installation fehlschlägt oder die neue Version nicht innerhalb von 45 Sekunden sauber startet.
5. **Keine Zugangsdaten in der App:** Die App nutzt die öffentliche, nicht authentifizierte GitHub-API (60 Anfragen pro
   Stunde und IP). Es sind weder Tokens noch private Schlüssel eingebettet.

### Signaturschlüssel (für Maintainer)

- Erzeugen (offline, außerhalb des Repositorys):
  `dotnet run --project tools/ManifestSigner -- keygen --out-dir <sicherer Ordner>`
  → `signing-key.pem` (privat) und `public-key.txt` (SPKI Base64).
- Der private Schlüssel wird **nur** als GitHub-Actions-Secret `UPDATE_SIGNING_KEY` hinterlegt (PEM-Inhalt) und
  zusätzlich offline gesichert. `ManifestSigner sign` liest ihn ausschließlich aus dieser Umgebungsvariable; es gibt
  absichtlich keine Option, ihn aus einer Datei zu lesen. `*.pem`, `*.key`, `*.pfx` sind in `.gitignore`.
- Der Release-Workflow prüft jede erzeugte Signatur gegen den Schlüssel in `ManifestVerifier.cs` und bricht ab, wenn
  Secret und Vertrauensanker nicht zusammenpassen – ein Release, das die App ablehnen würde, wird nie veröffentlicht.
- **Kompromittierter Schlüssel:** Secret sofort löschen, betroffene Releases zurückziehen, neues Schlüsselpaar erzeugen,
  den neuen öffentlichen Schlüssel in `ManifestVerifier.cs` eintragen und eine neue Version veröffentlichen. Bereits
  installierte Versionen vertrauen nur dem alten Schlüssel – diese neue Version muss deshalb einmalig manuell installiert
  werden. Im Advisory darauf hinweisen.

### Code-Signatur (Authenticode)

Sind die Secrets `CODESIGN_PFX_BASE64` und `CODESIGN_PASSWORD` hinterlegt, signiert der Release-Workflow die App, den
Installer und den Deinstaller (SHA-256, RFC-3161-Zeitstempel). Ohne Zertifikat bleiben die Dateien unsigniert und
Windows SmartScreen zeigt beim ersten Start eine Warnung. Die Integrität ist trotzdem über das signierte Manifest und
`SHA256SUMS.txt` überprüfbar (siehe README).

## Was die App mit Administratorrechten tut – und was nie

- Jede Systemänderung wird **vor** dem Anwenden in ein Journal geschrieben (`%LOCALAPPDATA%\47ZenkaiBooster\journal.json`)
  und beim Beenden, durch den Watchdog-Prozess nach einem Absturz, beim nächsten Start oder bei der Deinstallation
  zurückgesetzt.
- Nur dokumentierte Windows- und AMD-Schnittstellen. **Keine** Kernel-Treiber, keine Echtzeit-Priorität, kein
  Übertakten/Undervolting/Power-Limit, keine Änderung von Dienst-Starttypen, keine Eingriffe in Anti-Cheat,
  Windows Defender oder System-Kernprozesse.
- Kernel-ETW wird nur lesend in kurzen Messfenstern genutzt (eigene Sitzung `47ZenkaiBooster-Kernel`).
