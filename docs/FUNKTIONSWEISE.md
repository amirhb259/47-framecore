# So funktioniert 47 FRAMECORE

Technische Details zu Ablauf, Adaptive Core Engine, Updates und allen Systemänderungen. Kurzüberblick: [README](../README.md).

## So funktioniert es

1. App starten – sie wartet auf `NanosWorld-Win64-Shipping.exe`.
2. Sobald das Spiel läuft: **Vorab-Diagnose** – welche GPU rendert das Spiel (iGPU-Falle), Windows-Grafikeinstellung,
   Energieplan, Treiber-FPS-Limits (AMD), Akkubetrieb, Speicherausbau und Laufwerkstyp. Kritisches lässt sich per Klick beheben.
3. **START** (nur bei eindeutig erkanntem Spiel) → ein kompakter Startdialog mit einer Zustimmung für alles (Adaptive Core Engine, ELITE SYSTEM MODE, SMART FPS STABILIZER) und einem gesonderten Häkchen für den optionalen Treiber-FPS-Limiter → UAC → der Boost läuft. Weitere Schalter gibt es nicht.
4. Die Übersicht zeigt FPS, 1 % Low, Frametime-Stabilität, Auslastung, den Hauptengpass, aktive Optimierungen und gemessene Verbesserungen. Unter *Details* stehen Engpass-Analyse, Stabilizer-Metriken, Temperaturen,
   die Experimente der **Adaptive Core Engine** und das Protokoll. FPS-Overlay im Spiel ein/aus: Schalter in der Statuskarte oder `Strg+O` im
   Booster-Fenster (kein globaler Hotkey – solange das Spiel den Fokus hat, kommt `Strg+O` beim Spiel an).
5. Spiel beenden oder **STOP** → alles wird zurückgesetzt.

### Adaptive Core Engine

- **Messen:** In kurzen Kernel-ETW-Fenstern (je ca. 3 s, danach Pause – kaum Eigenlast) wertet die Engine den
  Windows-Scheduler aus: Context Switches der Spiel-Threads, unfreiwillige Verdrängungen durch andere Prozesse,
  Ready-Latenz (p50/p99), DPC/ISR-Zeit je Treiber und je CPU sowie die Prozesse, die dem Spiel Rechenzeit wegnehmen.
- **Ausprobieren (A/B/A):** 15 s Basislinie → Maßnahme anwenden → 15 s Testphase → Maßnahme zurücknehmen → 10 s
  Kontrolle. Behalten wird nur, wenn **Ø FPS ≥ +2 %** (1 % Low nicht schlechter als −1 %) oder **1 % Low ≥ +4 %**
  (Ø FPS nicht schlechter als −1 %) und die Kontrollmessung ohne Maßnahme wieder auf das Ausgangsniveau fällt. Messungen
  mit Ladebildschirm, Rucklern über 250 ms, zu wenig Frames oder Spiel im Hintergrund zählen nicht.
- **Ersatzregel ohne FPS-Daten:** Liefert die Frame-Messung keine Werte, entscheidet die Engine (nur wenn die
  Kernel-ETW-Messung verfügbar ist) anhand der Scheduler-Messwerte der Spiel-Threads – gleicher A/B/A-Ablauf, niedriger
  ist besser.
  Behalten wird nur, wenn die **Ready-Latenz p99 ≥ 10 % sinkt** (Verdrängungen durch andere Prozesse höchstens +5 %)
  oder die **Verdrängungen ≥ 10 % sinken** (Ready-Latenz p99 höchstens +5 %) und die Kontrollmessung wieder zum
  Ausgangsniveau zurückfällt. Messungen mit Spiel im Hintergrund zählen auch hier nicht. Diese Regel belegt weniger
  Wartezeit des Spiels auf die CPU, aber keinen direkten FPS-Gewinn.
- **Maßnahmen:** Energieplan Höchstleistung, Spielpriorität „Höher als normal“, High-QoS für das Spiel, EcoQoS +
  niedrigere Priorität für konkurrierende Hintergrundprozesse (`DeprioritizeBackgroundProcesses`, Standard an),
  Hintergrundprozesse per CPU Sets auf wenige Kerne begrenzen (nur mit `UseCpuSetsForBackground`, Standard aus).
