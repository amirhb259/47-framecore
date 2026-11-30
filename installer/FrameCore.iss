; =====================================================================================================================
;  47 FRAMECORE – Inno Setup 6 script
;
;  Build (from the repository root, after a self-contained publish to artifacts\publish):
;    ISCC.exe /DAppVersion=2.0.0 /DSourceDir="<abs path>\artifacts\publish" /O"<abs path>\artifacts\installer" installer\FrameCore.iss
;
;  Defines:
;    AppVersion           SemVer of the release (e.g. 2.0.0 or 2.1.0-beta.1). Defaults to the exe's file version.
;    SourceDir            folder with the self-contained publish output. Default: ..\artifacts\publish
;    UseSignTool          set by CI when an Authenticode certificate is available; requires
;                         ISCC "/Sframecoresign=powershell.exe -NoProfile -ExecutionPolicy Bypass -File <repo>\installer\sign.ps1 $f"
;    NoUninstallRestore   ONLY for installer smoke tests in throw-away environments: skips the "--restore-all" call
;                         on uninstall. Release builds never set it.
;
;  Install modes: per-machine (admin, default) or per-user via /CURRENTUSER or the install-mode dialog
;  (PrivilegesRequiredOverridesAllowed). The auto-updater runs this setup with
;  /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /NOCANCEL /DIR="<installDir>" [/CURRENTUSER].
; =====================================================================================================================

#define AppName        "47 FRAMECORE"
#define AppExeName     "47FrameCore.exe"
#define AppPublisher   "47 FRAMECORE"
#define AppRepoUrl     "https://github.com/amirhb259/47-framecore"

; x64compatible needs Inno Setup 6.3+; fail clearly instead of with an obscure directive error on an old compiler.
#if Ver < EncodeVer(6, 3, 0)
  #error Inno Setup 6.3 oder neuer wird benoetigt.
#endif

#ifndef SourceDir
  #define SourceDir    AddBackslash(SourcePath) + "..\artifacts\publish"
#endif

#if !FileExists(AddBackslash(SourceDir) + AppExeName)
  #error Publish-Ausgabe (47FrameCore.exe) im SourceDir nicht gefunden - zuerst dotnet publish ausführen.
#endif

#if !FileExists(AddBackslash(SourcePath) + "Lizenz.rtf")
  #error installer\Lizenz.rtf fehlt - zuerst tools\New-LicenseRtf.ps1 ausfuehren.
#endif

#ifndef AppVersion
  ; Fallback for local builds: "2.0.0.0" -> "2.0.0"
  #define _FileVer     GetVersionNumbersString(AddBackslash(SourceDir) + AppExeName)
  #define AppVersion   Copy(_FileVer, 1, RPos(".", _FileVer) - 1)
#endif

; Windows version resources need a purely numeric version: "2.1.0-beta.1" -> "2.1.0"
#if Pos("-", AppVersion) > 0
  #define NumericVersion Copy(AppVersion, 1, Pos("-", AppVersion) - 1)
#else
  #define NumericVersion AppVersion
#endif

