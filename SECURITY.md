# Sicherheit

47 FRAMECORE läuft während eines Boosts mit Administratorrechten und installiert Updates selbstständig (nach
deiner Zustimmung). Deshalb nehmen wir Sicherheitsprobleme sehr ernst.

## Unterstützte Versionen

| Version | Sicherheitsupdates |
|---|---|
| 2.x | ✅ |
| 1.x | ❌ – bitte auf die aktuelle Version aktualisieren |

## Schwachstelle melden

**Bitte keine öffentlichen Issues für Sicherheitslücken.** Melde sie vertraulich über
[GitHub Private Vulnerability Reporting](https://github.com/amirhb259/47-framecore/security/advisories/new)
(Repository → *Security* → *Report a vulnerability*).

Hilfreich sind: betroffene Version (`vX.Y.Z` unten im Fenster), Windows-Build, Schritte zur Reproduktion, erwartetes und
tatsächliches Verhalten, gegebenenfalls Auszüge aus `%LOCALAPPDATA%\47FrameCore\logs` (bitte persönliche Daten
entfernen).

Ablauf: Eingangsbestätigung innerhalb von 72 Stunden, erste Einschätzung innerhalb von 7 Tagen. Bestätigte Lücken werden
mit einem neuen Release behoben und anschließend in einem GitHub Security Advisory beschrieben. Auf Wunsch wirst du dort
genannt.

Im Fokus stehen insbesondere: Umgehung der Update-Signaturprüfung, Rechteausweitung über die App, den Watchdog oder den
Update-Helfer, nicht zurückgesetzte Systemänderungen, Eingriffe in Prozesse, die laut Konfiguration nie angefasst werden
dürfen.

## Wie Updates abgesichert sind

Jedes Release enthält genau drei Dateien (stabile Namen, siehe [docs/DOWNLOADS.md](docs/DOWNLOADS.md)):

```
GitHub Release vX.Y.Z ──► update-manifest.json      (Version, Installer-URL, Größe, SHA-256, Changelog)
                      ──► update-manifest.json.sig  (ECDSA-P-256-Signatur über die exakten Manifest-Bytes)
                      ──► 47FrameCore-Setup-x64.exe
```

1. **Vertrauensanker:** Die öffentlichen Schlüssel sind fest in der App kompiliert – als geordnete Liste
   `TrustedPublicKeySpkis` in `src/FrameCore/Update/ManifestVerifier.cs` (öffentlich lesbar als
   `ManifestVerifier.TrustedPublicKeys`, SubjectPublicKeyInfo Base64, aktueller Signaturschlüssel zuerst). Ein Manifest
   ist gültig, wenn **einer** dieser Schlüssel die Signatur bestätigt. Derzeit ist genau ein Schlüssel hinterlegt:

   ```
   MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE+5ITAAwKYfOdh8rw6sxipjHyESp7Z/NrqGOCglpy7uIXfgsitetDYlECFkJfUGDdOF7VZC+AIYStrwdlnq1SQQ==
   ```

2. **Signatur:** ECDSA mit Kurve P-256 und SHA-256. Die `.sig`-Datei enthält Base64 der DER-kodierten Signatur
   (`SEQUENCE { INTEGER r, INTEGER s }`, RFC 3279) über **die exakten Bytes** von `update-manifest.json`
   (UTF-8 ohne BOM, LF-Zeilenenden). Jede Änderung am Manifest – auch an Leerzeichen oder Zeilenenden – macht die
   Signatur ungültig. Schlüssel auf anderen Kurven werden nie akzeptiert.
3. **Prüfkette in der App:** Releases-API abfragen → Manifest und Signatur laden → **Signatur prüfen** → Manifest
   parsen → **Downgrade-, Replay- und Freeze-Schutz** (siehe unten) → erst dann wird das Update angeboten. Der Installer
   wird ausschließlich per HTTPS von `github.com`, `objects.githubusercontent.com` oder
   `release-assets.githubusercontent.com` geladen (jede Weiterleitung wird geprüft), Größe und SHA-256 werden beim
   Download fortlaufend geprüft; bei Abweichung wird die Datei gelöscht. Der Update-Helfer prüft Signatur, Regeln und
   Hash vor der Installation erneut und hält den Installer bis zum Ende gesperrt.
4. **Zustimmung und Rollback:** Installiert wird erst nach einem Klick auf „Jetzt installieren“. Vorher wird ein aktiver
   Boost vollständig zurückgesetzt. Der Update-Helfer sichert die bisherige Installation und stellt sie wieder her, wenn
   die Installation fehlschlägt oder die neue Version nicht innerhalb von 45 Sekunden sauber startet. Einstellungen,
   Journal und Protokolle in `%LOCALAPPDATA%\47FrameCore` werden dabei nie verändert.
5. **Keine Zugangsdaten in der App:** Die App nutzt die öffentliche, nicht authentifizierte GitHub-API (60 Anfragen pro
   Stunde und IP). Es sind weder Tokens noch private Schlüssel eingebettet.

### Downgrade-, Replay- und Freeze-Schutz

Eine gültige Signatur beweist nur, dass ein Manifest irgendwann mit dem Release-Schlüssel signiert wurde. Damit ein
altes, korrekt signiertes Manifest nicht erneut ausgespielt werden kann, gelten zusätzlich (`Update/UpdatePolicy.cs`):

- **Nur echte Updates:** Die Version muss strikt neuer sein als die installierte. Der Update-Helfer liest unmittelbar
  vor dem Start des Installers die Version der installierten EXE erneut und bricht ab (ohne etwas zu verändern), wenn
  sie nicht älter ist als die zu installierende.
- **Feste Installer-Adresse:** `installer.url` muss exakt
  `https://github.com/amirhb259/47-framecore/releases/download/v{version}/47FrameCore-Setup-x64.exe` lauten –
  dieses Repository, der Tag der Manifest-Version und der feste Dateiname. Ein Manifest kann also nie auf die Datei
  eines anderen Releases oder Repositorys zeigen. `ManifestSigner make` erzeugt nichts anderes.
- **Höchste gesehene Version:** Die höchste Version aus einem vollständig geprüften Manifest wird in
  `%LOCALAPPDATA%\47FrameCore\update-version-floor.json` gespeichert (wie die anderen Dateien dort über
  `DataDirGuard` geschrieben). Nichts darunter wird angeboten, und meldet GitHub als „latest“ eine niedrigere Version,
  zeigt die App einen Fehler statt „aktuell“ (Schutz gegen eingefrorene oder wiederholte API-Antworten).

Folge für Maintainer: **Ein veröffentlichtes Release nie löschen oder durch eine niedrigere Version ersetzen.** Einen
Fehler immer mit einer höheren Version beheben (z. B. `v2.1.1` statt Rückkehr zu `v2.1.0`) – Installationen, die das
fehlerhafte Release gesehen haben, würden sonst nichts Niedrigeres mehr annehmen.

### Signaturschlüssel (für Maintainer)

- Erzeugen (offline, außerhalb des Repositorys):
  `dotnet run --project tools/ManifestSigner -- keygen --out-dir <sicherer Ordner>`
  → `signing-key.pem` (privat) und `public-key.txt` (SPKI Base64).
- Der private Schlüssel wird **nur** als GitHub-Actions-Secret `UPDATE_SIGNING_KEY` hinterlegt (PEM-Inhalt) und
  zusätzlich offline gesichert. `ManifestSigner sign` liest ihn ausschließlich aus dieser Umgebungsvariable; es gibt
  absichtlich keine Option, ihn aus einer Datei zu lesen. `*.pem`, `*.key`, `*.pfx` sind in `.gitignore`.
- Der Release-Workflow prüft jede erzeugte Signatur mit
  `ManifestSigner verify --trust-source src/FrameCore/Update/ManifestVerifier.cs`: Das Werkzeug liest genau die Liste
  `TrustedPublicKeySpkis` aus dem Quelltext (strenger Parser – nur einfache String-Literale, sonst Abbruch; ein Test stellt
  sicher, dass das Ergebnis der kompilierten Liste entspricht). Bestätigt keiner dieser Schlüssel die Signatur, bricht
  das Release ab – ein Release, das die App ablehnen würde, wird nie veröffentlicht.

### Geplante Schlüsselrotation (ohne Installationen zurückzulassen)

Installierte Versionen kennen nur die Schlüssel, mit denen sie gebaut wurden. Deshalb in zwei Releases:

1. **Neuen Schlüssel vorab ausliefern.** Offline ein neues Schlüsselpaar erzeugen (`keygen`), den privaten Schlüssel
   sicher verwahren. Den neuen öffentlichen Schlüssel als **zweiten** Eintrag in `TrustedPublicKeySpkis` aufnehmen
   (bisheriger Schlüssel bleibt an erster Stelle). Das Secret bleibt unverändert; dieses Release wird noch mit dem alten
   Schlüssel signiert (der Workflow meldet „Schlüssel 1 von 2“).
2. **Abwarten**, bis dieses Release bei den Nutzern angekommen ist – mindestens einige Wochen und möglichst noch ein
   weiteres Release mit beiden Schlüsseln. Die App prüft beim Start und alle 6 Stunden; installiert wird nur nach
   Zustimmung.
3. **Umstellen.** Secret `UPDATE_SIGNING_KEY` durch den neuen privaten Schlüssel ersetzen und im selben Commit die
   Reihenfolge tauschen (neuer Schlüssel zuerst, alter an zweiter Stelle). Das nächste Release wird mit dem neuen
   Schlüssel signiert und von allen Versionen ab Schritt 1 angenommen. Ältere Installationen melden „Signatur
   ungültig“ und müssen das Setup einmal manuell ausführen – in den Release-Notes erwähnen.
4. **Alten Schlüssel entfernen**, sobald er nicht mehr gebraucht wird (ein späteres Release), und seine Offline-Kopie
   vernichten. Ein entfernter Schlüssel bestätigt in neuen Versionen nichts mehr.

### Notfall: kompromittierter Schlüssel

1. Secret `UPDATE_SIGNING_KEY` sofort löschen (Repository → Settings → Secrets) und prüfen, ob Releases, Tags oder
   Workflows ohne dein Zutun verändert wurden.
2. Neues Schlüsselpaar offline erzeugen.
3. **Nur der Schlüssel ist betroffen, das Repository nicht:** Ein Angreifer mit dem Schlüssel allein kann installierten
   Versionen nichts unterschieben – die App lädt Manifeste nur aus den Releases dieses Repositorys und Installer nur von
   der festen Release-Adresse. Dann die geplante Rotation im Schnelldurchlauf: ein Übergangs-Release mit der Liste
   „neuer Schlüssel, alter Schlüssel“, ein letztes Mal mit dem alten Schlüssel signiert (dafür die Offline-Kopie nur für
   diesen Lauf als Secret setzen), danach das Secret sofort auf den neuen Schlüssel umstellen. Nach einer kurzen
   Übergangszeit ein Release, das nur noch den neuen Schlüssel enthält. Installationen, die das Übergangs-Release
   verpasst haben, müssen das Setup einmal manuell ausführen.
4. **Repository oder GitHub-Konto ebenfalls betroffen:** Dem Update-Kanal ist nicht mehr zu trauen. Zugänge sichern,
   manipulierte Releases entfernen, eine neue Version nur mit dem neuen Schlüssel veröffentlichen und in einem Security
   Advisory alle Nutzer auffordern, das Setup **manuell** von der Release-Seite zu installieren.
5. In jedem Fall ein Security Advisory mit betroffenen Versionen und Zeitraum veröffentlichen.

### Code-Signatur (Authenticode)

Sind die Secrets `CODESIGN_PFX_BASE64` und `CODESIGN_PASSWORD` hinterlegt, signiert der Release-Workflow die App, den
Installer und den Deinstaller (SHA-256, RFC-3161-Zeitstempel). Ohne Zertifikat bleiben die Dateien unsigniert und
Windows SmartScreen zeigt beim ersten Start eine Warnung. Die Integrität ist trotzdem über das signierte Manifest
(Größe und SHA-256 des Installers) überprüfbar, siehe [docs/DOWNLOADS.md](docs/DOWNLOADS.md).

### Release-Pipeline

- Der Tag muss exakt `v` + `<Version>` aus `Directory.Build.props` sein, sonst bricht das Release vor dem Build ab.
- Nur der abschließende Veröffentlichungs-Job hat Schreibrechte (`contents: write`), alles andere läuft mit
  `contents: read`. Drittanbieter-Actions sind auf vollständige Commit-SHAs festgelegt (Version als Kommentar),
  Dependabot schlägt wöchentlich Updates für Actions und NuGet-Pakete vor.
- Ein Release wird als Entwurf angelegt, die drei Dateien werden hochgeladen und geprüft, erst dann wird es
  veröffentlicht. Ein bestehendes Release wird nie überschrieben.

## Was die App mit Administratorrechten tut – und was nie

- Jede Systemänderung wird **vor** dem Anwenden in ein Journal geschrieben (`%LOCALAPPDATA%\47FrameCore\journal.json`)
  und beim Beenden, durch den Watchdog-Prozess nach einem Absturz, beim nächsten Start oder bei der Deinstallation
  zurückgesetzt.
- Nur dokumentierte Windows-, AMD-, NVIDIA- und Intel-Schnittstellen. **Keine** Kernel-Treiber, keine Kernel-Patches,
  keine Echtzeit-Priorität (weder CPU noch GPU), kein Übertakten/Undervolting/Power-Limit, keine Änderung von
  Dienst-Starttypen, keine Eingriffe in Anti-Cheat, Spielspeicher, Windows Defender oder System-Kernprozesse.
- Kernel-ETW wird nur lesend in kurzen Messfenstern genutzt (eigene Sitzung `47FrameCore-Kernel`).

### Einstellungen

- **Start mit Windows** schreibt nur einen Wert unter `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (keine Adminrechte,
  keine Aufgabenplanung); die Deinstallation entfernt ihn.
- **Automatischer Boost** braucht eine einmalige Zustimmung im selben Dialog wie START; Windows fragt weiterhin bei jedem
  Start nach Administratorrechten. ELITE ist Teil des Boosts und von derselben Zustimmung umfasst; nach einer
  Notabschaltung startet kein automatischer Boost, bis START gedrückt oder die App neu gestartet wird.
- **Automatische Updates** installieren nur signierte Updates (gleiche Prüfung wie manuell) und nie während eines Boosts.
- **Nicht abschaltbar:** Wiederherstellung bei Spielende und nach Abstürzen, Wächterprozess und Wiederherstellung nach
  einem Neustart sind keine Einstellungen, sondern immer aktiv.

### ELITE SYSTEM MODE

Der Elite-Modus greift tiefer ein als der normale Boost – in den GPU-Scheduler (`D3DKMTSetProcessSchedulingPriorityClass`),
die Kern-Aufteilung zwischen Spiel und aktiven Hintergrundprozessen (CPU Sets, abhängig von Topologie und gemessener
Interrupt-/DPC-Last) und die Prozessor-Energieverwaltung des aktiven Plans (EPP, Boost-Modus, Kernparken; nur
Netzbetrieb). Details und Begründungen: [docs/ELITE.md](docs/ELITE.md).

- Einbezogen nur bei laufendem, eindeutig erkanntem nanos world, nur in einer Boost-Sitzung mit Administratorfreigabe
  und nur mit der Zustimmung im Startdialog, der die Elite-Maßnahmen für diesen PC aufführt. Es gibt keine separate
  Aktivierung.
- Jede Elite-Änderung wird mit Originalwert journalisiert (eigene Arten `EliteGpuPriority`, `EliteCpuSets`,
  `ElitePowerSetting`) und von denselben Wiederherstellungswegen zurückgesetzt wie alle anderen Änderungen;
  zusätzlich beendet die systemweite Notabschaltung (Standard `Strg + Umschalt + F12`, unter Einstellungen → Spiel & Boost
  änderbar; Strg + Alt wird wegen AltGr nicht angenommen) den gesamten Boost samt Rücksetzung – registriert über
  `RegisterHotKey` (kein Tastatur-Hook), nur während eines Boosts, mit Schutz gegen Mehrfachauslösung.
- Journal-Schutz: Wiederhergestellt werden nur Werte, die die App selbst setzen würde (drei bekannte Energieeinstellungen
  mit gültigem Bereich, GPU-Priorität höchstens „Hoch“, nur existierende CPU-Sets, Prozesse nur mit identischer Startzeit).
- **Kein eigener Kernel-Treiber:** Die Prüfung ergab, dass alle sinnvollen Hebel über dokumentierte Schnittstellen
  erreichbar sind; ein Treiber hätte nur zusätzliche Angriffsfläche geschaffen (siehe docs/ELITE.md, „Kernel-Ebene“).
