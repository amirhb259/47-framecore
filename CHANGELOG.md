# Changelog

Alle nennenswerten Änderungen an 47 FRAMECORE. Format nach [Keep a Changelog](https://keepachangelog.com/de/1.1.0/),
Versionierung nach [Semantic Versioning](https://semver.org/lang/de/).
Der Abschnitt einer Version wird beim Release automatisch in das signierte Update-Manifest und in die Release-Notizen übernommen.

## [Unreleased]

### Neu
- **ELITE REALTIME STABILIZER:** schnelle Ebene des SMART FPS STABILIZER, läuft in jedem Boost automatisch mit (kein
  neuer Schalter). Erkennt Ruckler oder eine Frametime-Verschlechterung, ordnet sie genau einem Verursacher zu (plötzliche
  CPU-Last, Datenträger, Speicher oder GPU-Nutzung eines anderen Programms) und drosselt nur diesen Prozess –
  protokolliert und umkehrbar (EcoQoS/Priorität, Speicherpriorität, GPU-Scheduling-Priorität).
  - **Ereignisgesteuert:** Frametime-Spitzen kommen direkt aus dem DXGI-ETW-Strom; der Eingriff wartet nicht auf den
    nächsten Messtakt. Schleichende Verschlechterungen werden gegen einen eingefrorenen Ruhewert erkannt.
  - **Wirksamkeitsprüfung** ohne vollen A/B/A-Zyklus: 10 s Messung, behalten nur bei messbar niedrigerer P99 ohne
    FPS-Verlust und nur, wenn der Verursacher dabei weiter aktiv ist – sonst sofortige Rücknahme.
  - **Extern oder spielintern:** Ruckler ohne äußere Ursache werden als spielintern (Shader, Streaming) erkannt und nicht
    behandelt. Bei DPC/ISR-Last nennt das Protokoll den Treiber, bei vollem Grafikspeicher die größten anderen Nutzer –
    ohne Eingriff.
  - **Lernen in der Sitzung:** Ein Programm, bei dem die Drosselung nachweislich gewirkt hat, wird beim nächsten
    Lastanstieg vorbeugend gedrosselt; ein Programm ohne messbare Wirkung wird nicht erneut angefasst.
  - Schutz vor Überreaktion: eindeutiger Verursacher, eine Maßnahme gleichzeitig, Sperrzeiten, Pause nach drei
    wirkungslosen Eingriffen; Rest-Ruckler nach einer wirksamen Drosselung heben sie nicht auf.
  - Gemessen auf einem Prüfstand (synthetisches Spiel, echter Lastprozess, alle Kerne belegt): Eingriff 1,3–2,0 s nach
    Lastbeginn, P99 109 → 47 ms, FPS 21 → 41–54. Eigenlast rund 0,1 ms je Messtakt, 4 ns je Frame, Prozessabfragen nur
    bei einer Störung. Ein Test unter echter Spiellast in nanos world steht noch aus.
- **Overlay über RTSS (optional):** Unter *Einstellungen → Overlay* lässt sich die Ausgabe über RivaTuner Statistics
  Server einschalten. Läuft RTSS, zeichnet RTSS die Werte direkt im Spiel, auch im echten exklusiven Vollbild.
  47 FRAMECORE übergibt nur den Text über die dokumentierte Shared-Memory-Schnittstelle von RTSS und greift selbst nicht in
  das Spiel ein. RTSS wird nie installiert oder gestartet; standardmäßig ist die Option aus.
  - Gleiche Messwerte, Reihenfolge, Farben und Layout wie das Overlay-Fenster (ohne Frametime-Diagramm). Position und Größe
    stellst du in RTSS ein.
  - Läuft RTSS nicht oder wird es beendet, übernimmt sofort wieder das Overlay-Fenster.
  - Nach einem Absturz von 47 FRAMECORE entfernen Watchdog bzw. der nächste Start den verwaisten RTSS-Eintrag.
  - Gemessen: rund 15 µs CPU-Zeit pro Aktualisierung, kein dauerhaft belegter Speicher.

## [2.7.0] – 2026-11-30

Pre-Release: Der Gameplay-Test auf Zenkai RP steht noch aus. Der Auto-Updater bietet diese Version deshalb noch nicht an.

### Neu
- **Globale Notabschaltung für den gesamten Boost** (Standard `Strg + Umschalt + F12`, änderbar unter
  *Einstellungen → Spiel & Boost*). Sie beendet alle Optimierungen, laufenden Experimente, ELITE und den Treiber-Limiter
  und setzt alle Änderungen über denselben Weg wie STOP zurück. Sie wirkt systemweit, auch im Spiel, bei minimiertem
  Fenster und im Infobereich (dann mit Windows-Benachrichtigung).
  - Pro Boost löst sie genau einmal aus; weitere Tastendrücke werden ignoriert.
  - Während des Starts bricht sie den Start ab und setzt zurück.
  - Danach startet kein automatischer Boost, bis du wieder START drückst oder 47 FRAMECORE neu startest.
  - Die bisherige ELITE-Notabschaltung entfällt. Das gespeicherte Tastenkürzel wird übernommen.
- **Neues Such-Radar:**
  - Saubere konzentrische Ringe mit Gradskala und ein gleichmäßiger 360°-Scan mit weich auslaufendem Schweif und
    dezenten Pulsen, in der Akzentfarbe des Themes.
  - Die Ebenen werden einmal gezeichnet und nur noch per Transformation bewegt (bis zu 60 FPS, ohne Layout-Arbeit).
  - Bei gefundenem Spiel rastet ein Ring auf die Mitte ein, und die START-Ansicht blendet sofort ein, ohne Wartezeit.
  - Der Suchstatus zeigt, was die Prozesserkennung wirklich tut. Das Radar zeigt keine erfundenen Treffer und hält beim
    Minimieren und im Infobereich an.
- **Overlay im Vollbild:**
  - 47 FRAMECORE unterscheidet jetzt Vollbild mit Windows-Vollbildoptimierung (Standard, Overlay erscheint über dem
    Spiel) von echtem exklusivem Vollbild (Vollbildoptimierung abgeschaltet).
  - Im echten exklusiven Vollbild erscheint das Overlay auf einem zweiten Monitor oder bleibt ausgeblendet, mit Hinweis
    und Abhilfe. Ein Fenster über dem Spiel würde es dort aus dem Vollbild werfen.
  - Alt-Tab, Auflösungs- und Moduswechsel platzieren das Overlay sofort neu.
  - Weiterhin keine Injection und keine Grafik-Hooks.

### Behoben
- **Abgeschnittene Buchstaben:** Kleine Beschriftungen verloren Details ihrer Glyphen, z. B. den Haken des „J“, sodass
  „Jitter“ wie „itter“ aussah. Ursache war `TextFormattingMode=Display` (Glyphen am Pixelraster ausgerichtet). Alle
  Texte nutzen jetzt `Ideal`.
- **Maximiertes Fenster:** Es überdeckte die Taskleiste, die unteren Kacheln und die Fußzeile lagen darunter. Die
  Größe richtet sich jetzt nach dem Arbeitsbereich des jeweiligen Monitors.
- **Frametime-Diagramm:** Die Kurve lief durch die Beschriftungen „144 FPS“ und „240 FPS“.
- Weitere Darstellungsfehler:
  - Die Tasten für Tastenkürzel waren in den Einstellungen gestreckt.
  - Der Anzeigemodus wurde bei längeren Bezeichnungen abgeschnitten.
  - Der Limiter-Status ist im Tooltip jetzt vollständig.
- Screenshot- und Prüfinstanzen starten nicht mehr im Infobereich, wenn dort der Tray-Start eingeschaltet ist (nur
  Debug).

### Geändert
- **Texte geprüft und vereinheitlicht:**
  - „Booster“ heißt jetzt durchgehend 47 FRAMECORE.
  - Der Limiter heißt einheitlich „Treiber-FPS-Limiter“.
  - Tastenkürzel werden einheitlich angezeigt (`Strg + O`), Tasten mit deutschen Namen (Leertaste, Entf, Bild ↑ …).
  - Interne Konfigurationsnamen sind aus den Texten verschwunden.
  - Hinweise passen jetzt zum tatsächlichen Verhalten: Spielerkennung aus, Pausieren von Diensten, Overlay im Vollbild.
- Der ELITE-Tooltip nennt den Grund, wenn ELITE nicht einbezogen wurde, und wird nach dem Boost zurückgesetzt. Nicht
  mehr genutzte Reste der früheren separaten ELITE-Aktivierung sind entfernt.
- Die Overlay-Tastenkürzel werden nur noch an einer Stelle geändert (*Einstellungen → Overlay*); der Editor zeigt sie an.

## [2.6.0] – 2026-11-30

Pre-Release: Der Gameplay-Test auf Zenkai RP steht noch aus. Der Auto-Updater bietet diese Version deshalb noch nicht an.

### Neu
- **Startbildschirm.** Schwarz mit roten Akzenten, animiertem 47-FRAMECORE-Logo und Ladebalken. Der Balken zeigt nur
  echte Startschritte: Konfiguration und Änderungsjournal, Spielerkennung und Hardwareanalyse, Design, Oberfläche,
  erste Darstellung. Der Startbildschirm läuft in einem eigenen Thread, bleibt also auch flüssig, während das
  Hauptfenster aufgebaut wird. Er schließt, sobald das Hauptfenster gezeichnet ist; es gibt keine Mindestanzeigedauer
  und keine künstliche Wartezeit. Danach blendet die Einführung oder das Dashboard weich ein. Beim Start im
  Infobereich erscheint er nicht.
- **Sparsamer Betrieb im Hintergrund.** Ist das Fenster minimiert oder im Infobereich, steht die gesamte Anzeige
  still: kein UI-Timer, keine Aktualisierung von FPS-Zahlen, Messwerten und Frametime-Graph, keine Hintergrund-,
  Partikel- oder Glow-Animationen, kein Countdown-Ring. Messung, Adaptive Core Engine, ELITE SYSTEM MODE,
  SMART FPS STABILIZER, Engpassanalyse, Overlay und Watchdog laufen unverändert weiter. Beim Wiederherstellen erscheinen
  sofort die aktuellen Werte, ohne aufgestaute Aktualisierungen.
- **Einführung beim ersten Start.** Statt des Dashboards erscheinen drei Seiten: die Systemanforderungen laut Zenkai
  (Minimum, Empfohlen, Oberklasse), Systemstabilität und Fehlerdiagnose mit Link zur offiziellen OCCT-Downloadseite und
  Anleitungen für VRAM-, GPU-, RAM- und CPU-Tests sowie weitere Hilfe bei Hardware-, Windows- und Treiberproblemen.
  „Weiter“ wird nach 10 bzw. 20 Sekunden frei. Die Wartezeit läuft auf einer monotonen Uhr. „47 FRAMECORE STARTEN“
  öffnet das Dashboard.
- Während der Einführung wird nichts am System geändert (START, Korrekturen und der automatische Boost warten) und es
  werden keine Administratorrechte verlangt.
- Der Abschluss wird atomar in `config.json` gespeichert. Wer vorher schließt, sieht die Einführung beim nächsten Start
  wieder. Bestehende Installationen bekommen sie nach einem Update nicht aufgezwungen.
- *Einstellungen → Allgemein → Einführung anzeigen* öffnet sie erneut, ohne Wartezeit. Während eines Boosts ist das
  nicht möglich.
- Tastatur (Tab, Leertaste/Enter, Alt+←/→, Esc beim erneuten Öffnen), kleine Fenster, DPI-Skalierung und
  „Animationen in Windows anzeigen“ werden unterstützt.

### Behoben
- Beim Beenden mit eingeschaltetem „Minimiert im Infobereich starten“ entstand eine unbehandelte Ausnahme, und es
  lief jedes Mal eine unnötige Notfall-Wiederherstellung. Jetzt beendet sich die App sauber.

### Geändert
- Demo-Modus und alle Beispieldaten werden nur noch in Debug-Builds kompiliert. Release-Builds enthalten keine
  simulierten Hardware- oder Leistungswerte mehr; ein Test prüft das.

## [2.5.1] – 2026-11-30

### Geändert
- **Neuer Name: 47 FRAMECORE.** Untertitel *Independent Performance Engine for Zenkai RP*, Slogan *ONE ENGINE. MAXIMUM
  PERFORMANCE.* Umbenannt sind Programm (`47FrameCore.exe`), Installer, Verknüpfungen, Repository (`47-framecore`),
  Datenordner, Overlay, Tray, Benachrichtigungen, Lizenz und Dokumentation.
- **Unabhängiges Community-Projekt:** Zenkai RP und nanos world beschreiben nur noch, für welches Spiel die Software
  gemacht ist. Sie gehören nicht zur Produktidentität, und es besteht keine Verbindung zu deren Betreibern.
- An den Optimierungen hat sich nichts geändert.

### Migration bestehender Installationen
- **Keine zweite Installation:** Das Update ersetzt „47 ZENKAI BOOSTER“ an Ort und Stelle (gleiche Installations-ID,
  bestehender Installationsordner). Alte Verknüpfungen werden durch neue ersetzt.
- **Einstellungen, Update-Schutz und GPU-Sicherung** werden aus `%LOCALAPPDATA%\47ZenkaiBooster` übernommen, ohne
  Vorhandenes zu überschreiben. Sitzungsprotokolle werden mitkopiert.
- **Offene Wiederherstellungsdaten** wandern Eintrag für Eintrag ins neue Änderungsjournal und werden wie gewohnt
  zurückgesetzt. Mit Administratorrechten geschieht das über den Schutz gegen Ordnerverknüpfungen. Alte
  Autostart- und Wiederherstellungs-Einträge werden entfernt, sobald nichts mehr offen ist.
- **Automatisches Update von 2.4.0/2.5.0:** `47ZenkaiBooster.exe` bleibt als kleiner Kompatibilitätsstarter erhalten
  und startet `47FrameCore.exe`. Ältere Update-Helfer, Autostart- und Neustart-Einträge funktionieren damit weiter.
  Das signierte Manifest nennt in der Übergangszeit den alten Installer-Namen, der Installer liegt unter beiden Namen
  bei.
- Eine noch laufende alte Version verhindert den Start der neuen; verwaiste ETW-Sitzungen der alten Version werden
  aufgeräumt.

## [2.5.0] – 2026-11-30

### Neu
- **Ein START für alles (Unified Boost Engine):** Es gibt nur noch einen START-/STOP-Knopf. Adaptive Core Engine,
  ELITE SYSTEM MODE, SMART FPS STABILIZER, Frame-Pacing, CPU-, GPU-, Speicher-, E/A-, Hintergrund- und
  Energieoptimierung laufen in einer koordinierten Sitzung. Nach dem Start ist nichts mehr einzuschalten.
- **Ein kompakter Startdialog** fasst alle Sicherheitsbestätigungen zusammen. Der Treiber-FPS-Limiter braucht dort ein
  eigenes, nie vorausgewähltes Häkchen und gilt nur für diesen Boost. Beim automatischen Boost bei Spielstart bleibt
  er aus.
- **Neues Dashboard:** eine klare Übersicht mit Spielstatus, Boost-Status in Alltagssprache („Testet: …“, „Optimiert –
  3 Maßnahmen aktiv“), FPS, 1 % Low, Frametime-Stabilität (0–100), Auslastung, Hauptengpass, aktiven Optimierungen und
  gemessenen Verbesserungen. Engpass-Analyse, Stabilizer-Metriken, Temperaturen, die Experimente der Adaptive Core
  Engine und das Protokoll stehen in aufklappbaren Bereichen unter *Details*.
- Großer START-Knopf mit Power-Symbol, einheitliche Vektor-Symbole, Abstände und Schriftgrößen in allen Themes,
  zurückhaltende Animationen. Während des Boosts stehen Hintergrund- und Partikeleffekte still, damit das Fenster dem
  Spiel keine Leistung nimmt.

### Geändert
- **ELITE SYSTEM MODE** hat keinen eigenen Aktivieren-Knopf mehr. Er wird beim Start automatisch einbezogen, wenn
  dieser PC profitiert. Die Notabschaltung per Tastenkürzel bleibt.
- **Engine-Koordination:** Energieplan-Wechsel und Elite-Prozessor-Energieverwaltung sowie CPU-Set-Begrenzung und
  Elite-Kernaufteilung schreiben dieselben Einstellungen. Ist eine Maßnahme behalten, wird die andere nicht getestet.
  Ändert sich der Systemzustand während einer Messung von außen (z. B. durch die Notabschaltung), wird das laufende
  A/B/A-Experiment verworfen statt verfälscht ausgewertet.
- Die Schalter für SMART FPS STABILIZER und Smart-Limiter im Dashboard entfallen. Der Stabilizer läuft immer mit, der
  Limiter nur mit der Zustimmung im Startdialog. Live-Umschaltungen während einer Messung sind damit ausgeschlossen.

## [2.4.0] – 2026-11-30

### Neu
- **SMART FPS STABILIZER** – Teil der Adaptive Core Engine, keine zweite Engine. Schalter im Dashboard mit Live-Status,
  erkannter Ruckler-Ursache und den tatsächlich gemessenen Verbesserungen.
  - **Stabilitätsanalyse:** Ruckler pro Minute, Frametime-Jitter, P95/P99/P99,9 und 0,1 % Low über 60 s. 0,1 % Low und
    P99,9 werden erst ab 2.000 Frames angezeigt, darunter ist die Stichprobe zu klein.
  - **Ursachenanalyse:** Jeder Ruckler wird zeitlich mit DPC/ISR-Last je Kern, harten Seitenfehlern, Grafikspeicher,
    Datenträgerlast und -latenz, Leserate des Spiels sowie CPU- und GPU-Last anderer Programme abgeglichen. Genannt wird
    nur ein Signal, das bei Rucklern deutlich häufiger erhöht ist als sonst. Fällt kein Signal mit den Rucklern zusammen,
    lautet die Diagnose ehrlich: im Spiel selbst (vermutlich Shader-Kompilierung oder Streaming), von außen nicht behebbar.
  - **Kernel-Messung bei Rucklern:** Bei einer Ruckler-Häufung startet sofort eine 3-s-Kernel-Messung, die den
    verursachenden Treiber oder Prozess zeigt. Höchstens alle 20 s und höchstens 6-mal in 5 Minuten, nie während einer
    Messphase.
  - **A/B/A-Messung nach Stabilität:** Bei aktiven Rucklern wird jede Maßnahme zuerst an Ruckler-Rate (statistisch
    signifikant) und Jitter gemessen, in längeren Messfenstern (30/30/20 s). Die Ø-FPS-Regeln bleiben als Rückfallebene.
  - **Ruckler zählen jetzt mit:** Ein einzelner Hänger über 250 ms macht eine Messung nicht mehr ungültig. Verworfen wird
    nur noch, wenn Hänger mehr als 5 % der Messung ausmachen (Ladevorgang).
  - **Passende Maßnahmen je Ursache**, alle über die bestehenden, A/B/A-geprüften Hebel: DPC → Priorität/QoS des Spiels
    (ELITE: Kernaufteilung); Auslagerung → Speicherpriorität; Datenträger und Streaming → Drosselung der
    Datenträger-Konkurrenten; CPU-Konkurrenz → EcoQoS/CPU Sets; GPU-Konkurrenz → neue Drosselung von Programmen mit
    GPU-Last. Die bisher ungenutzte GPU-Messung pro Prozess ist damit aktiv, aber nur bei hoher GPU-Last oder aktiven
    Rucklern.
  - **Wächter für behaltene Maßnahmen:** Verschlechtern sich 1 % Low und Ruckler 60 s lang gegenüber dem Wert beim
    Behalten, wird die Maßnahme sofort per A/B/A neu geprüft. Bei deutlichem Einbruch (30 s) wird sie sofort
    zurückgenommen. Höchstens einmal je 5 Minuten pro Maßnahme, nicht während eines Engpasswechsels.
  - **Präsentationsmodus und Latenz:** Anzeigemodus, VSync, Tearing-Flag (Flip-Modell), Bildwiederholrate und VRR
    werden erkannt, dazu Hinweise auf systembedingte Latenz (Fenstermodus, VSync ohne VRR, GPU dauerhaft am Limit,
    DPC-Last, Ready-Latenz). Es werden nur Hinweise gegeben, nichts wird geändert.
- **Smart-Limiter (optional, standardmäßig aus):** Begrenzt die Bildrate über den Treiber knapp unter die stabil
  erreichbare Rate. Bei VRR bleibt das Limit einige FPS unter der Bildwiederholrate, ohne VRR nie darüber. Schnittstellen:
  AMD Frame Rate Target Control (ADLX), NVIDIA Max Frame Rate (NVAPI-Profil), Intel Frame Limiter (IGCL). Keine
  Injection, keine Grafikänderung. Behalten wird das Limit nur bei messbar ruhigeren Frametimes. Übernimmt der Treiber
  das Limit nicht im laufenden Spiel, wird das erkannt und angezeigt. Ein selbst gesetztes Treiber-Limit hat immer
  Vorrang. Das Limit wird wie jede Änderung im Journal gesichert und beim Beenden, nach Abstürzen und bei der
  Deinstallation zurückgesetzt.
- **Lizenzbedingungen:** Die Software steht unter einer proprietären Freeware-Lizenz (`LICENSE.md`) – die Nutzung ist und
  bleibt kostenlos; Weitergabe, Veränderung und kommerzielle Vermarktung sind ohne Zustimmung nicht gestattet.
- **Zustimmung bei der Installation:** Der Installer zeigt die Lizenzbedingungen an; installiert wird erst nach „Ich akzeptiere
  die Vereinbarung“. Eine Kopie liegt als `LIZENZ.md` im Installationsordner.
- **Einstellungen → Rechtliches:** Lizenzbedingungen im Volltext, Hinweise zu Datenschutz und Sicherheit direkt in der App sowie
  Links zu Releases, Sicherheitsrichtlinie und Quellcode auf GitHub. Links öffnen sich immer ohne Administratorrechte im Browser.
  Einzige offizielle Bezugsquelle sind die GitHub Releases.

## [2.3.2] – 2026-11-28

### Geändert
- **Eindeutige Symbole in der Titelleiste:** Einstellungen (Zahnrad), Overlay anpassen (Bildschirm mit eingeblendetem
  Fenster), Systemprofil (Info-Symbol) und Nach Updates suchen (Pfeil nach unten im Kreis) – einheitlicher Stil, klare
  Tooltipps. Während der Updateprüfung pulsiert das Symbol, statt sich zu drehen.
- **Deutlichere Zustände** aller Symbolschaltflächen: Hover, Drücken, Tastaturfokus (Akzentrahmen) und aktiv (Bereich
  geöffnet bzw. Update verfügbar) – in allen Themes.

## [2.3.1] – 2026-11-28

### Geändert
- **Einstellungen neu aufgebaut:** fünf Bereiche – Allgemein, Spiel & Boost, Darstellung, Overlay, Updates – mit
  Navigation links, kurzen Beschreibungen, kompakten Abständen und sanftem Wechsel zwischen den Bereichen.
- **Sicherheit ist keine Option mehr:** „Bei Spielende automatisch wiederherstellen“ wurde entfernt. Wiederherstellung bei
  Spielende und nach Abstürzen, Wächterprozess und Wiederherstellung nach Neustart sind immer aktiv; die Einstellungen
  zeigen das ausdrücklich an.
- **Abhängigkeiten:** „Boost bei Spielstart“ ist nur mit automatischer Spielerkennung möglich (sonst ausgegraut, wird beim
  Abschalten der Erkennung mit deaktiviert); „Updates automatisch installieren“ nur mit automatischer Updatesuche.
- Der doppelte Schalter „Bei neuem Update benachrichtigen“ entfällt – Update-Hinweise folgen der Einstellung
  „Benachrichtigungen“; das Update-Symbol zeigt neue Versionen weiterhin immer an.
- **Tastenkürzel direkt in den Einstellungen:** Overlay ein/aus, Overlay verschieben und die Elite-Notabschaltung –
  per Klick aufnehmen, mit Konfliktprüfung untereinander.
- **Elite-Notabschaltung jetzt `Strg + Umschalt + F12`** (frei änderbar). Die bisherige Kombination mit Strg + Alt kollidierte
  auf deutschen Tastaturen mit AltGr.
- Overlay ein/aus und „Jetzt nach Updates suchen“ samt aktuellem Status direkt in den Einstellungen.

## [2.3.0] – 2026-11-28

### Neu
- **ELITE SYSTEM MODE:** zusätzlicher Profi-Modus mit deutlich tieferen Eingriffen – GPU-Scheduling-Priorität „Hoch“ für
  nanos world (dxgkrnl, herstellerunabhängig), Kern-Aufteilung zwischen Spiel und aktiven Hintergrundprozessen (P-/E-Kerne,
  3D-V-Cache-CCD oder der Kern mit der meisten gemessenen Interrupt-/DPC-Last als Reserve) und Prozessor-Energieverwaltung
  (EPP, Boost-Modus, Kernparken; nur Netzbetrieb). Nur bei eindeutig erkanntem Spiel, mit Administratorfreigabe und nach
  einem Bestätigungsdialog mit vollständiger Änderungsübersicht für den jeweiligen PC. Jede Maßnahme wird A/B/A-gemessen und
  nur bei messbarem Vorteil behalten. Notabschaltung `Strg+Alt+Umschalt+E`; Rücknahme bei Ausschalten, Spielende, Absturz,
  Neustart und Deinstallation. Audio-, Eingabe-, Netzwerk-, Anzeige- und Sicherheitsprozesse werden nie eingeschränkt.
  Geprüfte, aber bewusst nicht umgesetzte Ideen (Interrupt-Affinität, HAGS, Timer-Auflösung, RAM-Bereinigung,
  eigener Kernel-Treiber) werden im Dialog und in `docs/ELITE.md` begründet.
- **AMD-GPU-Telemetrie erweitert (ADLX):** Lüfterdrehzahl, Spannung und die vom Treiber gemeldeten Messbereiche
  (Temperatur, Hotspot, Leistung). Thermal- und Power-Limit werden daraus **abgeleitet** und ausdrücklich als abgeleitet
  gekennzeichnet – ADLX meldet keine Drosselgründe.
- **Intel-GPU-Telemetrie (IGCL):** Takt, Temperatur, Leistung, Auslastung und die vom Treiber **direkt gemeldeten**
  Drosselgründe (Leistung, Temperatur, Strom, Spannung).
- **Einstellungen** (Zahnrad oben rechts): Start mit Windows, minimierter Start im Infobereich (Tray-Symbol), automatische
  nanos-world-Erkennung, optionaler automatischer Boost bei Spielstart (einmalige Zustimmung, Administratorabfrage bleibt;
  der Elite-Modus startet nie automatisch), Wiederherstellung bei Spielende, automatisches Beenden nach Spielende,
  Update-Prüfung, Update-Hinweise und automatische Installation signierter Updates (nie während eines Boosts),
  Benachrichtigungen, Overlay und Tastenkürzel, Zurücksetzen. Alles wird sofort gespeichert und angewendet.
- **Themes:** Crimson Black, Midnight Blue, Obsidian, Royal Purple, Elite Gold, Arctic White und Custom (eigene
  Akzentfarbe) – mit Vorschau, sofort und ohne Neustart umschaltbar. Jedes Theme färbt die gesamte Oberfläche einheitlich:
  Dialoge, Buttons, Schalter, Diagramme, Statusanzeigen, Hintergrund und Animationen. Glow-Effekte wurden reduziert.

### Geändert
- **Robustere A/B/A-Messung:** Die beiden Messungen ohne Änderung müssen dieselbe Szene zeigen (max. ±5 %), der Effekt muss
  mindestens doppelt so groß sein wie diese Schwankung, eine Messung mit Szenenwechsel zwischen erster und zweiter Hälfte ist
  ungültig, FPS-Limits/VSync werden erkannt (dann zählen nur die 1 % Lows; ein Limit in nur einer Messung macht sie
  unvergleichbar). Alt+Tab wird viermal pro Sekunde geprüft; nach der Rückkehr ins Spiel wird erst eingeschwungen.
- Engpassbericht: Drosselgründe zeigen jetzt, ob sie vom Treiber gemeldet oder aus Sensorwerten abgeleitet sind.
- **Bestätigungsdialoge neu gestaltet:** deutlich kompakter, kurze Zusammenfassung statt Textblock, vollständige
  Änderungsliste und Sicherheitsinformationen unter „Details & Sicherheit“, dezente Einblend-Animation, einheitliche Buttons.
- Elite-Modus im Dashboard als kompakte Zeile mit Statuspunkt; Details im Tooltip. Der Startbildschirm und die
  Einstellungen weisen darauf hin, dass der Elite-Modus nach dem Boost-Start im Dashboard verfügbar ist.

### Behoben
- Unter „Aktive Optimierungen“ lagen der Hinweis „Keine …“ und die Plan-Hinweise übereinander, sobald keine Änderung
  aktiv war, aber Hinweise vorlagen (z. B. GPU-Limit).
- Bei kleinen Fenstern bzw. hoher Windows-Skalierung schrumpfte das Aktionsprotokoll auf eine abgeschnittene Zeile und
  die VRAM-Einheit wurde abgeschnitten.
- ELITE: Die GPU-Scheduling-Priorität wurde nie angeboten, weil die Abfrage mit zu geringen Prozessrechten erfolgte
  (dxgkrnl verweigert sie ohne PROCESS_SET_INFORMATION) – behoben und mit einem Live-Test abgesichert.
- Ein Boost startet nicht mehr, wenn das Änderungsjournal nicht beschreibbar ist (z. B. bei umgeleitetem Datenordner) –
  statt einer stillen Sitzung ohne Protokoll erscheint eine klare Meldung.
- Alle Programme aus dem Spielordner von nanos world sowie ein lokal gehosteter Server, das Steam-Overlay und der
  Steam-Dienst werden nie als Hintergrundlast behandelt. Die Elite-Kern-Reserve umfasst mindestens 2 Kerne und verschiebt nur
  Prozesse mit nennenswerter Last.
- Tests, die eine echte nanos-world-Installation oder besondere Prozessrechte brauchen, endeten bisher ohne Prüfung als
  „bestanden“. Sie werden jetzt als **übersprungen** gemeldet; CI und Release listen übersprungene Tests mit Grund in der
  Zusammenfassung und als Warnung.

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
