<p align="center">
  <img src="assets/banner.svg" alt="47 FRAMECORE – Independent Performance Engine for Zenkai RP" width="100%">
</p>

<p align="center">
  <b>Independent Performance Engine for Zenkai RP</b><br>
  <b>ONE ENGINE. MAXIMUM PERFORMANCE.</b><br>
  Adaptive Systemoptimierung, Echtzeit-Leistungsanalyse und ein konfigurierbares In-Game-Overlay für Spieler auf
  Zenkai RP (nanos world).
</p>

> **Unabhängiges Community-Projekt.** 47 FRAMECORE wird weder von Zenkai RP noch von nanos world entwickelt, geprüft
> oder unterstützt. Die Namen beschreiben ausschließlich, für welches Spiel die Software gemacht ist.

<p align="center">
  <a href="https://github.com/amirhb259/47-framecore/releases/latest/download/47ZenkaiBooster-Setup-x64.exe"><img alt="Installer herunterladen" src="https://img.shields.io/badge/Download-Installer%20f%C3%BCr%20Windows-FF2038?style=for-the-badge&logo=windows&logoColor=white"></a>
</p>

<p align="center">
  <a href="https://github.com/amirhb259/47-framecore/releases/latest"><img alt="Version" src="https://img.shields.io/github/v/release/amirhb259/47-framecore?label=Version&color=FF2038&labelColor=111114"></a>
  <a href="https://github.com/amirhb259/47-framecore/actions/workflows/ci.yml"><img alt="CI" src="https://img.shields.io/github/actions/workflow/status/amirhb259/47-framecore/ci.yml?branch=main&label=Build&labelColor=111114"></a>
  <img alt="Windows 10/11 x64" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-A1A1AA?labelColor=111114">
</p>

---

<p align="center">
  <img src="docs/screenshots/dashboard.png" alt="Dashboard während eines Boosts" width="90%">
</p>

## Funktionen

- **Ein START für alles** – ein einziger START-/STOP-Knopf. Adaptive Core Engine, ELITE SYSTEM MODE, SMART FPS
  STABILIZER, Frame-Pacing, CPU-/GPU-/Speicher-/E/A-Optimierung, Hintergrundprozesse und Energieverwaltung laufen in
  einer koordinierten Sitzung. Die Engine entscheidet anhand der Messwerte, was hilft. Ein kompakter Startdialog,
  der Treiber-FPS-Limiter nur mit gesondertem Häkchen.
