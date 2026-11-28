<p align="center">
  <img src="assets/banner.svg" alt="47 ZENKAI BOOSTER – Adaptiver Performance-Booster für nanos world" width="100%">
</p>

<p align="center">
  <b>Adaptiver Performance-Booster für nanos world.</b><br>
  Intelligente Systemoptimierung, Echtzeit-Leistungsanalyse und ein individuell konfigurierbares In-Game-Overlay.
</p>

<p align="center">
  <a href="https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Setup-x64.exe"><img alt="Installer herunterladen" src="https://img.shields.io/badge/Download-Installer%20f%C3%BCr%20Windows-FF2038?style=for-the-badge&logo=windows&logoColor=white"></a>
</p>

<p align="center">
  <a href="https://github.com/amirhb259/47-zenkai-booster/releases/latest"><img alt="Version" src="https://img.shields.io/github/v/release/amirhb259/47-zenkai-booster?label=Version&color=FF2038&labelColor=111114"></a>
  <a href="https://github.com/amirhb259/47-zenkai-booster/actions/workflows/ci.yml"><img alt="CI" src="https://img.shields.io/github/actions/workflow/status/amirhb259/47-zenkai-booster/ci.yml?branch=main&label=Build&labelColor=111114"></a>
  <img alt="Windows 10/11 x64" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-A1A1AA?labelColor=111114">
</p>

---

<p align="center">
  <img src="docs/screenshots/dashboard.png" alt="Dashboard während eines Boosts" width="90%">
</p>

## Funktionen

- **Engpassgesteuerte Adaptive Core Engine** – erkennt, ob CPU, Game-Thread, GPU, RAM, VRAM, Datenträger, Hintergrundlast
  oder eine Taktbegrenzung bremst, testet nur dazu passende Maßnahmen im A/B/A-Verfahren und behält nur, was messbar hilft.
- **Zuverlässige Spielerkennung** – Pfad, Unreal-Struktur, Dateimetadaten, Prozessidentität und Spielfenster; Launcher, Server
  und gleichnamige Prozesse werden nie als Spiel erkannt. Abstürze werden erkannt und sofort zurückgesetzt.
- **Universelle Hardware-Erkennung** – AMD und Intel (inkl. P-/E-Kerne, X3D- und Multi-CCD-Prozessoren), Grafikkarten
  von AMD, NVIDIA und Intel, Desktop-PCs und Gaming-Laptops. Die Strategie passt sich dem System an.
- **Echtzeit-Analyse** – FPS, 1 % / 0,1 % Lows, Frametimes, CPU-/GPU-Last, Temperaturen und eine verständliche
  Engpass-Analyse.
- **In-Game-Overlay mit Editor** – frei positionierbar, Monitorwahl, Farben, Layout, einzeln wählbare Messwerte,
  globale Tastenkürzel, klick-durchlässig im Spiel.
- **Sicher und umkehrbar** – jede Änderung wird vorab protokolliert und beim Beenden, nach einem Absturz oder bei der
  Deinstallation zurückgesetzt. Kein Eingriff in Anti-Cheat, Sicherheitsfunktionen oder den Spielprozess.
- **Signierte Auto-Updates** – Prüfung über GitHub, Installation erst nach Zustimmung, automatischer Rollback.

<p align="center">
  <img src="docs/screenshots/overlay-editor.png" alt="Overlay-Editor mit Live-Vorschau" width="49%">
  <img src="docs/screenshots/ready.png" alt="Vorab-Diagnose und Start" width="49%">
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

1. [**Installer herunterladen**](https://github.com/amirhb259/47-zenkai-booster/releases/latest/download/47ZenkaiBooster-Setup-x64.exe) und starten.
2. *Für alle Benutzer* oder *Nur für mich* wählen.
3. 47 ZENKAI BOOSTER starten, nanos world öffnen, **START** drücken.

Updates installiert die App selbst – nach deiner Zustimmung. Deinstallation über *Einstellungen → Apps*; offene
Systemänderungen werden dabei zurückgesetzt.

> **Realistisch bleiben:** Wie viel ein Boost bringt, hängt vom System, vom Server und von der Map ab. Oft sind es
> stabilere Frametimes statt höherer Durchschnitts-FPS – und manchmal gar nichts. Dann behält der Booster auch nichts bei.

## Mehr erfahren

[Changelog](CHANGELOG.md) · [Sicherheit](SECURITY.md) · [Funktionsweise](docs/FUNKTIONSWEISE.md) ·
[Overlay](docs/OVERLAY.md) · [Download-Schnittstelle](docs/DOWNLOADS.md) · [Entwicklung](docs/ENTWICKLUNG.md)