[Setup]
; Fixed AppId – never change it, otherwise updates install side by side instead of replacing the existing version.
AppId={{A6FA9728-E12B-444C-9603-B776102294D3}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppRepoUrl}
AppSupportURL={#AppRepoUrl}/issues
AppUpdatesURL={#AppRepoUrl}/releases
AppCopyright=Copyright © 2025-2026 amirhb259
VersionInfoVersion={#NumericVersion}
VersionInfoProductVersion={#NumericVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoDescription={#AppName} Setup
VersionInfoCompany={#AppPublisher}
VersionInfoProductName={#AppName}

DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
DisableReadyPage=no
UsePreviousAppDir=yes
UsePreviousTasks=yes

; Admin by default (per-machine); /CURRENTUSER or the dialog switch to a per-user install without elevation.
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline dialog
; Only the update/rollback caches in %LOCALAPPDATA% are touched (cleanup on uninstall) – intended.
UsedUserAreasWarning=no

ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041

; Single-instance mutex of the app (App.xaml.cs: Local\47FrameCore.App; unprefixed = the session's Local namespace).
; Setup/uninstall ask to close a running booster first, so an active boost is ended and restored by the app itself.
; The update helper never holds this mutex and starts the setup only after the old instance has exited.
AppMutex=47FrameCore.App,47ZenkaiBooster.App
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
RestartIfNeededByRun=no

Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMANumBlockThreads=4

OutputBaseFilename=47FrameCore-Setup-x64
SetupIconFile=..\assets\47FrameCore.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
SetupLogging=yes
ShowLanguageDialog=auto
#if Ver >= EncodeVer(6, 6, 0)
WizardStyle=modern dark
#else
WizardStyle=modern
#endif
WizardSizePercent=100

#ifdef UseSignTool
SignTool=framecoresign
SignedUninstaller=yes
#endif

[Languages]
; License page: setup cannot continue until "Ich akzeptiere die Vereinbarung" is selected. The terms are German (legally
; binding version) for every language. Source: LICENSE.md -> tools\New-LicenseRtf.ps1 -> installer\Lizenz.rtf.
; Silent installs (/SILENT, /VERYSILENT - used by the in-app updater after the user clicked "Jetzt installieren") skip
; the page; the terms were accepted with the first interactive installation.
Name: "de"; MessagesFile: "compiler:Languages\German.isl"; LicenseFile: "Lizenz.rtf"
Name: "en"; MessagesFile: "compiler:Default.isl"; LicenseFile: "Lizenz.rtf"

[Messages]
de.LicenseLabel3=Bitte lies die folgenden Lizenzbedingungen. 47 FRAMECORE ist kostenlos; die Installation ist nur möglich, wenn du den Bedingungen zustimmst.
en.LicenseLabel3=Please read the following license terms (German, legally binding version). 47 FRAMECORE is free of charge; you must accept the terms to install it.

[CustomMessages]
de.RestoreSystemChanges=Systemänderungen werden zurückgesetzt …
en.RestoreSystemChanges=Restoring system changes …
de.LaunchAfterInstall=47 FRAMECORE jetzt starten
en.LaunchAfterInstall=Launch 47 FRAMECORE now

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Upgrades over an existing installation: remove the previous runtime files first so that no stale assemblies from an
; older .NET runtime or TraceEvent version survive. Only when the folder really contains our app.
Type: files;          Name: "{app}\*.dll";                Check: IsExistingInstallDir
Type: files;          Name: "{app}\*.deps.json";          Check: IsExistingInstallDir
Type: files;          Name: "{app}\*.runtimeconfig.json"; Check: IsExistingInstallDir
Type: filesandordirs; Name: "{app}\amd64";                Check: IsExistingInstallDir
Type: filesandordirs; Name: "{app}\x86";                  Check: IsExistingInstallDir
Type: filesandordirs; Name: "{app}\arm64";                Check: IsExistingInstallDir
; Rebranding 2.5.1: same AppId → in-place upgrade of "47 ZENKAI BOOSTER" (no parallel installation; UsePreviousAppDir keeps
; the existing install folder). Its shortcuts are replaced by the new ones; 47ZenkaiBooster.exe stays as compatibility
; launcher (older update helpers, Run/RunOnce values) and forwards to 47FrameCore.exe.
Type: files;          Name: "{autoprograms}\47 ZENKAI BOOSTER.lnk"
Type: files;          Name: "{autodesktop}\47 ZENKAI BOOSTER.lnk"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE.md"; DestDir: "{app}"; DestName: "LIZENZ.md"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Comment: "Independent Performance Engine for Zenkai RP"
Name: "{autodesktop}\{#AppName}";  Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; Settings → "Automatischer Start mit Windows" writes this per-user Run value; the uninstaller removes it (never creates it).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "47FrameCore"; Flags: uninsdeletevalue dontcreatekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "47ZenkaiBooster"; Flags: uninsdeletevalue dontcreatekey

[Run]
; Interactive installs only – the auto-updater starts the new version itself (with --post-update).
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
#ifndef NoUninstallRestore
; Revert every pending journaled system change and stop stale ETW sessions BEFORE the files are removed.
Filename: "{app}\{#AppExeName}"; Parameters: "--restore-all"; StatusMsg: "{cm:RestoreSystemChanges}"; Flags: runhidden waituntilterminated; RunOnceId: "RestoreAll"
#endif

[UninstallDelete]
; Large caches of the auto-updater (downloaded installers, rollback copy of the previous version).
; Logs, settings and the change journal stay so that a later reinstall can still restore pending changes.
Type: filesandordirs; Name: "{localappdata}\47FrameCore\updates"
Type: filesandordirs; Name: "{localappdata}\47FrameCore\rollback"
Type: filesandordirs; Name: "{localappdata}\47FrameCore\update-helper"
Type: files;          Name: "{localappdata}\47FrameCore\update-cache.json"
Type: files;          Name: "{localappdata}\47FrameCore\health-*.ok"
; Update leftovers of "47 ZENKAI BOOSTER" (its settings and journal stay, like the new ones).
Type: filesandordirs; Name: "{localappdata}\47ZenkaiBooster\updates"
Type: filesandordirs; Name: "{localappdata}\47ZenkaiBooster\rollback"
Type: filesandordirs; Name: "{localappdata}\47ZenkaiBooster\update-helper"
Type: files;          Name: "{localappdata}\47ZenkaiBooster\update-cache.json"
Type: files;          Name: "{localappdata}\47ZenkaiBooster\health-*.ok"
; Update-helper staging copy inside a per-machine install dir (normally removed by --restore-all; fallback here).
Type: filesandordirs; Name: "{app}\.update-helper"

[Code]
function IsExistingInstallDir: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\{#AppExeName}'));
end;

// Reboot recovery (App: RebootRecovery): while a boost has pending changes the app registers
// HKCU\...\RunOnce\47FrameCoreRecovery = "<exe>" --restore-all --at-logon. "--restore-all" below removes it after a
// complete restore and re-registers it when entries remain - after the files are gone it would point to a missing exe,
// so it is always deleted at the end of the uninstall (the journal itself stays for a later reinstall).
procedure RemoveRunOnceValue(const Name: String);
begin
  if RegValueExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', Name) then
  begin
    if RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\RunOnce', Name) then
      Log('RunOnce-Wert ' + Name + ' entfernt.')
    else
      Log('RunOnce-Wert ' + Name + ' konnte nicht entfernt werden.');
  end;
end;

// Both names: the value of "47 ZENKAI BOOSTER" (before the rebranding) points to the compatibility launcher.
procedure RemoveRebootRecoveryValue;
begin
  RemoveRunOnceValue('47FrameCoreRecovery');
  RemoveRunOnceValue('47ZenkaiBoosterRecovery');
end;

#ifndef NoUninstallRestore
// A per-user install uninstalls without elevation, but pending journal entries (left behind only when a boost could
// not be restored, e.g. after a crash) are system changes that need admin rights to revert (services, power plan,
// priorities of elevated processes). In that case run "--restore-all" elevated BEFORE [UninstallRun] and the file
// removal; the un-elevated [UninstallRun] entry afterwards is then a no-op. Entries serialise as {"kind": ...}.
function JournalHasPendingEntries: Boolean;
var
  Journal: AnsiString;
begin
  // The journal of "47 ZENKAI BOOSTER" counts too: "--restore-all" moves its entries over and restores them.
  Result := (LoadStringFromFile(ExpandConstant('{localappdata}\47FrameCore\journal.json'), Journal) and
             (Pos('"kind"', Journal) > 0)) or
            (LoadStringFromFile(ExpandConstant('{localappdata}\47ZenkaiBooster\journal.json'), Journal) and
             (Pos('"kind"', Journal) > 0));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usPostUninstall then
    RemoveRebootRecoveryValue;
  if (CurUninstallStep = usUninstall) and not IsAdmin and JournalHasPendingEntries then
  begin
    Log('Offene Systemänderungen gefunden - starte "--restore-all" mit Administratorrechten.');
    if ShellExec('runas', ExpandConstant('{app}\{#AppExeName}'), '--restore-all', ExpandConstant('{app}'),
                 SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Log(Format('"--restore-all" (elevated) beendet mit Code %d.', [ResultCode]))
    else
      Log(Format('"--restore-all" (elevated) nicht gestartet: %s', [SysErrorMessage(ResultCode)]));
  end;
end;
#else
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveRebootRecoveryValue;
end;
#endif
