<#
.SYNOPSIS
  Converts LICENSE.md (single source of the license terms) into installer\Lizenz.rtf for the Inno Setup license page.

.DESCRIPTION
  Supports the Markdown subset used in LICENSE.md: "#"/"##" headings, paragraphs, block quotes, "-" bullets,
  "1." numbered items, **bold** and `code`. Output is plain RTF without colours, so the wizard's light or dark style
  decides the text colour. Deterministic: the same input always yields byte-identical output.

  -Check  compares instead of writing and fails when installer\Lizenz.rtf is out of date (used by CI).

.EXAMPLE
  powershell -NoProfile -File tools\New-LicenseRtf.ps1
  powershell -NoProfile -File tools\New-LicenseRtf.ps1 -Check
#>
[CmdletBinding()]
param(
    [string]$Source,
    [string]$Target,
    [switch]$Check
)
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 does not populate $PSScriptRoot inside parameter defaults.
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $Source) { $Source = Join-Path $root '..\LICENSE.md' }
if (-not $Target) { $Target = Join-Path $root '..\installer\Lizenz.rtf' }

function ConvertTo-RtfText([string]$text) {
    $sb = [System.Text.StringBuilder]::new()
    foreach ($ch in $text.ToCharArray()) {
        $code = [int]$ch
        if ($ch -eq '\' -or $ch -eq '{' -or $ch -eq '}') { [void]$sb.Append('\').Append($ch) }
        elseif ($code -lt 128) { [void]$sb.Append($ch) }
        else {
            # RTF \u takes a signed 16-bit value; '?' is the fallback for readers without Unicode support.
            if ($code -gt 32767) { $code -= 65536 }
            [void]$sb.Append('\u').Append($code).Append('?')
        }
    }
    $sb.ToString()
}

function ConvertTo-RtfInline([string]$text) {
    $out = [System.Text.StringBuilder]::new()
    $pattern = '(\*\*(?<b>.+?)\*\*)|(`(?<c>[^`]+)`)'
    $pos = 0
    foreach ($m in [regex]::Matches($text, $pattern)) {
        [void]$out.Append((ConvertTo-RtfText $text.Substring($pos, $m.Index - $pos)))
        if ($m.Groups['b'].Success) { [void]$out.Append('{\b ').Append((ConvertTo-RtfText $m.Groups['b'].Value)).Append('}') }
        else { [void]$out.Append('{\f1 ').Append((ConvertTo-RtfText $m.Groups['c'].Value)).Append('}') }
        $pos = $m.Index + $m.Length
    }
    [void]$out.Append((ConvertTo-RtfText $text.Substring($pos)))
    $out.ToString()
}

$lines = [System.IO.File]::ReadAllText((Resolve-Path $Source), [System.Text.UTF8Encoding]::new($false)) -replace "`r`n", "`n" -split "`n"

$body = [System.Text.StringBuilder]::new()
$para = [System.Collections.Generic.List[string]]::new()
$kind = ''   # p | quote | bullet | number
$number = ''

function Flush {
    if ($script:para.Count -eq 0) { return }
    $text = ConvertTo-RtfInline (($script:para -join ' ').Trim())
    switch ($script:kind) {
        'quote'  { [void]$script:body.Append("\pard\li360\sa120\i $text\i0\par`r`n") }
        'bullet' { [void]$script:body.Append("\pard\li360\fi-240\sa60\tx360 \bullet\tab $text\par`r`n") }
        'number' { [void]$script:body.Append("\pard\li360\fi-300\sa60\tx360 $($script:number)\tab $text\par`r`n") }
        default  { [void]$script:body.Append("\pard\sa120 $text\par`r`n") }
    }
    $script:para.Clear()
    $script:kind = ''
}

foreach ($raw in $lines) {
    $line = $raw.TrimEnd()
    if ($line -eq '') { Flush; continue }
    if ($line -match '^# (.+)$') { Flush; [void]$body.Append("\pard\sa160{\b\fs24 $(ConvertTo-RtfInline $Matches[1])}\par`r`n"); continue }
    if ($line -match '^## (.+)$') { Flush; [void]$body.Append("\pard\sb200\sa80\keepn{\b\fs22 $(ConvertTo-RtfInline $Matches[1])}\par`r`n"); continue }
    if ($line -match '^>\s?(.*)$') { if ($kind -ne 'quote') { Flush; $kind = 'quote' }; $para.Add($Matches[1]); continue }
    if ($line -match '^- (.+)$') { Flush; $kind = 'bullet'; $para.Add($Matches[1]); continue }
    if ($line -match '^(\d+)\. (.+)$') { Flush; $kind = 'number'; $number = "$($Matches[1])."; $para.Add($Matches[2]); continue }
    if ($line -match '^\s{2,}(.+)$' -and $kind -in @('bullet', 'number')) { $para.Add($Matches[1]); continue }
    if ($kind -eq '') { $kind = 'p' }
    $para.Add($line)
}
Flush

$rtf = "{\rtf1\ansi\ansicpg1252\deff0\uc1{\fonttbl{\f0\fswiss Segoe UI;}{\f1\fmodern Consolas;}}`r`n\viewkind4\f0\fs18`r`n" +
       $body.ToString() + "}`r`n"
$bytes = [System.Text.Encoding]::ASCII.GetBytes($rtf)

if ($Check) {
    $current = if (Test-Path $Target) { [System.IO.File]::ReadAllBytes((Resolve-Path $Target)) } else { [byte[]]@() }
    if ([Convert]::ToBase64String($current) -ne [Convert]::ToBase64String($bytes)) {
        throw "installer\Lizenz.rtf ist nicht aktuell - bitte 'tools\New-LicenseRtf.ps1' ausfuehren und committen."
    }
    Write-Output 'installer\Lizenz.rtf ist aktuell.'
} else {
    [System.IO.File]::WriteAllBytes([System.IO.Path]::GetFullPath($Target), $bytes)
    Write-Output "Geschrieben: $Target ($($bytes.Length) Bytes)"
}
