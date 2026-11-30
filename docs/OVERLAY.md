# In-Game-Overlay

Das FPS-Overlay von 47 FRAMECORE ist ein **externes** Overlay: ein eigenes, kleines Fenster, das Windows über dem
Spiel darstellt. Es gibt **keine** DLL-Injection, keine Grafik-Hooks, keinen Zugriff auf den Speicher von nanos world und
keine Eingriffe in Anti-Cheat-Software. Für echtes exklusives Vollbild gibt es zusätzlich eine
[optionale Ausgabe über RTSS](#echtes-exklusives-vollbild-optionale-ausgabe-über-rtss).

## Bedienung

| Aktion | So geht's |
|---|---|
| Overlay ein/aus | Schalter im Dashboard, `Strg+O` im Booster-Fenster oder global `Strg+Umschalt+F10` |
| Bearbeiten (verschieben) | Overlay-Editor → „Position bearbeiten“ oder global `Strg+Umschalt+F11` |
| Pixelgenau verschieben | Im Bearbeitungsmodus Pfeiltasten (1 px), mit `Umschalt` 10 px; `Enter`/`Esc` beendet |
| Editor öffnen | Symbol oben rechts im Booster oder „Anpassen“ im Dashboard |

Beide globalen Tastenkürzel sind im Editor frei belegbar. Sie werden über `RegisterHotKey` registriert (kein
Tastatur-Hook). Ist eine Kombination bereits von einem anderen Programm belegt, zeigt der Editor das an.

## Wann ist das Overlay sichtbar?

Nur, wenn **eine** der folgenden Bedingungen gilt:

1. Ein Boost läuft (nur dann gibt es Messwerte), nanos world ist im Vordergrund und nicht minimiert.
2. Du hast im Editor ausdrücklich die **Desktop-Vorschau** eingeschaltet.
3. Du bearbeitest gerade die Position.

Ohne Live-Messung zeigt die Vorschau gekennzeichnete **Beispielwerte** – im Spiel werden nie Beispielwerte angezeigt.

## Editor

- **Position:** Monitor (automatisch der Monitor des Spiels oder fest gewählt), neun vordefinierte Positionen,
  Abstand in Pixeln (bei 100 % Skalierung), Drag & Drop, Einrasten an Rändern und Mitte, Sperren.
  Gespeichert wird die Ecke plus Abstand – bei einer anderen Auflösung oder DPI-Skalierung bleibt das Overlay an der
  gleichen Stelle relativ zur Ecke.
- **Darstellung:** Größe, Schriftgröße, Hintergrund-Deckkraft, Schrift-, Akzent- und Hintergrundfarbe, Rahmenstärke,
  Eckenradius, vertikales oder horizontales Layout, ausführliche oder kompakte Ansicht.
- **Messwerte (einzeln wählbar):** FPS, Ø FPS (Sitzung), 1 % Low, 0,1 % Low, Frametime, Frametime-Diagramm,
  CPU-/GPU-Auslastung, CPU-/GPU-Temperatur, CPU-/GPU-Takt, RAM, VRAM, Boost-Status.
- **Leistung:** Aktualisierung zwischen 0,5- und 4-mal pro Sekunde.

Alle Einstellungen werden pro Windows-Benutzer in `%LOCALAPPDATA%\47FrameCore\config.json` (Abschnitt `Overlay`)
gespeichert und bleiben bei Updates erhalten.

## Woher die Werte kommen

| Wert | Quelle |
|---|---|
| FPS, Lows, Frametime, Diagramm | DXGI-`Present`-Ereignisse (ETW) **nur des nanos-world-Prozesses** und nur der dominanten Swapchain – dieselbe Messung wie im Dashboard |
| Ø FPS | zeitgewichteter Durchschnitt aller Messfenster seit Boost-Start |
| CPU-Auslastung, CPU-Takt | Windows-Leistungsindikatoren der Boost-Sitzung |
| GPU-Werte | AMD ADLX, NVIDIA NVML oder Windows-Leistungsindikatoren (je nach Hersteller) |
| CPU-Temperatur | ACPI-Thermalzone von Windows. Viele Desktop-Mainboards stellen keine bereit – dann bleibt der Wert leer |
| RAM | `GlobalMemoryStatusEx` |

Das Overlay fragt die Hardware **nicht doppelt** ab: Es liest die Messwerte, die die Boost-Sitzung ohnehin erhebt.
Nur RAM und ACPI-Thermalzone liest es selbst – und nur, wenn der Wert eingeblendet und das Overlay sichtbar ist.
Ist das Overlay ausgeblendet, läuft kein Timer. Texte werden nur neu gesetzt, wenn sich der gerundete Wert ändert.
Ältere Messwerte als drei Messintervalle werden gedimmt und als **VERALTET** markiert.

**Frame Generation:** Ist in nanos world Frame Generation aktiv (aus den Spieleinstellungen gelesen), enthält die
FPS-Zahl auch generierte Frames. Über die Windows-Present-Ereignisse lassen sich native und generierte Frames nicht
unterscheiden – der Editor und das ausführliche Overlay weisen deshalb darauf hin.

## Vollbild: Ursache des bisherigen Problems

Das Overlay der Version 2.0 erschien auf dem Desktop, im Vollbild von nanos world aber nicht zuverlässig. Die Ursachen:

1. **Exklusives Vollbild.** nanos world (Unreal Engine 5) speichert den Anzeigemodus in
   `%LOCALAPPDATA%\NanosWorld\Saved\Config\Windows\GameUserSettings.ini` (`FullscreenMode`: 0 = exklusives Vollbild,
   1 = randloses Vollbild, 2 = Fenster). Im exklusiven Vollbild übernimmt das Spiel die Bildausgabe direkt; der
   Desktop Window Manager setzt dann keine anderen Fenster mehr zuverlässig darüber. **Kein externes Overlay ohne
   Grafik-Hook kann das umgehen.**
2. **Z-Reihenfolge.** Vollbild-Spielfenster sind selbst „top-most“ und rutschen bei jeder Aktivierung (Start, Alt+Tab,
   Ladebildschirm) vor andere top-most-Fenster. Version 2.0 stellte die eigene Reihenfolge nur etwa alle 20 Sekunden
   wieder her.
3. **Falscher Monitor.** Version 2.0 platzierte das Overlay immer auf dem Hauptbildschirm – lief das Spiel auf einem
   anderen Monitor, war es dort nie zu sehen.

Seit Version 2.1:

- Das Overlay folgt dem Monitor des Spiels (oder dem gewählten), berücksichtigt dessen Auflösung und DPI-Skalierung und
  reagiert auf Monitor- und Auflösungswechsel.
- Ein Vordergrund-Ereignis (`SetWinEventHook`, außerhalb des Spielprozesses) stellt die Z-Reihenfolge bei jedem
  Fokuswechsel sofort wieder her, zusätzlich bei jeder Aktualisierung, solange das Spiel vorne ist.
- Der Anzeigemodus wird automatisch erkannt (Shell-Status `SHQueryUserNotificationState`, Fenstergeometrie und
  Spieleinstellung). Bei exklusivem Vollbild erscheint im Dashboard und im Editor ein Hinweis, in nanos world unter
  *Einstellungen → Grafik* den Modus **Randloses Vollbild** zu wählen.
- Im normalen Betrieb ist das Overlay vollständig klick-durchlässig (`WS_EX_TRANSPARENT`, `WS_EX_NOACTIVATE`) und
  nimmt weder Maus- noch Tastatureingaben an. Nur im Bearbeitungsmodus ist es bedienbar.

Seit Version 2.7:

- **Vollbild ist nicht gleich Vollbild.** Windows 10 (ab 1803) und 11 führen Vollbild-Spiele standardmäßig über die
  *Vollbildoptimierung*: Die Swapchain läuft im Flip-Modell, der Desktop Window Manager kann sie zusammensetzen – das
  Overlay erscheint auch im „Vollbild“ von nanos world über dem Spiel. DirectX 12 kennt überhaupt kein klassisches
  exklusives Vollbild mehr.
- **Echtes exklusives Vollbild** gibt es nur, wenn die Vollbildoptimierung abgeschaltet ist – für das Spiel
  (Eigenschaften → Kompatibilität → „Vollbildoptimierungen deaktivieren“, Registry `AppCompatFlags\Layers` mit
  `DISABLEDXMAXIMIZEDWINDOWEDMODE`) oder global (`GameDVR_FSEBehaviorMode = 2`). 47 FRAMECORE liest diese Werte nur
  (ändert sie nie) und erkennt so den Fall, in dem kein externes Fenster über dem Spiel erscheinen kann.
- **Sichere Alternative:** Im echten exklusiven Vollbild legt sich das Overlay nicht über das Spiel – ein Fenster darüber
  würde das Spiel aus dem exklusiven Modus werfen (Flackern, Alt-Tab). Ist ein zweiter Monitor angeschlossen, erscheint
  das Overlay dort; sonst bleibt es ausgeblendet. Dashboard, Editor und ein einmaliger Hinweis sagen das offen und nennen
  die Abhilfe (randloses Vollbild oder Vollbildoptimierung wieder einschalten).
- **Alt-Tab, Auflösungs- und Moduswechsel:** Ein Positionsereignis (`EVENT_OBJECT_LOCATIONCHANGE`, nur für den
  Spielprozess, außerhalb des Spielprozesses) löst sofort eine Neuplatzierung und Neubewertung des Anzeigemodus aus –
  zusätzlich zum Vordergrund-Ereignis.
- **Unabhängig vom Hauptfenster:** Das Overlay läuft weiter, wenn das 47-FRAMECORE-Fenster minimiert oder im
  Infobereich ist (zur Laufzeit geprüft).

| Anzeigemodus | Overlay |
|---|---|
| Fenster, auch maximiert | über dem Spiel |
| Randloses Vollbild (DirectX 11 und 12, auch HDR und hohe Bildwiederholraten) | über dem Spiel – vom Desktop Window Manager zusammengesetzt |
| Vollbild mit Windows-Vollbildoptimierung (Standard) | über dem Spiel |
| Echtes exklusives Vollbild (Vollbildoptimierung aus) | über RTSS im Spiel, falls eingeschaltet und RTSS läuft; sonst auf einem zweiten Monitor oder ausgeblendet – mit Hinweis |

Keine DLL-Injection, keine Grafik-Hooks, kein Eingriff in nanos world oder Anti-Cheat durch 47 FRAMECORE – das gilt für
alle Modi.

## Echtes exklusives Vollbild: optionale Ausgabe über RTSS

### Welche Wege es gibt

| Weg | Funktioniert im exklusiven Vollbild | Bewertung |
|---|---|---|
| Externes Fenster (bisher) | nein | Windows setzt im exklusiven Modus kein anderes Fenster über das Spiel |
| Eigener DirectX-11/12-Hook (`Present` abfangen, per DLL in nanos world) | ja | **ausgeschlossen:** greift in den Spielprozess ein. nanos world plant laut Roadmap ein Anti-Cheat (Easy Anti-Cheat); ein selbst gebauter Hook würde früher oder später als Manipulation gelten. |
| Overlays der Grafiktreiber (AMD Adrenalin, NVIDIA App, Intel Graphics Software) | ja | haben keine Schnittstelle, über die ein anderes Programm eigene Werte einblenden kann |
| Xbox Game Bar Widget | nicht geprüft | bräuchte ein eigenes Widget-Paket aus dem Microsoft Store; nicht weiter verfolgt |
| **RivaTuner Statistics Server (RTSS)** | ja | verbreitetes, eigenständiges Overlay-Programm mit dokumentierter Schnittstelle für fremde Texte (genutzt u. a. von MSI Afterburner, HWiNFO, AIDA64). Hook und Darstellung übernimmt RTSS, nicht 47 FRAMECORE. |

47 FRAMECORE nutzt deshalb RTSS als **optionale** Ausgabe.

### So funktioniert es

- Einschalten unter *Einstellungen → Overlay → Overlay über RivaTuner Statistics Server (RTSS)*. Standardmäßig aus.
- RTSS installierst und startest du selbst (offizielle Quelle: [Guru3D](https://www.guru3d.com/download/rtss-rivatuner-statistics-server-download/)).
  47 FRAMECORE installiert, startet oder konfiguriert RTSS nie.
- Läuft ein Boost und läuft RTSS, schreibt 47 FRAMECORE seinen Overlay-Text in einen eigenen Eintrag der Shared Memory
  `RTSSSharedMemoryV2` (RTSS-SDK). RTSS zeichnet ihn im Spiel – in allen Anzeigemodi, nicht nur im exklusiven Vollbild.
  Das Overlay-Fenster bleibt dann ausgeblendet, damit die Werte nicht doppelt erscheinen.
- Messwerte, Reihenfolge, Farben, kompakte/ausführliche Ansicht und vertikales/horizontales Layout kommen aus dem
  Overlay-Editor. Das Frametime-Diagramm gibt es nur im Fenster. **Position und Größe** stellst du in RTSS ein
  (On-Screen-Display-Position und Zoom).
- Läuft RTSS nicht oder wird es beendet, übernimmt sofort wieder das Overlay-Fenster. Editor, Positionsbearbeitung und
  Desktop-Vorschau nutzen immer das Fenster.
- Boost-Ende, Overlay aus, Notabschaltung oder Beenden entfernen den Eintrag sofort. Nach einem Absturz von
  47 FRAMECORE entfernt ihn der Watchdog, spätestens der nächste Start. Es wird nur der eigene Eintrag (`47FrameCore`)
  angefasst.
- Aufwand: Die Shared Memory wird pro Aktualisierung kurz geöffnet und wieder geschlossen (wie im RTSS-SDK). Gemessen
  rund 15 µs CPU-Zeit pro Aktualisierung, also etwa 0,003 % eines Kerns bei zwei Aktualisierungen pro Sekunde. Der Text
  wird nur neu geschrieben, wenn er sich ändert. Ohne Boost oder mit ausgeschalteter Option läuft nichts.

### Wichtig vor dem Einschalten

- RTSS hängt sich selbst in die Grafikausgabe von Spielen ein. Das ist bei vielen Anti-Cheat-Systemen erlaubt, aber nicht
  bei allen. Ein Anti-Cheat ist für nanos world laut Roadmap geplant (Stand November 2026), aber noch nicht aktiv. Ob Zenkai RP Overlays wie
  RTSS erlaubt, konnten wir nicht verbindlich klären: In öffentlich zugänglichen Quellen fanden sich keine Regeln dazu.
  Prüfe das Regelwerk des Servers oder frag im Support nach, bevor du RTSS dort nutzt.
- RTSS kann mit anderen Overlays (Discord, Steam, Treiber-Overlays) kollidieren. Das ist Sache von RTSS; abschalten lässt es
  sich jederzeit über den Schalter oder durch Beenden von RTSS.

### Getestet

- Automatisierte Tests gegen eine nachgebildete RTSS-Shared-Memory: freien Eintrag belegen, Eintrag 0 und fremde Einträge
  nie anfassen, Text nur im eigenen Eintrag, Sperre (`dwBusy`) beachten, alte RTSS-Versionen (256 Zeichen), unbekannte
  Layouts ignorieren, Freigabe nach Absturz, Textformat.
- **Noch nicht getestet:** die Darstellung mit echtem RTSS im laufenden nanos world, im exklusiven Vollbild, auf mehreren
  Monitoren und mit Alt-Tab. Auf dem Entwicklungsrechner ist RTSS nicht installiert. Bis dieser Test erfolgt ist, gilt die
  RTSS-Ausgabe als ungeprüft.

> Hinweis: Diese Tabelle beschreibt das Verhalten von Windows. Getestet wurde mit automatisierten Tests (Platzierung,
> DPI, Monitorwahl, Erkennung des Anzeigemodus und der Vollbildoptimierung, Tastenkürzel) und zur Laufzeit auf einem
> Desktop-System mit einem Monitor (Overlay bei minimiertem Hauptfenster und im Infobereich). Ein Test mit laufendem
> nanos world in allen Modi und auf mehreren Monitoren steht noch aus.