- **Nachprüfen:** Behaltene Änderungen werden alle 10 Minuten erneut geprüft und zurückgenommen, wenn sie nicht mehr helfen.

### SMART FPS STABILIZER (ab 2.4)

Der Stabilizer ist Teil der Adaptive Core Engine, es gibt keinen zweiten Optimierer. Er nutzt dasselbe Journal und
dieselben A/B/A-Experimente. Er läuft in jedem Boost mit. Der Treiber-Limiter braucht das gesonderte Häkchen im Startdialog.

- **Messen:** Ruckler pro Minute (Frame > 2× rollierender Median und ≥ 4 ms darüber), Jitter (mittlere Differenz
  aufeinanderfolgender Frametimes), P95/P99/P99,9 und 0,1 % Low über 60 s. 0,1 % Low und P99,9 erst ab 2.000 Frames.
- **Ursache finden:** Jede Sekunde werden die Ruckler mit den im selben Takt gemessenen Signalen abgeglichen: DPC/ISR je
  Kern, harte Seitenfehler, VRAM, Datenträgerlast und -latenz, Leserate des Spiels, CPU-Last im Hintergrund, GPU-Last
  anderer Programme. Als Ursache gilt ein Signal, das bei mindestens 35 % der Ruckler erhöht ist und deutlich seltener
  ohne Ruckler. Bei einer Ruckler-Häufung (≥ 3 in 5 s) kommt eine 3-s-Kernel-Messung dazu, höchstens alle 20 s und
  höchstens 6-mal in 5 Minuten. Eine neue Ursache wird erst nach 15 s angezeigt.
- **Bewerten:** Bei aktiven Rucklern messen die Experimente 30/30/20 s. Behalten wird, wenn die Ruckler-Rate um
  ≥ 25 % sinkt und das statistisch signifikant ist (Poisson-Vergleich, z ≥ 2, mindestens 8 Ruckler in der Basislinie)
  oder der Jitter um ≥ 10 % sinkt. Dabei dürfen Ø FPS höchstens 1 % und 1 % Low höchstens 2 % schlechter werden. Die
  Kontrollmessung muss den Effekt wieder verlieren. Sonst gelten die normalen FPS-Regeln.
- **Wächter:** Behaltene Maßnahmen werden laufend mit ihrer eigenen Testphase verglichen. Bei 60 s Verschlechterung
  folgt eine sofortige Neuprüfung, bei deutlichem Einbruch über 30 s die sofortige Rücknahme.
- **Smart-Limiter (opt-in):** Treiber-Bildratenlimit über AMD ADLX (FRTC), NVIDIA NVAPI (Profileinstellung
  „Max Frame Rate“) oder Intel IGCL (Frame Limiter). Ziel bei GPU-Limit: 5 % unter Ø FPS, sonst die Rate, die 95 % der
  Frames halten. Bei VRR bleibt das Limit einige FPS unter der Bildwiederholrate, ohne VRR nie darüber. Es kostet
  höchstens 20 % der darstellbaren Bildrate und wird nur über die Stabilität bewertet. Bleibt die Bildrate in der
  Testphase über dem Limit, übernimmt der Treiber es erst nach einem Spielneustart; das wird angezeigt und nicht erneut
  versucht. Ein eigenes Treiber-Limit hat immer Vorrang.
- **Nicht behebbar:** Ruckler durch vollen Grafikspeicher oder aus dem Spiel selbst (Shader-Kompilierung, Streaming)
  werden benannt, aber nicht „behandelt“. Es wird keine wirkungslose Maßnahme getestet.

### ELITE REALTIME STABILIZER (nächste Version, noch nicht veröffentlicht)

Die schnelle Ebene des Stabilizers. Sie läuft in jedem Boost mit, im selben Messtakt wie die Überwachung (1 s), mit
denselben Schaltern (SMART FPS STABILIZER und Drosselung von Hintergrundprozessen, beide Standard an). Einen eigenen
Schalter gibt es nicht. Wo das A/B/A-Experiment rund 50 s braucht, reagiert sie in Sekunden – aber nur auf eine
**eindeutig zuzuordnende** Störung.

