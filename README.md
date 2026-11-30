<p align="center">
  <img src="assets/banner.svg" alt="47 FRAMECORE – FPS Booster für Zenkai RP" width="100%">
</p>

<h1 align="center">47 FRAMECORE – Free FPS Booster for Zenkai RP</h1>

<p align="center">
  <a href="https://github.com/amirhb259/47-framecore/releases/download/v2.7.0/47FrameCore-Setup-x64.exe"><img alt="47FrameCore-Setup-x64.exe 2.7.0 (Pre-Release) für Windows herunterladen" src="https://img.shields.io/badge/Download-2.7.0%20Pre--Release%20%C2%B7%20Windows%20x64-FF2038?style=for-the-badge&logo=windows&logoColor=white"></a>
</p>
<p align="center"><sub><b>Pre-Release:</b> Der Gameplay-Test auf Zenkai RP steht noch aus. Datei: <code>47FrameCore-Setup-x64.exe</code> · <a href="https://github.com/amirhb259/47-framecore/releases">alle Versionen</a></sub></p>

<p align="center">
  <a href="https://github.com/amirhb259/47-framecore/releases"><img alt="Version" src="https://img.shields.io/github/v/release/amirhb259/47-framecore?include_prereleases&label=Version&color=FF2038&labelColor=111114"></a>
  <a href="https://github.com/amirhb259/47-framecore/actions/workflows/ci.yml"><img alt="Build" src="https://img.shields.io/github/actions/workflow/status/amirhb259/47-framecore/ci.yml?branch=main&label=Build&labelColor=111114"></a>
  <img alt="Windows 10/11 x64" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-A1A1AA?labelColor=111114">
</p>

47 FRAMECORE ist ein kostenloser FPS- und Performance-Booster für **Zenkai RP** auf nanos world (Windows 10/11).
Du drückst START, das Tool misst, was dein System gerade ausbremst, probiert passende Einstellungen aus und behält nur
die, die nachweislich etwas bringen – gegen niedrige FPS, schwache 1 % Lows und Mikroruckler. STOP oder Spiel beenden
setzt alles zurück.

**In English:** 47 FRAMECORE is a free FPS and performance booster for Zenkai RP and other nanos world servers. It
measures what slows down your Windows PC, tests each tweak with an A/B/A comparison and keeps only what measurably helps
with low FPS and stutter. Every change is reverted when you stop. The app itself is in German.

