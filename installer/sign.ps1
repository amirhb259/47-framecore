<#
.SYNOPSIS
  Authenticode-signs one file with the release certificate (used by release.yml and by ISCC's SignTool hook).

.DESCRIPTION
  Reads the certificate path and password ONLY from the environment so that nothing secret appears on a command line
  that ISCC or the runner might log:
    CODESIGN_PFX_PATH   path to the decoded .pfx (written to RUNNER_TEMP by the workflow, deleted afterwards)
    CODESIGN_PASSWORD   password of the .pfx
  Optional: CODESIGN_TIMESTAMP_URL (default http://timestamp.digicert.com).
  Exits non-zero on any failure so that a release is never published half-signed.
#>
param(
    [Parameter(Mandatory = $true, Position = 0)][string]$File
)
$ErrorActionPreference = 'Stop'
# signtool exit codes are checked explicitly (retry loop) - PowerShell 7 must not turn them into terminating errors.
# Keep this file ASCII-only: ISCC runs it with Windows PowerShell 5.1, which reads BOM-less files as ANSI.
$PSNativeCommandUseErrorActionPreference = $false

if (-not (Test-Path -LiteralPath $File -PathType Leaf)) { throw "Datei zum Signieren nicht gefunden: $File" }
$pfx = $env:CODESIGN_PFX_PATH
if ([string]::IsNullOrWhiteSpace($pfx) -or -not (Test-Path -LiteralPath $pfx -PathType Leaf)) { throw 'CODESIGN_PFX_PATH ist nicht gesetzt oder die Datei fehlt.' }
if ([string]::IsNullOrEmpty($env:CODESIGN_PASSWORD)) { throw 'CODESIGN_PASSWORD ist nicht gesetzt.' }
$timestamp = if ([string]::IsNullOrWhiteSpace($env:CODESIGN_TIMESTAMP_URL)) { 'http://timestamp.digicert.com' } else { $env:CODESIGN_TIMESTAMP_URL }

# Newest x64 signtool from the Windows SDK (preinstalled on GitHub's Windows runners).
$signtool = Get-ChildItem -Path "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
    Sort-Object { [version]($_.Directory.Parent.Name) } -Descending | Select-Object -First 1
if (-not $signtool) { throw 'signtool.exe (Windows SDK) wurde nicht gefunden.' }

$attempt = 0
while ($true) {
    $attempt++
    & $signtool.FullName sign /fd sha256 /td sha256 /tr $timestamp /f $pfx /p $env:CODESIGN_PASSWORD /d '47 ZENKAI BOOSTER' $File | Out-Host
    if ($LASTEXITCODE -eq 0) { break }
    # Timestamp servers are occasionally unavailable - retry a few times before failing the release.
    if ($attempt -ge 4) { throw "signtool ist fehlgeschlagen (Exit-Code $LASTEXITCODE) fuer $File" }
    Start-Sleep -Seconds (5 * $attempt)
}

& $signtool.FullName verify /pa /q $File | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Signaturpruefung fehlgeschlagen fuer $File" }
Write-Host "Signiert: $File"