1. **Erkennen:** eine Ruckler-Häufung (≥ 3 Spitzen in 5 s) **oder** ein beginnender Anstieg der Frametimes, noch bevor es
   ruckelt (P99 der letzten 3 s ≥ 1,3× der letzten 20 s und ≥ 3 ms höher). Gleichzeitig muss genau eine behebbare Ursache
   messbar sein: ein Sprung der Hintergrund-CPU-Last um mindestens einen ganzen Kern (bei ≥ 50 % Gesamtlast), hohe
   Datenträger-Latenz/-Auslastung (≥ 20 ms bzw. ≥ 85 %) oder harte Seitenfehler (≥ 300/s).
2. **Bestätigen:** Die Bedingung muss in zwei aufeinanderfolgenden Takten gelten. Dazwischen liefern zwei kurze
   Prozess-Schnappschüsse den einen Prozess, der die Last verursacht – mindestens 1,5× so viel wie der nächste. Gibt es
   keinen klaren Verursacher oder mehrere, passiert nichts.
3. **Eingreifen:** nur bei diesem Prozess, über dieselben protokollierten, umkehrbaren Maßnahmen wie die Engine: bei CPU-Last
   EcoQoS und eine Prioritätsstufe niedriger, bei Datenträgerlast niedrigere CPU- und Speicherpriorität, bei Speicherdruck
   niedrigere Speicherpriorität. Ein gerade laufendes A/B/A-Experiment wird verworfen, weil es zwei verschiedene
   Systemzustände vergleichen würde.
4. **Prüfen:** Nach 2 s Pause werden 10 s gemessen. Behalten wird nur, wenn die Ruckler-Rate auf höchstens die Hälfte und
   P99 auf höchstens 90 % fällt (bei beginnendem Anstieg: P99 auf höchstens 85 %), die Bildrate nicht mehr als 3 % sinkt und
   **der Prozess dabei weiter aktiv ist**. Hört seine Last von selbst auf, ist die Wirkung nicht nachweisbar – dann wird
   zurückgenommen, genau wie bei fehlender Verbesserung, Spiel im Hintergrund oder einer Ladepause.

**Schutz vor Überreaktion:** immer nur eine Maßnahme gleichzeitig in Prüfung, mindestens 15 s zwischen zwei Eingriffen,
10 Minuten Sperre für einen Prozess nach einer wirkungslosen Maßnahme, höchstens zwei Versuche je Prozess, 5 Minuten Pause
nach drei wirkungslosen Maßnahmen in Folge, höchstens 12 gehaltene Maßnahmen. Prozesse, die die Engine oder ELITE schon
angepasst haben, geschützte Prozesse, das Spiel und alles aus seinem Installationsordner bleiben unberührt. Verursacht ein
bereits gedrosselter Prozess erneut dieselben Ruckler, wird die Maßnahme als unwirksam zurückgenommen. Fallen die Ruckler mit
hoher DPC/ISR-Last oder fast vollem Grafikspeicher zusammen, gibt es keinen Eingriff, nur einen Hinweis im Protokoll.

Behaltene Maßnahmen bleiben bis zum Ende des Boosts und werden wie alle Änderungen bei STOP, Notabschaltung, Absturz
(Watchdog) oder Neustart zurückgesetzt. Jeder Eingriff, jede Prüfung und jede Rücknahme steht im Protokoll.

**Gemessen (Entwicklungsrechner):**

| Was | Ergebnis |
|---|---|
| Reaktionszeit, echter Prozess mit plötzlicher Last (4 Kerne) | Eingriff 2,0 s nach Lastbeginn (zwei Takte; angezeigt wird der ungünstigste Fall inkl. eines Takts) |
| Eigenlast im Normalbetrieb | zwei zusätzliche Frametime-Fenster je Takt, rund 0,1 ms CPU; keine Prozessabfragen |
| Eigenlast bei einer Störung | 4 Prozess-Schnappschüsse (2 zum Bestätigen, 2 zum Prüfen) à ca. 1,9 ms CPU bei 160 Prozessen |

