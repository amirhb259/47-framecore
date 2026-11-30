# ELITE SYSTEM MODE

Der Elite-Modus ist ein zusätzlicher Profi-Modus für Spieler, die mehr aus ihrem System holen wollen als mit dem
normalen Boost. Er greift deutlich tiefer in Windows ein – in den GPU-Scheduler, in die Verteilung der Prozessorkerne
zwischen Spiel und System und in die Energieverwaltung des Prozessors. Er bleibt dabei an dieselben Grundsätze gebunden
wie der Rest der App: **nur messbarer Nutzen, alles umkehrbar, nichts am Spiel selbst.**

## Aktivierung

Ab 2.5 gibt es keine eigene Aktivierung mehr. Der Elite-Modus gehört zum einen **START** und wird automatisch
einbezogen:

1. nanos world muss laufen und eindeutig erkannt sein (mehrstufige Spielerkennung: Pfad, Unreal-Struktur,
   Dateimetadaten, Prozessidentität, Spielfenster). Erst dann ist START verfügbar.
2. Der Startdialog nennt den Elite-Modus ausdrücklich. Die eine Zustimmung gilt für den gesamten Boost, danach
   fragt Windows nach Administratorrechten (UAC).
3. Beim Start misst die App kurz die Interrupt-Verteilung und liest Topologie und Energieplan. Bringt auf diesem PC
   mindestens eine Elite-Maßnahme etwas, wird der Modus einbezogen. Jede Maßnahme muss sich wie alle anderen im
   A/B/A-Test beweisen.

Beenden: STOP, Spiel schließen oder die **Notabschaltung `Strg + Umschalt + F12`** (systemweit, auch im Spiel, bei
minimiertem Fenster und im Infobereich; unter Einstellungen → Spiel & Boost änderbar). Seit 2.7.0 beendet die
Notabschaltung den **gesamten** Boost und setzt alle Änderungen zurück – nicht mehr nur die Elite-Maßnahmen. ELITE hat
keinen eigenen Schalter: Es gehört zum Boost und endet mit ihm.

**Koordination mit der übrigen Engine:** Elite-Prozessor-Energieverwaltung und Energieplan-Wechsel schreiben dieselben
Energieeinstellungen. Elite-Kernaufteilung und CPU-Set-Begrenzung von Hintergrundprozessen setzen dieselben
Standard-CPU-Sets. Beide Paare sind deshalb gegenseitig ausgeschlossen: Ist eine Maßnahme behalten, wird die andere
nicht getestet. Eine Notabschaltung während einer Messung beendet das laufende Experiment mit dem Boost; seine
Änderungen werden wie alle anderen zurückgesetzt.

## Maßnahmen

Jede Maßnahme ist ein eigener Kandidat der Adaptive Core Engine und durchläuft das A/B/A-Verfahren
(Basislinie → mit Änderung → Kontrolle ohne Änderung). Behalten wird sie nur, wenn FPS oder 1 % Lows messbar besser
werden und die Kontrollmessung zur Basislinie zurückfällt.

| Maßnahme | Schnittstelle | Hardwareabhängigkeit | Nicht angewendet, wenn … |
|---|---|---|---|
| **GPU-Scheduling-Priorität „Hoch“** für nanos world | `D3DKMTSetProcessSchedulingPriorityClass` (d3dkmthk.h, gdi32) | herstellerunabhängig (AMD, NVIDIA, Intel) | Schnittstelle fehlt; Spiel ist schon „Hoch“; FPS-Limit, VRAM-Druck oder falsche GPU. Nie „Echtzeit“. |
| **Kern-Aufteilung Spiel ↔ System** | `SetProcessDefaultCpuSets`, PDH `% DPC Time`/`% Interrupt Time` | P-/E-Kerne: Spiel auf P-Kernen · Dual-CCD-X3D: Spiel auf dem V-Cache-CCD · sonst: die 2 Kerne (ab 12 Kernen: 3) mit der meisten Interrupt-/DPC-Last werden Reserve | < 6 logische Prozessoren; Reserve > 35 % der Prozessoren |
| **Prozessor-Energieverwaltung** (aktiver Plan, nur Netzbetrieb) | `PowerWriteACValueIndex` | EPP → 0, Boost „Aggressiv“, Kernparken aus | Akkubetrieb; Temperatur-/Power-/Taktlimit aktiv; Boost vom Benutzer deaktiviert (bleibt so); Kernparken bei Dual-CCD-X3D (der AMD-Treiber parkt bewusst) |

Zusätzlich gilt alles aus dem normalen Boost (EcoQoS für Konkurrenten, Spielpriorität, High-QoS, Speicherpriorität bei
RAM-Druck, Datenträger-Drosselung) – ebenfalls nur bei messbarem Vorteil.