<p align="center">
  <img src="docs/screenshots/dashboard.png" alt="47 FRAMECORE Dashboard während eines Boosts in nanos world: FPS, 1 % Low, Frametime und Engpass" width="92%">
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
- **In-Game-FPS-Overlay** mit Editor: Position, Monitor, Farben und Werte frei wählbar, klick-durchlässig. Es erscheint
  im Fenster, im randlosen und im Windows-optimierten Vollbild über dem Spiel. Für echtes exklusives Vollbild kannst du
  die Ausgabe über [RTSS](docs/OVERLAY.md#echtes-exklusives-vollbild-optionale-ausgabe-über-rtss) einschalten, falls du
  RTSS installiert hast; sonst geht das Overlay dort auf einen zweiten Monitor oder bleibt ausgeblendet.
- **Notabschaltung** `Strg + Umschalt + F12`: beendet den gesamten Boost sofort und setzt alles zurück, auch mitten
  im Spiel oder bei minimiertem Fenster.
- **Alles ist umkehrbar.** Jede Änderung wird vorher mit ihrem Originalwert gespeichert und beim Beenden, nach einem
  Absturz (Watchdog) oder nach einem Neustart zurückgesetzt.

Was das Tool **nicht** macht: keine Grafikeinstellungen ändern, nichts in das Spiel injizieren, keine Kernel-Treiber,
kein Übertakten, keine Eingriffe in Anti-Cheat oder Windows-Sicherheit.

<p align="center">
  <img src="docs/screenshots/search.png" alt="Such-Radar: 47 FRAMECORE wartet auf den Start von nanos world" width="49%">
  <img src="docs/screenshots/ready.png" alt="Startansicht mit Systemcheck vor dem FPS-Boost für Zenkai RP" width="49%">
</p>
<p align="center">
  <img src="docs/screenshots/details.png" alt="Details: Engpass-Analyse, Frametimes und Messwerte gegen Mikroruckler" width="49%">
</p>
<p align="center">
  <img src="docs/screenshots/overlay-editor.png" alt="Overlay-Editor für das In-Game-FPS-Overlay mit Live-Vorschau" width="49%">
  <img src="docs/screenshots/settings.png" alt="Einstellungen – Spiel &amp; Boost mit Notabschaltung" width="49%">
</p>
<p align="center"><sub>Screenshots der aktuellen Version im Demo-Modus – alle Werte sind Beispielwerte, keine echten System- oder Nutzerdaten.</sub></p>

## Erwartungen

Wie viel es bringt, hängt stark von deinem PC, dem Server und der Map ab. Meistens merkt man es an ruhigeren
Frametimes und besseren 1 % Lows, weniger an höheren Durchschnitts-FPS. Ist dein System schon gut eingestellt oder
limitiert das Spiel selbst, ändert das Tool nichts – und sagt dir das auch. Eine bestimmte FPS-Steigerung kann niemand
seriös versprechen, auch dieses Tool nicht.

## Installation

1. [`47FrameCore-Setup-x64.exe` herunterladen](https://github.com/amirhb259/47-framecore/releases/download/v2.7.0/47FrameCore-Setup-x64.exe)
   (Version 2.7.0, **Pre-Release**) und ausführen (*für alle Benutzer* oder *nur für mich*). Alle Versionen findest
   du unter [Releases](https://github.com/amirhb259/47-framecore/releases); Pre-Releases sind dort so gekennzeichnet.
2. Beim ersten Start die kurze Einführung durchgehen (siehe unten).
3. nanos world starten, dann 47 FRAMECORE öffnen.
4. **START** drücken und die Windows-Abfrage nach Administratorrechten bestätigen.

### Erster Start

<p align="center">
  <img src="docs/screenshots/splash.png" alt="Startbildschirm von 47 FRAMECORE mit echtem Ladefortschritt" width="46%">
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
  <img src="docs/screenshots/onboarding-requirements.png" alt="Einführung, Schritt 1: Systemanforderungen für Zenkai RP laut Zenkai" width="32%">
  <img src="docs/screenshots/onboarding-stability.png" alt="Einführung, Schritt 2: Stabilitätstests mit OCCT bei Abstürzen und Freezes" width="32%">
  <img src="docs/screenshots/onboarding-finish.png" alt="Einführung, Schritt 3: weitere Hilfe und Abschluss" width="32%">
</p>

Updates kommen über GitHub, sind signiert und werden erst nach deiner Zustimmung installiert. Deinstallieren geht
über *Einstellungen → Apps*, offene Änderungen werden dabei zurückgesetzt.

**Voraussetzungen:** Windows 10 (ab 2004) oder 11, 64 Bit · CPU und Grafikkarte von AMD, NVIDIA oder Intel ·
nanos world. Eine separate .NET-Installation ist nicht nötig.

## Häufige Fragen

**Wie bekomme ich mehr FPS auf Zenkai?**
Zuerst die Grundlagen: aktueller Grafiktreiber, nanos world auf einer SSD, die Grafikeinstellungen im Spiel passend zu
deiner Hardware. 47 FRAMECORE kümmert sich um den Rest außerhalb des Spiels – Hintergrundprogramme, CPU-Kerne,
Energieplan, GPU-Priorität – und behält nur, was bei dir messbar hilft. Liegt die Grenze bei der Grafikkarte, hilft
meist nur eine niedrigere Einstellung im Spiel; das zeigt dir die Engpass-Anzeige.

**Was hilft gegen Mikroruckler?**
Ruckler haben viele Ursachen: Hintergrundprogramme, volle Auslagerungsdatei, zu wenig Grafikspeicher, Treiber-Interrupts
oder Shader-Kompilierung im Spiel. 47 FRAMECORE gleicht jede Frametime-Spitze mit diesen Quellen ab und sagt dir, was
es war – auch wenn es sich von außen nicht beheben lässt.

**Hilft das gegen Lag?**
Gegen Lag, der von deinem PC kommt (niedrige FPS, Hänger), ja – soweit das System die Ursache ist. Gegen hohen Ping oder
Server-Lag hilft kein Tool auf deinem Rechner.

**Funktioniert es auch auf anderen nanos-world-Servern?**
Ja. Das Tool erkennt den nanos-world-Prozess, nicht einen bestimmten Server. Gebaut und abgestimmt ist es für Zenkai RP.

**Verändert es das Spiel oder umgeht es Anti-Cheat?**
Nein. 47 FRAMECORE greift nicht in nanos world ein, liest keinen Spielspeicher und ändert keine Spieldateien. Das
optionale RTSS-Overlay ist ein separates Programm, das du selbst installierst; ob ein Server es erlaubt, prüfst du dort.

**Was kostet es?**
Nichts. 47 FRAMECORE ist kostenlos, ohne Werbung und ohne Konto.

**Can I use it in English?**
The interface is German only for now. The FAQ above covers the usual questions; issues in English are welcome.

## Dokumentation

- [Funktionsweise](docs/FUNKTIONSWEISE.md) – was gemessen und was geändert wird
- [ELITE SYSTEM MODE](docs/ELITE.md) – die tieferen Eingriffe und ihre Grenzen
- [Overlay](docs/OVERLAY.md) – Anzeigemodi, Vollbild und optionale RTSS-Ausgabe
- [Changelog](CHANGELOG.md) · [Sicherheit](SECURITY.md) · [Downloads für Integrationen](docs/DOWNLOADS.md) ·
  [Entwicklung](docs/ENTWICKLUNG.md)

## Lizenz und Hinweis

Kostenlose, proprietäre Software: nutzen ja, weitergeben, verändern oder verkaufen nein. Der Quellcode ist zur
Transparenz öffentlich. Details in der [LICENSE.md](LICENSE.md).

47 FRAMECORE ist ein unabhängiges Community-Projekt und steht in keiner Verbindung zu Zenkai RP oder nanos world.