**Grenzen (ehrlich):**

- Gemessen wurde mit einem echten Lastprozess, aber **synthetischen Frametimes**. Ein Test unter echter Spiellast in
  nanos world (Frametime-Stabilität, P99/P99,9 mit und ohne Eingriff) steht noch aus; die Wirkung auf echte Ruckler ist
  damit nicht belegt.
- „Vorausschauend“ heißt hier: Eingriff bei beginnendem Frametime-Anstieg plus messbarem Lastsprung – nicht eine Vorhersage
  von Rucklern, für die es noch kein Messsignal gibt.
- Die schnellste Reaktion sind zwei Messtakte (≈ 2 s). Einzelne Ruckler, die kürzer sind, kann keine Maßnahme von außen
  verhindern.
- Die 10-s-Prüfung ist kürzer als ein A/B/A-Experiment und hat keine Kontrollphase. Deshalb gilt sie nur, solange der
  Verursacher weiter aktiv ist, und alles Unklare wird zurückgenommen.
- Ohne Eingriffsmöglichkeit bleiben: Treiber-Interrupts (DPC/ISR), voller Grafikspeicher, Last durch das Spiel selbst
  und GPU-Konkurrenz durch andere Programme. Die GPU selbst und die Grafikeinstellungen fasst der Stabilizer nie an.
- Die Ein-/Ausgabe-Priorität eines fremden Prozesses lässt sich unter Windows nicht dokumentiert setzen; bei
  Datenträgerlast wirkt die Maßnahme indirekt über CPU- und Speicherpriorität.

## Updates

- Die App prüft 10 Sekunden nach dem Start und danach alle 6 Stunden über die GitHub-Releases-API, ob es eine neue
  Version gibt. Ein **pulsierender roter Punkt** am Update-Symbol oben rechts zeigt ein verfügbares Update an; unten
  steht die installierte Version.
- Klick auf das Symbol öffnet das Update-Fenster mit Changelog. **Installiert wird erst nach „Jetzt installieren“.**
- Ablauf: Download mit Fortschritt, Geschwindigkeit und Restzeit → Signatur- und Hash-Prüfung → laufender Boost wird
  zurückgesetzt → Installation → Neustart der App. Startet die neue Version nicht sauber, wird automatisch die
  vorherige Version wiederhergestellt (Rollback).
- Jedes Update ist kryptografisch signiert (ECDSA P-256) – Details in [SECURITY.md](SECURITY.md).

## Was geändert wird – und was nie

| Bereich | Maßnahme | Wann | Schnittstelle |
|---|---|---|---|
| GPU-Treiber | Radeon Chill aus (falls aktiv – Chill begrenzt die FPS) | ab Boost-Start | AMD ADLX |
| Dienste | Hintergrund-Downloads/Indexierung anhalten (Windows Update, BITS, Übermittlungsoptimierung, Suche …; Liste in `config.json`), Starttyp bleibt unverändert | ab Boost-Start | Service Control Manager |
| Energie | Höchstleistungsplan, min./max. Prozessorleistung 100 % (nur Netzbetrieb) | nur wenn messbar besser | `PowerSetActiveScheme`, `PowerWriteACValueIndex` |
| Spiel-CPU | Priorität „Höher als normal“, High-QoS für Prozess und Threads | nur wenn messbar besser | `SetPriorityClass`, `SetProcessInformation`/`SetThreadInformation` |
| OneDrive | Beenden während der Sitzung, danach Neustart ohne Administratorrechte (nur mit `CloseOneDriveDuringSession`, Standard aus) | ab Boost-Start | Desktop-Shell (`OneDrive.exe /shutdown`) |
| Hintergrund | EcoQoS + „Niedriger als normal“ bzw. (optional) CPU Sets für Prozesse, die dem Spiel Rechenzeit wegnehmen | nur wenn messbar besser | `SetProcessInformation`, `SetProcessDefaultCpuSets` |
| Hintergrund (GPU) | EcoQoS + „Niedriger als normal“ für Programme mit gemessener GPU-Last (SMART FPS STABILIZER) | nur wenn messbar besser | `SetProcessInformation`, `SetPriorityClass` |
| Bildratenlimit | Smart-Limiter (nur mit Opt-in): Treiber-Limit knapp unter der stabil erreichbaren Bildrate | nur wenn messbar stabiler | AMD ADLX FRTC, NVIDIA NVAPI DRS, Intel IGCL |
| Messung | Frametimes (DXGI-Present-Events wie PresentMon), Scheduler/DPC/ISR (Kernel-ETW), CPU/GPU-Telemetrie | während des Boosts | ETW, PDH, ADLX |

