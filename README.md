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
- **Sparsam im Hintergrund:** Ist das Fenster minimiert oder im Infobereich, läuft keine Anzeige und keine Animation.
  Gemessen und optimiert wird trotzdem weiter.
- **In-Game-Overlay** mit Editor: Position, Monitor, Farben und Werte frei wählbar, klick-durchlässig. Es erscheint
  im Fenster, im randlosen und im Windows-optimierten Vollbild über dem Spiel. Im echten exklusiven Vollbild
  (Vollbildoptimierung aus) geht es auf einen zweiten Monitor oder bleibt ausgeblendet; die App sagt dir das.
- **Notabschaltung** `Strg + Umschalt + F12`: beendet den gesamten Boost sofort und setzt alles zurück, auch mitten
  im Spiel oder bei minimiertem Fenster.
- **Alles ist umkehrbar.** Jede Änderung wird vorher mit ihrem Originalwert gespeichert und beim Beenden, nach einem
  Absturz (Watchdog) oder nach einem Neustart zurückgesetzt.

Was das Tool **nicht** macht: keine Grafikeinstellungen ändern, nichts in das Spiel injizieren, keine Kernel-Treiber,
kein Übertakten, keine Eingriffe in Anti-Cheat oder Windows-Sicherheit.

<p align="center">
  <img src="docs/screenshots/search.png" alt="Such-Radar, während 47 FRAMECORE auf nanos world wartet" width="49%">
  <img src="docs/screenshots/ready.png" alt="Startansicht mit Systemcheck" width="49%">
</p>
<p align="center">
  <img src="docs/screenshots/details.png" alt="Details mit Engpass-Analyse und Messwerten" width="49%">
</p>
<p align="center">
  <img src="docs/screenshots/overlay-editor.png" alt="Overlay-Editor mit Live-Vorschau" width="49%">
  <img src="docs/screenshots/settings.png" alt="Einstellungen – Spiel &amp; Boost mit Notabschaltung" width="49%">
</p>
<p align="center"><sub>Screenshots der aktuellen Version im Demo-Modus – alle Werte sind Beispielwerte, keine echten System- oder Nutzerdaten.</sub></p>

## Erwartungen

Wie viel es bringt, hängt stark von deinem PC, dem Server und der Map ab. Meistens merkt man es an ruhigeren
Frametimes und besseren 1 % Lows, weniger an höheren Durchschnitts-FPS. Ist dein System schon gut eingestellt oder
limitiert das Spiel selbst, ändert das Tool nichts – und sagt dir das auch.

## Installation

1. [Installer herunterladen](https://github.com/amirhb259/47-framecore/releases/latest/download/47ZenkaiBooster-Setup-x64.exe)
   und ausführen (*für alle Benutzer* oder *nur für mich*).
2. Beim ersten Start die kurze Einführung durchgehen (siehe unten).
3. nanos world starten, dann 47 FRAMECORE öffnen.
4. **START** drücken und die Windows-Abfrage nach Administratorrechten bestätigen.

### Erster Start

<p align="center">
  <img src="docs/screenshots/splash.png" alt="Startbildschirm mit echtem Ladefortschritt" width="46%">
</p>

Beim Start zeigt ein kurzer Startbildschirm, welche Teile tatsächlich geladen sind. Er verschwindet, sobald das
Hauptfenster bereit ist, und wartet nie künstlich.

Beim allerersten Start zeigt 47 FRAMECORE statt des Dashboards eine Einführung in drei Schritten:

1. **Systemanforderungen**: Minimum, Empfohlen und Oberklasse, so wie Zenkai sie veröffentlicht. Die FPS-Angaben
   stammen von Zenkai und sind keine Leistungsgarantie von 47 FRAMECORE.
2. **Systemstabilität und Fehlerdiagnose**: Hinweise zu Abstürzen, Black-Screens und Freezes, ein Link zur offiziellen
   Downloadseite von [OCCT](https://www.ocbase.com/download-personal) und Schritt-für-Schritt-Anleitungen für VRAM-,
   GPU-, RAM- und CPU-Tests. Die Tests sind freiwillig; 47 FRAMECORE installiert oder startet OCCT nicht.
3. **Weitere Hilfe**: was bei Hardwarefehlern und bei Windows- oder Treiberproblemen zu tun ist. Danach öffnet
   **47 FRAMECORE STARTEN** das Dashboard.

„Weiter“ wird auf Seite 1 nach 10 Sekunden und auf Seite 2 nach 20 Sekunden frei. Während der Einführung ändert
47 FRAMECORE nichts am System und braucht keine Administratorrechte. Wer die App vorher schließt, sieht die Einführung
beim nächsten Start wieder. Bestehende Installationen bekommen sie nach einem Update nicht aufgezwungen. Erneut öffnen
lässt sie sich unter *Einstellungen → Allgemein → Einführung anzeigen*.

<p align="center">
  <img src="docs/screenshots/onboarding-requirements.png" alt="Einführung, Schritt 1: Systemanforderungen laut Zenkai" width="32%">
  <img src="docs/screenshots/onboarding-stability.png" alt="Einführung, Schritt 2: Stabilitätstests mit OCCT" width="32%">
  <img src="docs/screenshots/onboarding-finish.png" alt="Einführung, Schritt 3: weitere Hilfe und Abschluss" width="32%">
</p>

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
