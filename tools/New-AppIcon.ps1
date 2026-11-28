# Regenerates assets/47ZenkaiBooster.ico (black/red "47" tile, PNG-compressed sizes 16-256).
# Usage: powershell -NoProfile -File tools/New-AppIcon.ps1 -OutIco assets/47ZenkaiBooster.ico [-PreviewPng preview.png]
param([string]$OutIco, [string]$PreviewPng)
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-IconBitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'; $g.InterpolationMode = 'HighQualityBicubic'
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = [single]($s * 0.22); $pad = [single]([Math]::Max(0.5, $s * 0.02)); $w = [single]($s - 2 * $pad)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($pad, $pad, $r, $r, 180, 90); $path.AddArc($pad + $w - $r, $pad, $r, $r, 270, 90)
    $path.AddArc($pad + $w - $r, $pad + $w - $r, $r, $r, 0, 90); $path.AddArc($pad, $pad + $w - $r, $r, $r, 90, 90); $path.CloseFigure()
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0,0), (New-Object System.Drawing.PointF $s,$s), ([System.Drawing.Color]::FromArgb(255,0x1A,0x05,0x08)), ([System.Drawing.Color]::FromArgb(255,0x07,0x07,0x0A))
    $g.FillPath($bg, $path)
    # red accent border
    $penW = [single]([Math]::Max(1.0, $s * 0.045))
    $pen = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0,0), (New-Object System.Drawing.PointF $s,$s), ([System.Drawing.Color]::FromArgb(255,0xFF,0x2A,0x2A)), ([System.Drawing.Color]::FromArgb(255,0x7A,0x00,0x10))
    $g.DrawPath((New-Object System.Drawing.Pen $pen, $penW), $path)
    # "47" glyphs
    $fontName = 'Bahnschrift'; try { $null = New-Object System.Drawing.FontFamily $fontName } catch { $fontName = 'Segoe UI' }
    $font = New-Object System.Drawing.Font $fontName, ([single]($s * 0.50)), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat; $sf.Alignment = 'Center'; $sf.LineAlignment = 'Center'
    $rect = New-Object System.Drawing.RectangleF 0, ([single]($s * 0.03)), $s, $s
    $txt = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0,($s*0.25)), (New-Object System.Drawing.PointF 0,($s*0.8)), ([System.Drawing.Color]::FromArgb(255,0xFF,0x3B,0x30)), ([System.Drawing.Color]::FromArgb(255,0xE1,0x06,0x00))
    $g.DrawString('47', $font, $txt, $rect, $sf)
    $g.Dispose()
    return $bmp
}

$sizes = 16,24,32,48,64,128,256
$pngs = @()
foreach ($s in $sizes) {
    $b = New-IconBitmap $s
    $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($s -eq 256 -and $PreviewPng) { $b.Save($PreviewPng, [System.Drawing.Imaging.ImageFormat]::Png) }
    $b.Dispose()
    $pngs += ,@($s, $ms.ToArray())
}
# ICO container with PNG-compressed images (supported since Windows Vista)
$fs = [System.IO.File]::Create($OutIco); $bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $s = $p[0]; $data = $p[1]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$data.Length); $bw.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($p in $pngs) { $bw.Write([byte[]]$p[1]) }
$bw.Close()
"ok $OutIco"
