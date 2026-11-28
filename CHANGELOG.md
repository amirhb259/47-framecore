# Changelog

Alle nennenswerten Änderungen an 47 ZENKAI BOOSTER. Format nach [Keep a Changelog](https://keepachangelog.com/de/1.1.0/),
Versionierung nach [Semantic Versioning](https://semver.org/lang/de/).
Der Abschnitt einer Version wird beim Release automatisch in das signierte Update-Manifest und in die Release-Notizen übernommen.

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

[2.0.1]: https://github.com/amirhb259/47-zenkai-booster/releases/tag/v2.0.1
[2.0.0]: https://github.com/amirhb259/47-zenkai-booster/releases/tag/v2.0.0
