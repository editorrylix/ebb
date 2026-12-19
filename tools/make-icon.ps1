# Renders the Earshot app icon (gradient tile + sound mark) at 16-256 px and packs Assets\earshot.ico.
# Usage: powershell -STA -File tools\make-icon.ps1 -OutIco src\Earshot.App\Assets\earshot.ico [-PreviewDir <folder>]
param([string]$OutIco, [string]$PreviewDir)
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

function Render-Icon([int]$s) {
    $dv = New-Object System.Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()
    $r = [double]$s * 0.24
    $rect = New-Object System.Windows.Rect 0, 0, $s, $s

    # Tile: violet -> magenta -> pink, diagonal.
    $stops = New-Object System.Windows.Media.GradientStopCollection
    $stops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.Color]::FromRgb(0x5B, 0x3D, 0xFF)), 0))
    $stops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.Color]::FromRgb(0xA4, 0x45, 0xFF)), 0.55))
    $stops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.Color]::FromRgb(0xFF, 0x4F, 0xA3)), 1))
    $bg = New-Object System.Windows.Media.LinearGradientBrush $stops, (New-Object System.Windows.Point 0, 0), (New-Object System.Windows.Point 1, 1)
    $dc.DrawRoundedRectangle($bg, $null, $rect, $r, $r)

    # Glass: a soft highlight over the top half and a faint inner edge.
    if ($s -ge 32) {
        $hl = New-Object System.Windows.Media.LinearGradientBrush ([System.Windows.Media.Color]::FromArgb(0x55, 255, 255, 255)), ([System.Windows.Media.Color]::FromArgb(0, 255, 255, 255)), 90
        $dc.PushClip((New-Object System.Windows.Media.RectangleGeometry $rect, $r, $r))
        $dc.DrawEllipse($hl, $null, (New-Object System.Windows.Point ($s * 0.3), ($s * 0.05)), ($s * 0.9), ($s * 0.55))
        $dc.Pop()
        $edge = New-Object System.Windows.Media.Pen (New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.Color]::FromArgb(0x40, 255, 255, 255))), ([Math]::Max(1, $s / 64))
        $inset = $edge.Thickness / 2
        $dc.DrawRoundedRectangle($null, $edge, (New-Object System.Windows.Rect $inset, $inset, ($s - 2 * $inset), ($s - 2 * $inset)), $r, $r)
    }

    # Mark: a dot (the source) and sound waves spreading right.
    $white = [System.Windows.Media.Brushes]::White
    $cx = $s * 0.285; $cy = $s * 0.5
    $dot = [Math]::Max(1.3, $s * 0.075)
    $dc.DrawEllipse($white, $null, (New-Object System.Windows.Point $cx, $cy), $dot, $dot)
    $waves = if ($s -le 20) { 2 } else { 3 }
    $thick = [Math]::Max(1.5, $s * 0.072)
    for ($i = 1; $i -le $waves; $i++) {
        $rr = $s * (0.12 + 0.135 * $i)
        if ($s -le 20) { $rr = $s * (0.16 + 0.19 * $i) }
        $alpha = [byte](255 - ($i - 1) * 60)
        $pen = New-Object System.Windows.Media.Pen (New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.Color]::FromArgb($alpha, 255, 255, 255))), $thick
        $pen.StartLineCap = 'Round'; $pen.EndLineCap = 'Round'
        $a = 0.78
        $g = New-Object System.Windows.Media.StreamGeometry
        $ctx = $g.Open()
        $ctx.BeginFigure((New-Object System.Windows.Point ($cx + $rr * [Math]::Cos(-$a)), ($cy + $rr * [Math]::Sin(-$a))), $false, $false)
        $ctx.ArcTo((New-Object System.Windows.Point ($cx + $rr * [Math]::Cos($a)), ($cy + $rr * [Math]::Sin($a))), (New-Object System.Windows.Size $rr, $rr), 0, $false, 'Clockwise', $true, $false)
        $ctx.Close()
        $dc.DrawGeometry($null, $pen, $g)
    }
    $dc.Close()
    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $s, $s, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($dv)
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object System.IO.MemoryStream
    $enc.Save($ms)
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = @{}
foreach ($s in $sizes) {
    $images[$s] = Render-Icon $s
    if ($PreviewDir) { [IO.File]::WriteAllBytes((Join-Path $PreviewDir "icon-$s.png"), $images[$s]) }
}

# ICO container with PNG-compressed entries (supported since Windows Vista).
$ms = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $ms
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($s in $sizes) {
    $len = $images[$s].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($s in $sizes) { $w.Write($images[$s]) }
$w.Flush()
[IO.File]::WriteAllBytes($OutIco, $ms.ToArray())
"wrote $OutIco ($($ms.Length) bytes)"


