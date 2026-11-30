<p align="center">
  <img src="assets/banner.svg" alt="47 FRAMECORE" width="100%">
</p>

<p align="center">
  <a href="https://github.com/amirhb259/47-framecore/releases/latest/download/47ZenkaiBooster-Setup-x64.exe"><img alt="Download für Windows" src="https://img.shields.io/badge/Download-Windows%20x64-FF2038?style=for-the-badge&logo=windows&logoColor=white"></a>
</p>

<p align="center">
  <a href="https://github.com/amirhb259/47-framecore/releases"><img alt="Version" src="https://img.shields.io/github/v/release/amirhb259/47-framecore?include_prereleases&label=Version&color=FF2038&labelColor=111114"></a>
  <a href="https://github.com/amirhb259/47-framecore/actions/workflows/ci.yml"><img alt="Build" src="https://img.shields.io/github/actions/workflow/status/amirhb259/47-framecore/ci.yml?branch=main&label=Build&labelColor=111114"></a>
  <img alt="Windows 10/11 x64" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-A1A1AA?labelColor=111114">
</p>

47 FRAMECORE ist ein Windows-Tool, das nanos world auf deinem PC flüssiger laufen lassen soll – gebaut für Spieler
auf **Zenkai RP**. Du drückst START, das Tool misst, was dein System gerade ausbremst, probiert passende Einstellungen
aus und behält nur die, die nachweislich etwas bringen. STOP oder Spiel beenden setzt alles zurück.

<p align="center">
  <img src="docs/screenshots/dashboard.png" alt="Übersicht während eines Boosts" width="92%">
</p>

## Was es macht

- **Ein Knopf.** START aktiviert alles auf einmal, es gibt keine Schalter, die man vorher richtig setzen muss. Vor dem
  ersten Eingriff fragt ein kurzer Dialog nach deiner Zustimmung; den Treiber-FPS-Limiter gibt es nur mit einem
  eigenen Häkchen.
- **Erst messen, dann ändern.** Jede Maßnahme wird im Wechsel *ohne – mit – ohne* gemessen (A/B/A). Bleibt kein
  messbarer Vorteil bei FPS, 1 % Lows oder Rucklern, wird sie sofort zurückgenommen.
- **Sucht die Ursache von Rucklern.** Frametime-Spitzen werden mit Treiber-Interrupts, Auslagerung, Grafikspeicher,
  Festplatte und Hintergrundprogrammen abgeglichen. Lässt sich ein Ruckler von außen nicht beheben (z. B.
  Shader-Kompilierung im Spiel), steht das auch so da.
- **Greift dort ein, wo Windows es erlaubt:** Prioritäten und Energiesparmodus von Hintergrundprogrammen, Aufteilung der
  CPU-Kerne, GPU-Scheduling-Priorität, Energieplan, pausierte Update-Dienste – je nachdem, was auf deinem PC
  limitiert.
- **Zeigt, was los ist:** FPS, 1 % Low, Frametime-Stabilität, Auslastung und den aktuellen Engpass. Unter *Details*
  findest du die Messwerte, Temperaturen, jedes einzelne Experiment und das Protokoll.
- **In-Game-Overlay** mit Editor: Position, Monitor, Farben und Werte frei wählbar, klick-durchlässig.
- **Alles ist umkehrbar.** Jede Änderung wird vorher mit ihrem Originalwert gespeichert und beim Beenden, nach einem
  Absturz (Watchdog) oder nach einem Neustart zurückgesetzt.

Was das Tool **nicht** macht: keine Grafikeinstellungen ändern, nichts in das Spiel injizieren, keine Kernel-Treiber,
kein Übertakten, keine Eingriffe in Anti-Cheat oder Windows-Sicherheit.

<p align="center">
  <img src="docs/screenshots/ready.png" alt="Startansicht mit Systemcheck" width="49%">
  <img src="docs/screenshots/details.png" alt="Details mit Engpass-Analyse und Messwerten" width="49%">
</p>
<p align="center">
  <img src="docs/screenshots/overlay-editor.png" alt="Overlay-Editor mit Live-Vorschau" width="49%">
  <img src="docs/screenshots/settings.png" alt="Einstellungen – Darstellung" width="49%">
</p>
<p align="center"><sub>Screenshots der aktuellen Version im Demo-Modus – alle Werte sind Beispielwerte, keine echten System- oder Nutzerdaten.</sub></p>

## Erwartungen

Wie viel es bringt, hängt stark von deinem PC, dem Server und der Map ab. Meistens merkt man es an ruhigeren
Frametimes und besseren 1 % Lows, weniger an höheren Durchschnitts-FPS. Ist dein System schon gut eingestellt oder
limitiert das Spiel selbst, ändert das Tool nichts – und sagt dir das auch.

## Installation

1. [Installer herunterladen](https://github.com/amirhb259/47-framecore/releases/latest/download/47ZenkaiBooster-Setup-x64.exe)
   und ausführen (*für alle Benutzer* oder *nur für mich*).
2. nanos world starten, dann 47 FRAMECORE öffnen.
3. **START** drücken und die Windows-Abfrage nach Administratorrechten bestätigen.

Updates kommen über GitHub, sind signiert und werden erst nach deiner Zustimmung installiert. Deinstallieren geht
über *Einstellungen → Apps*, offene Änderungen werden dabei zurückgesetzt.

**Voraussetzungen:** Windows 10 (ab 2004) oder 11, 64 Bit · CPU und Grafikkarte von AMD, NVIDIA oder Intel ·
nanos world. Eine separate .NET-Installation ist nicht nötig.

## Dokumentation

- [Funktionsweise](docs/FUNKTIONSWEISE.md) – was gemessen und was geändert wird
- [ELITE SYSTEM MODE](docs/ELITE.md) – die tieferen Eingriffe und ihre Grenzen
- [Overlay](docs/OVERLAY.md)
- [Changelog](CHANGELOG.md) · [Sicherheit](SECURITY.md) · [Downloads für Integrationen](docs/DOWNLOADS.md) ·
  [Entwicklung](docs/ENTWICKLUNG.md)

## Lizenz und Hinweis

Kostenlose, proprietäre Software: nutzen ja, weitergeben, verändern oder verkaufen nein. Der Quellcode ist zur
Transparenz öffentlich. Details in der [LICENSE.md](LICENSE.md).

47 FRAMECORE ist ein unabhängiges Community-Projekt und steht in keiner Verbindung zu Zenkai RP oder nanos world.
