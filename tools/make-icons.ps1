# Draws the "Gliding pill" icons (from the design canvas) and writes them as .ico files:
#   Assets\app.ico         the app icon: dark rounded square, blue pill with motion trails
#   Assets\tray-dark.ico   tray icon for a dark taskbar (white glyph)
#   Assets\tray-light.ico  tray icon for a light taskbar (dark glyph)
# Run after changing the drawing: powershell -ExecutionPolicy Bypass -File tools\make-icons.ps1
Add-Type -AssemblyName System.Drawing
$assets = Join-Path (Split-Path $PSScriptRoot) 'src\GlideWidget\Assets'

function RoundRect($g, $brush, [double]$x, [double]$y, [double]$w, [double]$h, [double]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $g.FillPath($brush, $path)
    $path.Dispose()
}

function Color($hex, [double]$opacity = 1) {
    $c = [System.Drawing.ColorTranslator]::FromHtml($hex)
    [System.Drawing.Color]::FromArgb([int](255 * $opacity), $c.R, $c.G, $c.B)
}

# Draws one size; shapes are given on the design's 48 (app) or 16 (tray) unit grid.
# Returns the .ico image data: PNG for 256 px, a classic 32-bit bitmap below that
# (older readers don't accept PNG at small sizes).
function Render([int]$size, [scriptblock]$draw) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    & $draw $g $size
    $g.Dispose()
    $stream = New-Object System.IO.MemoryStream
    if ($size -ge 256) {
        $bmp.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    } else {
        $w = New-Object System.IO.BinaryWriter $stream
        # BITMAPINFOHEADER; the height counts the colour rows plus the AND mask rows.
        $w.Write([uint32]40); $w.Write([int32]$size); $w.Write([int32]($size * 2))
        $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]0)
        $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
        $w.Write([uint32]($size * $size * 4 + $maskStride * $size))
        $w.Write([int32]0); $w.Write([int32]0); $w.Write([uint32]0); $w.Write([uint32]0)
        # Pixels bottom-up as BGRA, then an all-zero mask (alpha does the work).
        for ($y = $size - 1; $y -ge 0; $y--) {
            for ($x = 0; $x -lt $size; $x++) {
                $c = $bmp.GetPixel($x, $y)
                $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A)
            }
        }
        $w.Write((New-Object byte[] ($maskStride * $size)))
        $w.Flush()
    }
    $bmp.Dispose()
    , $stream.ToArray()
}

$app = {
    param($g, $size)
    $s = $size / 48.0
    $pill = Color '#60CDFF'
    if ($size -le 32) {
        # Simplified for small sizes: flat square, one trail.
        RoundRect $g (New-Object System.Drawing.SolidBrush (Color '#242424')) (4*$s) (4*$s) (40*$s) (40*$s) (10*$s)
        RoundRect $g (New-Object System.Drawing.SolidBrush $pill) (17*$s) (19*$s) (22*$s) (10*$s) (5*$s)
        RoundRect $g (New-Object System.Drawing.SolidBrush (Color '#60CDFF' 0.6)) (8*$s) (22.5*$s) (6*$s) (3*$s) (1.5*$s)
    } else {
        $rect = New-Object System.Drawing.RectangleF (4*$s), (4*$s), (40*$s), (40*$s)
        $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, (Color '#3A3A3A'), (Color '#161616'), 90
        RoundRect $g $bg (4*$s) (4*$s) (40*$s) (40*$s) (10*$s)
        RoundRect $g (New-Object System.Drawing.SolidBrush $pill) (17*$s) (19*$s) (22*$s) (10*$s) (5*$s)
        RoundRect $g (New-Object System.Drawing.SolidBrush (Color '#60CDFF' 0.6)) (8*$s) (20.5*$s) (6*$s) (2*$s) (1*$s)
        RoundRect $g (New-Object System.Drawing.SolidBrush (Color '#60CDFF' 0.35)) (10*$s) (25.5*$s) (4*$s) (2*$s) (1*$s)
    }
}

function Tray($hex) {
    {
        param($g, $size)
        $s = $size / 16.0
        RoundRect $g (New-Object System.Drawing.SolidBrush (Color $hex)) (6*$s) (5*$s) (9*$s) (6*$s) (3*$s)
        RoundRect $g (New-Object System.Drawing.SolidBrush (Color $hex 0.7)) (1*$s) (6*$s) (3.5*$s) (1.5*$s) (0.75*$s)
        RoundRect $g (New-Object System.Drawing.SolidBrush (Color $hex 0.45)) (2*$s) (8.5*$s) (2.5*$s) (1.5*$s) (0.75*$s)
    }.GetNewClosure()
}

# An .ico is a small header plus one PNG per size.
function WriteIco($path, [int[]]$sizes, [scriptblock]$draw) {
    $images = New-Object 'System.Collections.Generic.List[byte[]]'
    foreach ($size in $sizes) { $images.Add((Render $size $draw)) }
    $out = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $out
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
        $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($image in $images) { $w.Write($image) }
    $w.Flush()
    [System.IO.File]::WriteAllBytes($path, $out.ToArray())
    "wrote $path ($($sizes -join ', '))"
}

WriteIco (Join-Path $assets 'app.ico') @(16, 20, 24, 32, 40, 48, 64, 128, 256) $app
WriteIco (Join-Path $assets 'tray-dark.ico') @(16, 20, 24, 32) (Tray '#FFFFFF')
WriteIco (Join-Path $assets 'tray-light.ico') @(16, 20, 24, 32) (Tray '#1B1B1B')
