# Entwicklung

## Aus dem Quellcode bauen

Voraussetzungen: Windows 10/11 x64, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (Version laut
`global.json`), für den Installer [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
dotnet build FrameCore.sln -c Release
dotnet test  FrameCore.sln -c Release

# eigenständige Version (ohne installierte .NET-Laufzeit) nach artifacts\publish
dotnet publish src\FrameCore\FrameCore.csproj -c Release -r win-x64 --self-contained true -o artifacts\publish

# Installer nach artifacts\installer
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DAppVersion=2.1.0 "/DSourceDir=$PWD\artifacts\publish" "/O$PWD\artifacts\installer" installer\FrameCore.iss
```

Die Versionsnummer steht einzig in `Directory.Build.props` und wird von App, Installer und Update-Manifest übernommen.

### Design-Vorschau (nur Debug-Build)

`ZB_UI_PREVIEW=ready|boost|adaptive|editor|sysprofile|update|…` füllt die Oberfläche mit gekennzeichneten
Beispieldaten, ohne Systemänderungen. `ZB_UI_SNAPSHOT=<pfad.png>` rendert das Fenster danach in eine PNG-Datei (für die
Screenshots im README).

## Screenshots und Demo-Modus

Für README-Bilder und Doku gibt es einen Demo-Modus (nur Debug-Builds, Release-Builds kennen ihn nicht). Er liest
nichts aus, was den PC oder Nutzer identifiziert: keine Spielerkennung (PIDs, Pfade), keine Hardware-Erkennung, keine
Update-Prüfung, keine echten Monitore. Alle Werte sind neutrale Beispieldaten (`Core/DemoMode.cs`).

```powershell
$env:ZB_DEMO = "1"; $env:ZB_UI_PREVIEW = "boost"        # ready | boost | details | ready+settings | boost+editor | ready+sysprofile
$env:ZB_UI_SIZE = "1280x800"; $env:ZB_UI_SNAPSHOT_SCALE = "2"; $env:ZB_UI_SNAPSHOT = "$PWD\shot.png"
dotnet run --project src/FrameCore -c Debug                # schreibt das Bild und beendet sich
```

Ohne `ZB_UI_SNAPSHOT` bleibt das Fenster offen; `--demo` als Argument startet nur den Demo-Modus ohne Beispielzustand.
Einstellungs-Bereich wählen: `ZB_UI_SETTINGS_TAB=general|game|appearance|overlay|updates`.

### Einführung (Onboarding)

Die Einführung gehört zur normalen Release-Version und erscheint beim ersten Start eines Windows-Benutzers. Fällig
ist sie, solange `config.json` den Wert `"Settings": { "OnboardingCompleted": false }` enthält. Diesen Wert schreibt
nur die allererste `config.json`. Fehlt der Eintrag (Konfiguration einer älteren Version), gilt die Installation als
bestehend und die Einführung wird nicht erzwungen. Erst „47 FRAMECORE STARTEN“ speichert `true`.

Für Screenshots gibt es drei Vorschauzustände, die den Abschluss nie speichern:

```powershell
$env:ZB_DEMO = "1"; $env:ZB_UI_PREVIEW = "onboarding"    # onboarding | onboarding2 | onboarding3 | onboarding-review
$env:ZB_UI_ONBOARDING_EXPAND = "1"                       # Anforderungs-Karten und erste Diagnose-Karte aufgeklappt
$env:ZB_UI_ONBOARDING_SCROLL = "250"                     # Seite scrollen (dip)
$env:ZB_UI_SIZE = "1280x800"; $env:ZB_UI_SNAPSHOT_SCALE = "2"; $env:ZB_UI_SNAPSHOT = "$PWD\docs\screenshots\onboarding-requirements.png"
dotnet run --project src/FrameCore -c Debug
```

Die README-Bilder entstehen so: `onboarding-requirements.png` mit `onboarding` und `EXPAND=1`,
`onboarding-stability.png` mit `onboarding2`, `EXPAND=1` und `SCROLL=250`, `onboarding-finish.png` mit `onboarding3`.

Laufzeittest im echten Fenster: `ZB_UI_ONBOARDING_SELFTEST=run` geht alle Seiten, Wartezeiten, Karten und den
Abschluss durch. Die Ergebnisse stehen als `SELFTEST ✔/✘` im Log. `close-early`, `expect-open` und `expect-closed`
prüfen das Verhalten über mehrere Starts. Ohne Demo-Modus schreibt `run` den Abschluss in die echte `config.json`;
vorher sichern.

### Startbildschirm und Hintergrundbetrieb

- `ZB_UI_SPLASH_SNAPSHOT=<pfad.png>` rendert den Startbildschirm 1,4 s nach dem Erscheinen in eine PNG-Datei.
  `ZB_UI_SPLASH_HOLD=<1–5>` hält ihn dafür auf diesem Startschritt (nur Debug). Im normalen Start gibt es keine
  Mindestanzeigedauer. Das Log enthält `Start bis zur ersten Darstellung: … ms`.
- `ZB_UI_NO_TRAY=1` hält Prüf- und Aufnahme-Instanzen sichtbar, auch wenn der Tray-Start eingeschaltet ist.
- `ZB_DEMO=1`, `ZB_UI_PREVIEW=boost` und `ZB_UI_EMERGENCY_SELFTEST=run` drücken die echte Notabschaltung per
  Tastatureingabe, minimiert und im Infobereich. Geprüft wird: genau eine Auslösung bei drei Tastendrücken, das Ende
  des Boosts, die Freigabe des Kürzels und dass kein automatischer Boost folgt. Die Rücksetzung selbst läuft über den
  normalen STOP-Weg.
- `ZB_DEMO=1`, `ZB_UI_PREVIEW=boost` und `ZB_UI_ZEROWASTE_SELFTEST=run` prüfen im echten Fenster Minimieren und
  Infobereich: kein UI-Timer, keine Binding-Updates, keine Animationen, die Messung läuft weiter. Nach dem
  Wiederherstellen müssen sofort die aktuellen Werte angezeigt werden, und es darf genau ein Timer laufen.

Demo-Modus, Design-Vorschau, Selbsttests und alle Beispieldaten werden nur in Debug-Builds kompiliert. Der Test
`Release_build_has_no_demo_mode_and_no_preview_entry_points` prüft das im Release-Build der CI.

## Release veröffentlichen (Maintainer)

1. Version in `Directory.Build.props` erhöhen und einen Abschnitt `## [x.y.z] – Datum` in `CHANGELOG.md` anlegen.
   Den Download-Link im README auf dieselbe Version setzen (`…/releases/download/vX.Y.Z/47FrameCore-Setup-x64.exe`,
   Pre-Release-Hinweis anpassen); ein Test prüft, dass Link und Version übereinstimmen.
2. Committen und Tag pushen: `git tag vX.Y.Z && git push origin vX.Y.Z`.
3. GitHub Actions prüft, dass Tag und `Directory.Build.props` übereinstimmen, testet, baut die eigenständige Version,
   signiert optional per Authenticode, erstellt den Installer, führt einen Installations-/Deinstallationstest aus,
   erzeugt und signiert das Update-Manifest, prüft die Signatur gegen die Schlüssel in der App und veröffentlicht das
   Release mit genau vier Dateien: `47FrameCore-Setup-x64.exe`, der byte-identische Übergangsname
   `47ZenkaiBooster-Setup-x64.exe` (nur für den Updater von Versionen bis 2.5.0), `update-manifest.json` und
   `update-manifest.json.sig`.
   Schlägt ein Schritt fehl, wird nichts veröffentlicht.

Benötigte Repository-Secrets: `UPDATE_SIGNING_KEY` (Pflicht, siehe [SECURITY.md](../SECURITY.md)); optional
`CODESIGN_PFX_BASE64` + `CODESIGN_PASSWORD` für Authenticode.

## Projektstruktur

```
src/FrameCore/         App (WPF, .NET 8)
  Core/                    Journal, Konfiguration, Wiederherstellung, Watchdog
  Engine/                  Spielerkennung, Boost-Sitzung, Vorab-Diagnose
  Adaptive/                Adaptive Core Engine (Kernel-ETW, A/B/A-Experimente)
  Hardware/                dynamische Hardwareerkennung (CPU-Topologie, RAM, Laufwerke, Plattform)
  Gpu/                     DXGI, AMD ADLX, NVIDIA NVML, PDH
  Monitoring/              Frame-Messung, Telemetrie, Engpass-Analyse
  Optimization/            Energie, Prozesse, CPU Sets, Dienste (alles journalisiert)
  Overlay/                 In-Game-Overlay (Fenster, Platzierung, Anzeigemodus, Tastenkürzel)
  Update/                  signierter Auto-Updater mit Rollback
  UI/, ViewModels/         Oberfläche
tests/FrameCore.Tests  xUnit-Tests
tools/ManifestSigner/      erstellt, signiert und prüft das Update-Manifest
installer/                 Inno-Setup-Skript und Signier-Hilfe
.github/workflows/         CI und Release
```

Weitere Dokumentation: [Architektur](ARCHITECTURE.md) · [Funktionsweise](FUNKTIONSWEISE.md) ·
[Overlay](OVERLAY.md) · [Download-Schnittstelle](DOWNLOADS.md) · [Sicherheit](../SECURITY.md)
