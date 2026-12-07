<#
  Draws the launcher icon (original art: an angular cowl/visor mark on a dark chamfered plate) at 16-256 px and writes
  a multi-size .ico (PNG entries, Windows Vista+). Run by build.ps1 when assets\akvr.ico is missing.
#>
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-Frame([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $c = [Math]::Max(2, $s * 0.18)
    $plate = New-Object System.Drawing.Drawing2D.GraphicsPath
    $plate.AddPolygon([System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF $c, 0), (New-Object System.Drawing.PointF ($s - 0.5), 0),
        (New-Object System.Drawing.PointF ($s - 0.5), ($s - $c)), (New-Object System.Drawing.PointF ($s - $c), ($s - 0.5)),
        (New-Object System.Drawing.PointF 0, ($s - 0.5)), (New-Object System.Drawing.PointF 0, $c)))
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.Point 0, 0), (New-Object System.Drawing.Point 0, $s), ([System.Drawing.Color]::FromArgb(255, 18, 28, 37)), ([System.Drawing.Color]::FromArgb(255, 6, 9, 12))
    $g.FillPath($bg, $plate)
    if ($s -ge 32) { $g.DrawPath((New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 62, 198, 255)), ([Math]::Max(1, $s / 48))), $plate) }
    # the mark (same shape as the window's Emblem), inset
    $m = $s * 0.16; $w = $s - 2 * $m
    $pts = @(0.08,0.22, 0.24,0.04, 0.34,0.30, 0.66,0.30, 0.76,0.04, 0.92,0.22, 0.92,0.62, 0.50,0.96, 0.08,0.62)
    $poly = for ($i = 0; $i -lt $pts.Count; $i += 2) { New-Object System.Drawing.PointF ($m + $pts[$i] * $w), ($m + $pts[$i + 1] * $w) }
    $mark = New-Object System.Drawing.Drawing2D.GraphicsPath ([System.Drawing.Drawing2D.FillMode]::Alternate)
    $mark.AddPolygon([System.Drawing.PointF[]]$poly)
    foreach ($eye in @(@(0.22,0.48, 0.44,0.56, 0.44,0.62, 0.24,0.58), @(0.78,0.48, 0.56,0.56, 0.56,0.62, 0.76,0.58))) {
        $e = for ($i = 0; $i -lt $eye.Count; $i += 2) { New-Object System.Drawing.PointF ($m + $eye[$i] * $w), ($m + $eye[$i + 1] * $w) }
        $mark.AddPolygon([System.Drawing.PointF[]]$e)
    }
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 62, 198, 255))), $mark)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$frames = $sizes | ForEach-Object { ,(New-Frame $_) }
$fs = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $frames[$i].Length
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($f in $frames) { $bw.Write($f) }
$bw.Flush()
New-Item -ItemType Directory -Force -Path (Split-Path $Out) | Out-Null
[System.IO.File]::WriteAllBytes($Out, $fs.ToArray())
Write-Host "icon: $Out"
