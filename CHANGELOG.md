# Changelog

Alle nennenswerten Änderungen an 47 ZENKAI BOOSTER. Format nach [Keep a Changelog](https://keepachangelog.com/de/1.1.0/),
Versionierung nach [Semantic Versioning](https://semver.org/lang/de/).
Der Abschnitt einer Version wird beim Release automatisch in das signierte Update-Manifest und in die Release-Notizen übernommen.

## [2.2.0] – 2026-11-28

### Neu
- **Engpassgesteuerte Optimierung:** Die Engine unterscheidet anhand echter Messwerte zwischen CPU-, Game-Thread-, GPU-, RAM-, VRAM-, Datenträger-, Hintergrundlast-, Bildraten-Limit- und Taktbegrenzungs-Engpässen (Thermal- bzw. Power-Limit, wo der Treiber es meldet). Jeder Befund braucht eine Mindestdauer mit Ein- und Austrittsschwelle, damit nichts hin- und herspringt.
- **Nur passende Maßnahmen:** Bei GPU-Limit, FPS-Limit oder VRAM-Druck werden keine CPU-Maßnahmen ausprobiert; bei Takt-, Thermal- oder Power-Limit wird kein Höchstleistungs-Energieplan erzwungen und ein bereits behaltener zurückgenommen; bei RAM-Druck erhalten speicherhungrige Hintergrundprozesse eine niedrigere Speicherpriorität; bei Datenträger-Engpässen werden Prozesse mit viel Ein-/Ausgabe herabgestuft. Unbekannte Hardware erhält die herstellerunabhängigen Maßnahmen.
- **Cooldowns und Rücknahme:** Abgelehnte, fehlgeschlagene oder zurückgenommene Maßnahmen pausieren 5 Minuten; behaltene Änderungen werden bei einem Wechsel des Engpasses nach 2 Minuten neu geprüft.
- **Mikroruckler-Erkennung:** Frametime-Spitzen (über dem Doppelten des gleitenden Medians) pro Minute im Dashboard.
- **Engpassbericht im Dashboard:** Hauptengpass mit Begründung, weitere aktive Engpässe, Empfehlung, Mikroruckler und welche Sensoren dieses System nicht liefert. Die Adaptive-Core-Seite zeigt, warum Maßnahmen übersprungen wurden.
- **Mehrstufige Spielerkennung:** Prozessname, lesbarer Pfad, Unreal-Ordnerstruktur, Versionsinformationen der Datei, Prozess-ID mit Startzeit und Spielfenster. Launcher, Server, Crash-Helper, umbenannte Dateien und wiederverwendete Prozess-IDs werden nie als Spiel erkannt. START ist erst aktiv, wenn das Spielfenster existiert („nanos world startet …“). Minimieren oder Alt+Tab beenden die Sitzung nicht.
- **Absturzerkennung:** Das Spielende wird ereignisbasiert erkannt; ein Absturz (Exit-Code oder Absturzmelder) wird gemeldet, alle Änderungen werden automatisch zurückgesetzt.
- **Speicherpriorität für Hintergrundprozesse** (dokumentierte Windows-Schnittstelle, journalisiert, exakt wiederhergestellt). Kein „RAM-Cleaner“.
- **Wiederherstellung nach unerwartetem Neustart:** Solange Änderungen offen sind, ist eine einmalige Wiederherstellung bei der nächsten Anmeldung registriert; nach vollständiger Wiederherstellung wird sie entfernt.
- **Ressourcenschonende Hintergrundüberwachung** während der Sitzung (CPU, RAM-Wachstum, Datenträger, GPU nur bei Bedarf) inklusive neu gestarteter Programme.

### Geändert
- Hintergrundprozesse werden höchstens eine Prioritätsstufe abgesenkt; Prozesse mit hoher Priorität und das Programm im Vordergrund werden nie angefasst.
- Erweiterter Schutz: Discord, Audio-Software (u. a. Voicemeeter, SteelSeries Sonar, Nahimic, Realtek), Peripherie-Software (G HUB, Razer, iCUE, SteelSeries, Wooting), OBS/Streamlabs und Bedienungshilfen werden nie verändert. Programme werden nie automatisch geschlossen.
- Ruhemodus: Ohne laufendes Spiel und bei inaktivem Fenster läuft nur noch eine gedrosselte Hintergrundanimation; die Spielsuche prüft alle 2 s (minimiert alle 5 s). Gemessen auf einem Testsystem: im Hintergrund 1,1 % statt 3,2 % eines CPU-Kerns.
- Protokolldateien sind auf 32 MB pro Tag begrenzt; danach werden nur noch Warnungen und Fehler geschrieben.

### Behoben
- Der Windows-Indikator „% Performance Limit“ wurde in der neuen Takt-Erkennung zunächst falsch herum ausgewertet (100 bedeutet „keine Begrenzung“) – vor der Veröffentlichung korrigiert und mit echten Werten geprüft.

## [2.1.0] – 2026-11-28

### Neu
- **Overlay-Editor:** Position per Drag & Drop oder pixelgenau (Pfeiltasten), Monitorwahl, neun vordefinierte Positionen, Einrasten an Rändern, Position sperren. Größe, Schriftgröße, Hintergrund-Deckkraft, Farben, Rahmen, Ecken, vertikales oder horizontales Layout, kompakte oder ausführliche Ansicht. Messwerte einzeln wählbar: FPS, Ø FPS, 1 % und 0,1 % Low, Frametime, Frametime-Diagramm, CPU-/GPU-Auslastung, -Temperatur und -Takt, RAM, VRAM, Boost-Status. Live-Vorschau; alle Einstellungen werden pro Benutzer gespeichert.
- **Globale Tastenkürzel** für Overlay ein/aus (`Strg+Umschalt+F10`) und Bearbeiten (`Strg+Umschalt+F11`), frei belegbar.
- **Universelle Hardware-Erkennung:** CPU-Topologie (P-/E-Kerne, L3-Domänen, CCDs, X3D), Arbeitsspeicher, Laufwerkstyp (NVMe, SATA-SSD, HDD), Desktop oder Laptop, Netz- oder Akkubetrieb. Neues **Systemprofil** oben rechts.
- **Hardwareabhängige Strategien:** Hintergrundprozesse werden – sofern CPU Sets aktiviert sind – auf E-Kerne bzw. die CCD ohne 3D V-Cache begrenzt; im Akkubetrieb kein Energieplan-Experiment; neue Diagnosen für Akkubetrieb, wenig RAM, HDD, Hybrid-CPU unter Windows 10 und reine iGPU-Systeme.
- **NVIDIA-Telemetrie** (Auslastung, Temperatur, Takt, Leistung, VRAM) über NVIDIA NVML.
- **Erkennung des Anzeigemodus** von nanos world (Fenster, randloses Vollbild, exklusives Vollbild) mit Hinweis, wenn das Overlay im exklusiven Vollbild nicht angezeigt werden kann. Hinweis, wenn Frame Generation aktiv ist (FPS enthalten dann generierte Frames).

### Geändert
- **Overlay-Architektur neu:** Das Overlay folgt dem Monitor des Spiels samt Auflösung und DPI-Skalierung, stellt seine Z-Reihenfolge bei jedem Fokuswechsel sofort wieder her und ist nur sichtbar, wenn nanos world im Vordergrund ist (oder die Desktop-Vorschau bzw. der Bearbeitungsmodus aktiv ist). Es nutzt die Messwerte des Dashboards, läuft ausgeblendet ohne Timer und markiert veraltete Werte.
- **Design:** neue Farbpalette, durchgehend Segoe UI Variable statt der schmalen Bahnschrift, tabellarische Ziffern für alle Messwerte, besser lesbare Beschriftungen im Frametime-Diagramm.
- Keine Bezüge mehr auf ein bestimmtes PC-System in App, Tests und Dokumentation; README neu und kompakt, Details unter `docs/`.
- Releases enthalten nur noch den Installer und die signierten Update-Metadaten (`update-manifest.json`, `.sig`). Die Portable-ZIP und `SHA256SUMS.txt` entfallen – Größe und SHA-256 des Installers stehen im signierten Manifest.
- Der Schritt „Prüfsumme prüfen“ im Update-Fenster heißt jetzt so, wie er arbeitet; Geschwindigkeit und Restzeit fallen bei einem Verbindungsabbruch auf null statt stehen zu bleiben.

### Behoben
- Overlay im Vollbild von nanos world nicht sichtbar: es wurde immer auf dem Hauptbildschirm platziert und seine Z-Reihenfolge nur etwa alle 20 Sekunden erneuert. Ursachen und Grenzen (exklusives Vollbild) in `docs/OVERLAY.md`.
- Ohne erkannte Spiel-GPU las die Telemetrie auf Systemen mit iGPU und dedizierter Grafikkarte eines anderen Herstellers die iGPU aus; jetzt wird die dedizierte Grafikkarte verwendet.

### Sicherheit
- **Schutz vor Downgrade-, Replay- und Freeze-Angriffen:** Angeboten wird nur eine Version, die neuer als die installierte und nicht älter als die höchste bereits geprüfte ist; die Installer-Adresse muss exakt zu Repository, Tag und Dateiname passen. Der Update-Helfer prüft die Version unmittelbar vor der Installation erneut.
- **Schlüsselrotation ohne verwaiste Installationen:** Die App vertraut einer geordneten Liste öffentlicher Schlüssel; der Release-Workflow prüft gegen genau diese Liste.
- GitHub Actions auf Commit-SHAs festgelegt, minimale Berechtigungen, Dependabot für Actions und NuGet; Tag und `Directory.Build.props` müssen übereinstimmen, sonst bricht das Release vor dem Build ab.

## [2.0.1] – 2026-11-28

### Behoben
- Die automatische Update-Prüfung 10 Sekunden nach dem Start konnte auf einem stark ausgelasteten System ausbleiben, weil ihr Timer hinter den Hintergrund-Animationen zurückstand. Sie läuft jetzt mit normaler Priorität; die manuelle Prüfung war nicht betroffen.

## [2.0.0] – 2026-11-28

### Neu
- **Komplett neues Design:** cleanes Premium-Dashboard in Schwarz-Rot mit flüssigen Übergängen zwischen allen Zuständen (Suche → Bereit → Boost → Wiederherstellung). Der animierte Hintergrund läuft gedrosselt und pausiert vollständig, sobald das Fenster minimiert/verdeckt ist oder das Spiel im Vordergrund läuft – minimale Eigenlast.
- **Adaptive Core Engine:** Kernel-ETW-Analyse des Windows-Schedulers in kurzen Messfenstern (Context Switches, unfreiwillige Verdrängungen der Spiel-Threads, Ready-Latenz p50/p99, DPC/ISR-Zeit pro Treiber und CPU). Erkennt CPU-Engpässe und Prozesse, die dem Spiel Rechenzeit wegnehmen.
- **Messbasierte Optimierung:** CPU Sets, QoS (High-QoS/EcoQoS), Prozessprioritäten und Energieplan werden als A/B/A-Experiment angewendet und **nur behalten, wenn FPS bzw. 1 % Lows messbar besser werden** – sonst sofort zurückgenommen. Behaltene Änderungen werden regelmäßig neu geprüft. Jede Maßnahme samt Ergebnis (Δ %) ist im Dashboard sichtbar.
- **Auto-Updater:** prüft über die GitHub-Releases-API automatisch auf neue Versionen (ohne Zugangstoken), zeigt den Changelog und installiert **erst nach deiner Zustimmung**. Modernes Update-Overlay mit echter Fortschrittsanzeige, Downloadgeschwindigkeit und Restzeit.
- **Signierte Updates:** Jedes Update-Manifest ist mit ECDSA P-256 signiert; der Installer wird zusätzlich per SHA-256 geprüft. Nach der Installation startet die neue Version automatisch – schlägt etwas fehl, wird die vorherige Version wiederhergestellt (Rollback).
- **Animiertes Update-Symbol** oben rechts und aktuelle Versionsnummer in der Fußzeile.
- **Installer (`47ZenkaiBooster-Setup-x64.exe`):** Installation für alle Benutzer oder nur für den aktuellen Benutzer (ohne Adminrechte), Startmenü- und optionale Desktop-Verknüpfung. Die Deinstallation setzt vorher alle noch offenen Systemänderungen zurück.
- **Portable Version** als ZIP sowie `SHA256SUMS.txt` für jede Version.
- **Dauerhafte Download-Links** und dokumentierte Schnittstelle (Releases-API, Manifest- und Signaturformat) für Webseiten und Launcher.

### Geändert
- Der Boost-Start wendet keine pauschalen CPU- und Energie-Tweaks mehr an. Sofort aktiv sind nur Maßnahmen mit direkter, nachvollziehbarer Wirkung (Radeon Chill aus, Pausieren von Hintergrund-Download-Diensten); alles Weitere entscheidet die Adaptive Core Engine anhand von Messwerten.
- Die bisherige heuristische Adaptive Engine wurde durch die Adaptive Core Engine ersetzt.
- **Engine-Audit:** alle bestehenden Funktionen geprüft; Maßnahmen ohne messbaren Nutzen (Placebo-Tweaks) entfernt, Fehler behoben und die Eigenlast der Überwachung (Abfrageintervalle, Leistungsindikatoren, ETW-Sitzungen) reduziert.
- Einheitliche Versionsquelle für App, Installer und Update-Manifest.
- Hintergrundprozesse mit Priorität „Hoch“ werden nicht mehr herabgestuft. Unter Windows 10 (kein EcoQoS) wird für Hintergrundprozesse nur die Priorität gesenkt – Dashboard und Zustimmungsdialog sagen das so.
- Eine nicht vollständig gelungene Wiederherstellung wird im Dashboard mit Warnsymbol statt grünem Haken angezeigt.
- Der Zustimmungsdialog passt sich der Bildschirmhöhe an (Inhalt scrollbar, Schaltflächen immer sichtbar).
- Update-Overlay: Nach einer fehlgeschlagenen Prüfung heißt die Schaltfläche „Erneut prüfen“ und prüft nur erneut; installiert wird nur über die ausdrücklich beschriftete Schaltfläche.

### Sicherheit
- Updates werden nur installiert, wenn die Manifest-Signatur gültig ist und Größe sowie SHA-256 des Installers übereinstimmen. Downloads ausschließlich per HTTPS von GitHub.
- Kein Zugangstoken und kein privater Schlüssel in der App oder im Repository.
- Die Wiederherstellung prüft jeden Protokolleintrag gegen fest eingebaute Regeln (Dienst-Positivliste, geschützte Prozesse, nur eigene Änderungen) und verwirft fremde Einträge. Über `config.json` lassen sich Dienst- und Schutzliste nur einschränken, nicht erweitern.
- Dateizugriffe mit Adminrechten im Datenordner sind gegen Umleitung über Junctions, Symlinks und Hardlinks abgesichert; die Wiederherstellungs-Sperre ist pro Benutzer und nur für dieses Konto, SYSTEM und Administratoren zugänglich.
- Der automatische Boost-Start nach dem Neustart mit Adminrechten gilt nur für die bestätigte Spielinstanz und nur 60 Sekunden lang; jedes andere Spiel braucht eine neue Zustimmung.
- Weiterhin: keine Echtzeit-Priorität, kein Übertakten/Undervolting, keine Treiber- oder Kernel-Eingriffe, keine Interaktion mit Anti-Cheat. Jede Änderung wird vorab protokolliert und zuverlässig zurückgesetzt.

## 1.0.0 – 2026-11-28

### Neu
- Erste Version: automatische Erkennung von nanos world, Vorab-Diagnose (rendernde GPU, Windows-Grafikeinstellung, Energieplan, Radeon Chill / FPS-Limit im Treiber).
- Boost-Sitzung: Höchstleistungs-Energieplan, Spielpriorität und High-QoS, Hintergrund-Apps mit niedrigerer Priorität und EcoQoS, optionale CPU-Sets, Pausieren ausgewählter Dienste, Radeon Chill aus.
- Live-Messung per ETW (FPS, Frametimes, 1 %/0,1 % Lows), CPU-/GPU-Telemetrie, Engpass-Analyse, CSV-Protokoll, Overlay.
- Write-Ahead-Änderungsprotokoll, Watchdog-Prozess und Wiederherstellung nach Absturz.

[2.2.0]: https://github.com/amirhb259/47-zenkai-booster/releases/tag/v2.2.0
[2.1.0]: https://github.com/amirhb259/47-zenkai-booster/releases/tag/v2.1.0
[2.0.1]: https://github.com/amirhb259/47-zenkai-booster/releases/tag/v2.0.1
[2.0.0]: https://github.com/amirhb259/47-zenkai-booster/releases/tag/v2.0.0
