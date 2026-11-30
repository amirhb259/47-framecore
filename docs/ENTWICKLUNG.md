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

## Release veröffentlichen (Maintainer)

1. Version in `Directory.Build.props` erhöhen und einen Abschnitt `## [x.y.z] – Datum` in `CHANGELOG.md` anlegen.
2. Committen und Tag pushen: `git tag vX.Y.Z && git push origin vX.Y.Z`.
3. GitHub Actions prüft, dass Tag und `Directory.Build.props` übereinstimmen, testet, baut die eigenständige Version,
   signiert optional per Authenticode, erstellt den Installer, führt einen Installations-/Deinstallationstest aus,
   erzeugt und signiert das Update-Manifest, prüft die Signatur gegen die Schlüssel in der App und veröffentlicht das
   Release mit genau drei Dateien: Installer, `update-manifest.json`, `update-manifest.json.sig`.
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