**Dauerhaft nur auf ausdrücklichen Klick:** Windows-Grafikeinstellung „Hohe Leistung“ für das Spiel (dasselbe wie
*Einstellungen → System → Anzeige → Grafik*). Das Original wird gesichert und bei der Deinstallation
automatisch wiederhergestellt (jederzeit auch manuell in den Windows-Grafikeinstellungen änderbar).

**Nie:** Echtzeit-Priorität, Übertakten/Undervolting/Power-Limits, Kernel-Treiber oder Kernel-Patches, Änderungen an
Dienst-Starttypen, Eingriffe in Anti-Cheat, Windows Defender oder System-Kernprozesse, die harte CPU-Affinität des
Spiels. (Nur der bestätigte [ELITE SYSTEM MODE](ELITE.md) setzt dem Spiel weiche Standard-CPU-Sets – A/B/A-geprüft und
vollständig umkehrbar.)

**Zurücksetzen:** Jede Änderung steht **vor** dem Anwenden in `%LOCALAPPDATA%\47FrameCore\journal.json`. Beim
Beenden des Boosts, durch einen Watchdog-Prozess nach einem Absturz, beim nächsten App-Start und bei der Deinstallation
wird alles wiederhergestellt.

### Dateien

| Pfad (`%LOCALAPPDATA%\47FrameCore\…`) | Inhalt |
|---|---|
| `logs\` | Protokolle (14 Tage) |
| `sessions\` | Messdaten je Boost als CSV |
| `config.json` | Einstellungen |
| `journal.json` | offene Systemänderungen (leer, wenn nichts aktiv ist) |
| `updates\`, `rollback\`, `update-helper\` | Update-Downloads, Sicherung der Vorversion und temporäre Kopie des Update-Helfers (werden bei der Deinstallation gelöscht) |

**Deinstallation:** über *Einstellungen → Apps*. Läuft der Booster noch, wirst du gebeten, ihn zuerst zu schließen.
Vorher werden alle offenen Änderungen zurückgesetzt (bei einer Installation „Nur für mich“ fragt Windows dafür nur dann
nach Administratorrechten, wenn tatsächlich noch Änderungen offen sind). Logs, Einstellungen
und Journal bleiben erhalten; den Ordner oben kannst du danach von Hand löschen.

## Realistische Erwartungen

Systemmaßnahmen bringen typischerweise **wenige Prozent** und vor allem **stabilere
Frametimes** – oft auch gar nichts, dann behält die Adaptive Core Engine auch nichts bei. Sehr niedrige FPS (z. B. 20)
haben fast immer eine konkrete Ursache, die die Diagnose sichtbar macht:

- **Spiel rendert auf der iGPU** (integrierte Prozessorgrafik statt dedizierter Grafikkarte) → Diagnose „kritisch“, Fix per Klick, Spiel neu starten.
- **Game-Thread-Limit** (Server-Skripte/Lua, viele Entities, große RP-Maps) → GPU-Auslastung niedrig, ein Kern voll.
  Dann limitiert der Server bzw. die Map, nicht dein PC.
- **FPS-Limit** im Treiber (FRTC/Chill) oder VSync bei niedriger Bildwiederholrate.
- **GPU-Limit** (Auflösung, Lumen/Nanite-Qualität) → GPU ≥ 92 %: Grafikeinstellungen oder Upscaling (FSR, DLSS, XeSS) anpassen.


## Hardwareabhängige Strategien

Der Booster erkennt die Hardware bei jedem Start dynamisch (Systemprofil-Symbol oben rechts) und passt seine Maßnahmen
daran an. Es gibt keine fest eingebauten Optimierungen für ein bestimmtes System.

| Erkannt | Verhalten |
|---|---|
| Hybrid-CPU (Intel P- und E-Kerne) | Hintergrundprozesse werden – falls CPU Sets aktiviert sind – auf die E-Kerne begrenzt; unter Windows 10 Hinweis auf den besseren Scheduler von Windows 11 |
| AMD mit zwei L3-Domänen unterschiedlicher Größe (Dual-CCD-X3D) | Hintergrundprozesse auf die CCD ohne 3D V-Cache, das Spiel behält den V-Cache-CCD |
| Mehrere gleich große L3-Domänen | Hintergrundprozesse auf die letzte CCD |
| Ein L3-Cache (Single-CCD, auch X3D) | Hintergrundprozesse auf die letzten logischen Prozessoren; ergibt die Aufteilung keinen Sinn, wird das Experiment übersprungen |
| Laptop im Akkubetrieb | Kein Energieplan-Experiment, behaltene Energieplan-Änderungen werden beim Ausstecken zurückgenommen, Hinweis in der Diagnose |
| Nur integrierte Grafik | Keine „falsche GPU“-Warnung, stattdessen realistische Hinweise |
| Spiel auf HDD, weniger als 16 GB RAM | Hinweis auf mögliche Nachlade-Ruckler bzw. Speicherengpässe |
| AMD-GPU | Telemetrie und Radeon-Chill-Erkennung über AMD ADLX |
| NVIDIA-GPU | Telemetrie über NVIDIA NVML (`nvml.dll` des Treibers) |
| Intel-GPU und alle anderen | Auslastung und VRAM über Windows-Leistungsindikatoren; Temperatur und Takt bleiben leer, wenn der Treiber sie nicht bereitstellt |

Fehlende Sensordaten werden nie geschätzt – sie erscheinen als „—“.

## Engpassgesteuerte Entscheidungen (ab 2.2)

Die Engine bewertet laufend mehrere Signale und benennt den Hauptengpass – nur mit gemessenen Werten:

| Engpass | Wichtigste Signale | Was die Engine tut |
|---|---|---|
| GPU / Bildraten-Limit / VRAM | GPU-Auslastung, VRAM belegt/gesamt, Bildraten-Obergrenze | keine CPU-Maßnahmen; Hinweis auf Grafikeinstellungen bzw. Upscaling |
| CPU / Game-Thread / Hintergrundlast | Gesamt- und Thread-Auslastung, Kernel-ETW (Verdrängungen, Ready-Latenz) | EcoQoS und Priorität für konkurrierende Prozesse, QoS/Priorität des Spiels, CPU Sets, Energieplan (nur Netzbetrieb) |
| RAM-Druck | verfügbarer Speicher, Commit, harte Seitenfehler | niedrigere Speicherpriorität für speicherhungrige Hintergrundprozesse – kein „RAM-Cleaner“ |
| Datenträger | Auslastung und Antwortzeit der Laufwerke, Ein-/Ausgabe des Spiels, Frametime-Spitzen | Prozesse mit viel Ein-/Ausgabe herabstufen, Indizierungsdienste pausieren |
| Takt-, Thermal-, Power-Limit | Windows-Indikator „% Performance Limit“, NVIDIA-Drosselgründe | kein Höchstleistungs-Energieplan; ein behaltener wird zurückgenommen |

Jeder Befund hat eine Eintritts- und Austrittsschwelle sowie Mindestdauern. Jede Maßnahme läuft als A/B/A-Experiment; abgelehnte
oder zurückgenommene Maßnahmen pausieren 5 Minuten, behaltene werden bei einem Engpasswechsel erneut geprüft.
AMD-Grafiktreiber melden keine Drosselgründe – Thermal-/Power-Limits der GPU sind dort nicht erkennbar und werden als
„nicht verfügbar“ angezeigt.