- **SMART FPS STABILIZER** – erkennt Ruckler und deren Ursache aus zeitgleich gemessenen Systemsignalen (DPC/ISR,
  Auslagerung, VRAM, Datenträger, CPU- und GPU-Konkurrenz). Passende Maßnahmen werden per A/B/A an Ruckler-Rate und
  Frametime-Jitter geprüft, ein Wächter nimmt nachlassende Maßnahmen zurück, dazu gibt es Latenzhinweise und einen
  optionalen Smart-Limiter über die Treiber von AMD, NVIDIA und Intel. Ohne Grafikänderung und ohne Injection.
  Details: [Funktionsweise](docs/FUNKTIONSWEISE.md#smart-fps-stabilizer-ab-24)
- **ELITE SYSTEM MODE** – tiefgreifende Systemoptimierung auf Scheduler-, GPU-Scheduler- und Energieverwaltungsebene:
  GPU-Scheduling-Priorität für nanos world, Kern-Aufteilung zwischen Spiel und System abhängig von P-/E-Kernen,
  3D-V-Cache-CCD und gemessener Interrupt-/DPC-Last, EPP/Boost/Kernparken. Teil des einen START (Zustimmung im Startdialog), jede
  Maßnahme A/B/A-gemessen, Notabschaltung und vollständige Rücknahme. [Details](docs/ELITE.md)
- **Engpassgesteuerte Adaptive Core Engine** – erkennt, ob CPU, Game-Thread, GPU, RAM, VRAM, Datenträger, Hintergrundlast
  oder eine Taktbegrenzung bremst, testet nur dazu passende Maßnahmen im A/B/A-Verfahren und behält nur, was messbar hilft.
  Szenenwechsel, Ladebildschirme, FPS-Limits und Alt+Tab machen eine Messung ungültig statt sie zu verfälschen.
- **Zuverlässige Spielerkennung** – Pfad, Unreal-Struktur, Dateimetadaten, Prozessidentität und Spielfenster; Launcher, Server
  und gleichnamige Prozesse werden nie als Spiel erkannt. Abstürze werden erkannt und sofort zurückgesetzt.
- **Universelle Hardware-Erkennung** – AMD und Intel (inkl. P-/E-Kerne, X3D- und Multi-CCD-Prozessoren), Grafikkarten
  von AMD, NVIDIA und Intel, Desktop-PCs und Gaming-Laptops. Die Strategie passt sich dem System an.
- **Echtzeit-Analyse** – FPS, 1 % / 0,1 % Lows, Frametimes, CPU-/GPU-Last, Temperaturen und eine verständliche
  Engpass-Analyse. GPU-Telemetrie über AMD ADLX (inkl. Hotspot, Leistung, Lüfter, Spannung), NVIDIA NVML und Intel IGCL;
  vom Treiber gemeldete Drosselgründe werden von abgeleiteten Indikatoren klar unterschieden.
- **Themes & Einstellungen** – sieben Themes (Crimson Black, Midnight Blue, Obsidian, Royal Purple, Elite Gold, Arctic
  White, eigene Akzentfarbe), live umschaltbar; Start mit Windows, Tray-Modus, automatische Spielerkennung, optionaler
  Auto-Boost, Update- und Benachrichtigungsoptionen.
- **In-Game-Overlay mit Editor** – frei positionierbar, Monitorwahl, Farben, Layout, einzeln wählbare Messwerte,
  globale Tastenkürzel, klick-durchlässig im Spiel.
- **Sicher und umkehrbar** – jede Änderung wird vorab protokolliert und beim Beenden, nach einem Absturz oder bei der
  Deinstallation zurückgesetzt. Kein Kernel-Treiber, kein Eingriff in Anti-Cheat, Sicherheitsfunktionen oder den
  Spielprozess.
- **Signierte Auto-Updates** – Prüfung über GitHub, Installation erst nach Zustimmung, automatischer Rollback.

<p align="center">
  <img src="docs/screenshots/overlay-editor.png" alt="Overlay-Editor mit Live-Vorschau" width="32%">
  <img src="docs/screenshots/settings.png" alt="Einstellungen mit Theme-Auswahl" width="32%">
  <img src="docs/screenshots/ready.png" alt="Vorab-Diagnose und Start" width="32%">
</p>
<p align="center"><sub>Screenshots der Anwendung mit Demo-Messwerten.</sub></p>

## Kompatibilität

| | |
|---|---|
| **System** | Windows 10 (ab 2004) oder Windows 11, 64 Bit |
| **Prozessor** | AMD oder Intel, beliebige Kernanzahl |
| **Grafik** | AMD, NVIDIA oder Intel – integriert oder dediziert |
| **Spiel** | nanos world (`NanosWorld-Win64-Shipping.exe`) |
| **Rechte** | Installation wahlweise ohne Adminrechte; der Boost selbst benötigt Administratorrechte (UAC) |

Eine .NET-Installation ist nicht nötig.

## Installation

1. [**Installer herunterladen**](https://github.com/amirhb259/47-framecore/releases/latest/download/47ZenkaiBooster-Setup-x64.exe) und starten.
2. *Für alle Benutzer* oder *Nur für mich* wählen.
3. 47 FRAMECORE starten, nanos world öffnen, **START** drücken.

Updates installiert die App selbst – nach deiner Zustimmung. Deinstallation über *Einstellungen → Apps*; offene
Systemänderungen werden dabei zurückgesetzt.

> **Realistisch bleiben:** Wie viel ein Boost bringt, hängt vom System, vom Server und von der Map ab. Oft sind es
> stabilere Frametimes statt höherer Durchschnitts-FPS – und manchmal gar nichts. Dann behält der Booster auch nichts bei.

## Umbenennung

Bis Version 2.5.0 hieß das Projekt „47 ZENKAI BOOSTER“. Bestehende Installationen werden beim Update übernommen:
Einstellungen, Update-Schutz und offene Wiederherstellungsdaten wandern automatisch nach `%LOCALAPPDATA%\47FrameCore`.
Der Installationsordner bleibt, eine zweite Installation entsteht nicht. Details: [Changelog](CHANGELOG.md).

## Lizenz

Proprietäre Freeware – kostenlos nutzbar, Weitergabe, Veränderung und kommerzielle Vermarktung nicht gestattet.
Vollständige Bedingungen: [LICENSE.md](LICENSE.md). Der Quellcode ist zur Transparenz öffentlich einsehbar.

## Mehr erfahren

[Changelog](CHANGELOG.md) · [Sicherheit](SECURITY.md) · [Funktionsweise](docs/FUNKTIONSWEISE.md) · [Elite-Modus](docs/ELITE.md) ·
[Overlay](docs/OVERLAY.md) · [Download-Schnittstelle](docs/DOWNLOADS.md) · [Entwicklung](docs/ENTWICKLUNG.md)