**Ausgenommen von der Kern-Aufteilung** (laufen weiter auf allen Kernen): Audio (`audiodg`, Voicemeeter), Eingabe und
Shell (`csrss`, `ctfmon`, `TextInputHost`, `explorer`), Anzeige (`dwm`), Netzwerk- und Systemdienste (`svchost` u. a.),
Sicherheit (Defender), Grafiktreiber-Dienste, Discord, OBS sowie alles, was die App generell nie anfasst (Anti-Cheat,
geschützte Prozesse, Bedienungshilfen, Peripherie-Software). Nur **aktive** Hintergrundprozesse (≥ 20 ms CPU pro Sekunde, höchstens 24)
werden verschoben; Prozesse, die sich selbst auf bestimmte Kerne beschränken, bleiben unverändert.

## Geprüft und bewusst nicht umgesetzt

| Idee | Warum nicht |
|---|---|
| Interrupt-Affinität (MSI-Modus / Affinity Policy) | Wird erst beim Neustart des Geräts wirksam – GPU, Netzwerk oder USB während des Spiels neu zu starten ist nicht vertretbar. Das Spiel weicht stattdessen den interruptlastigen Kernen aus. |
| HAGS umschalten | Erfordert einen Neustart. |
| Globale Timer-Auflösung | Seit Windows 10 2004 pro Prozess; ein fremder Prozess verbessert die Timer des Spiels nicht – Placebo. |
| Standby-Liste leeren / „RAM bereinigen“ | Verwirft Cache, den das Spiel danach erneut lesen muss. |
| `Win32PrioritySeparation` u. ä. Registry-Tweaks | Wirkung ohne Neustart nicht zuverlässig nachweisbar. |
| Eingriffe in den Spielprozess (Speicher, Threads, Code) | Ausgeschlossen – Anti-Cheat-Risiko und nicht Aufgabe eines Optimierers. |

## Kernel-Ebene: Analyse

Die Anforderung war, die tiefstmögliche **technisch sinnvolle** Ebene zu nutzen und einen eigenen Treiber nur zu bauen,
wenn er nachweislich nötig ist. Ergebnis der Prüfung:

- **Scheduler:** Windows bietet mit CPU Sets, Prozess-/Thread-QoS und Prioritätsklassen dokumentierte Steuerung, die der
  Kernel-Scheduler direkt umsetzt. Ein Treiber könnte den Scheduler nur durch undokumentierte Eingriffe (Kernel-Patches)
  beeinflussen – ausgeschlossen.
- **GPU-Scheduling:** Der Grafikkern (dxgkrnl) stellt seine Prioritätsklassen über `D3DKMT*` an den Benutzermodus bereit.
- **Interrupts/DPCs:** Messbar per PDH (pro Prozessor) und Kernel-ETW (pro Treiber, bereits im Engpassbericht).
  Verschieben ginge nur über die Geräte-Affinität mit Geräteneustart (s. o.) – auch ein eigener Treiber änderte daran
  nichts, ohne fremde Treiber zu manipulieren.
- **Energieverwaltung:** vollständig über die Power-API erreichbar.

**Ein eigener Kernel-Treiber ist daher nicht erforderlich und wird nicht ausgeliefert.** Er würde keine zusätzliche,
seriös erreichbare Leistung bringen, aber Angriffsfläche schaffen (ein Treiber mit Steuer-Schnittstelle ist ein
bevorzugtes Ziel für Rechteausweitung) und eine EV-Signierung plus Microsoft-Attestierung erfordern. Administratorrechte
allein ersetzen keine sichere Treiberarchitektur – deshalb arbeitet der Elite-Modus ausschließlich mit dokumentierten
Schnittstellen aus einem Benutzerprozess mit Administratorrechten.

## Sicherheit und Wiederherstellung

- **Änderungsjournal (write-ahead):** Jede Elite-Änderung wird mit ihrem Originalwert gespeichert, *bevor* sie
  angewendet wird (`EliteGpuPriority`, `EliteCpuSets`, `ElitePowerSetting`).
- **Rücknahme** per Notabschaltung, beim Beenden des Boosts, bei Spielende oder -absturz, durch den
  Wächterprozess bei einem Absturz der App, nach einem Neustart (einmalige Wiederherstellung bei der Anmeldung) und über
  `--restore-all` (auch bei der Deinstallation).
- **Journal-Schutz:** Das Journal ist benutzerschreibbar; die Wiederherstellung akzeptiert daher nur Einträge, die die App
  selbst erzeugt haben könnte (nur die drei Energieeinstellungen mit gültigem Wertebereich, nie GPU-Priorität „Echtzeit“,
  nur existierende CPU-Sets, Prozesse nur bei identischer Startzeit).
- **Akkubetrieb:** Energie-Änderungen werden nicht angewendet bzw. sofort zurückgenommen, sobald das Netzteil getrennt wird.

## Laufzeittest

Der Elite-Modus wird mit einem echten nanos-world-Lauf geprüft: Basis-FPS, 1 % Lows und Frametimes ohne Elite,
Aktivierung, A/B/A-Ergebnisse jeder Maßnahme, Systemstabilität und anschließend die vollständige Rücknahme (Journal leer,
Energieplanwerte, CPU-Sets und GPU-Priorität wieder im Ausgangszustand).
