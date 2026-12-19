# Generates src/Earshot.App/Assets/earshot.ico (16-256 px, PNG-compressed entries).
# The mark: an ink tile with a cream dot and three arcs, i.e. a sound reaching you (Avuna palette).
param([string]$Out = (Join-Path $PSScriptRoot '..\src\Earshot.App\Assets\earshot.ico'))

Add-Type -AssemblyName System.Drawing

function New-Mark([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)

    $r = [single]($size * 0.24)
    $rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc(0, 0, $d, $d, 180, 90)
    $path.AddArc($size - $d, 0, $d, $d, 270, 90)
    $path.AddArc($size - $d, $size - $d, $d, $d, 0, 90)
    $path.AddArc(0, $size - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect,
        ([System.Drawing.Color]::FromArgb(255, 0x2A, 0x26, 0x20)),
        ([System.Drawing.Color]::FromArgb(255, 0x15, 0x13, 0x10)), 90.0
    $g.FillPath($brush, $path)

    $white = [System.Drawing.Color]::FromArgb(255, 0xF4, 0xEF, 0xE6)
    $cx = $size * 0.30; $cy = $size * 0.5
    $dot = $size * 0.13
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $white), [single]($cx - $dot / 2), [single]($cy - $dot / 2), [single]$dot, [single]$dot)

    $stroke = [single][Math]::Max(1.2, $size * 0.075)
    $alphas = 255, 200, 140
    for ($i = 0; $i -lt 3; $i++) {
        $rad = $size * (0.17 + 0.135 * $i)
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb($alphas[$i], 0xF4, 0xEF, 0xE6)), $stroke
        $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
        $g.DrawArc($pen, [single]($cx - $rad), [single]($cy - $rad), [single]($rad * 2), [single]($rad * 2), -48, 96)
    }
    $g.Dispose()
    return $bmp
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) {
    $ms = New-Object System.IO.MemoryStream
    (New-Mark $s).Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    , $ms.ToArray()
}

New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$b); $w.Write([byte]$b); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Close()
Write-Host "Wrote $Out"
