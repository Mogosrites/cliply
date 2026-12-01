# Generates the Stream Deck plugin images (plugin/category/action icons and key images incl. @2x).
# Usage: powershell -ExecutionPolicy Bypass -File tools\make-streamdeck-assets.ps1
param([string]$OutDir = (Join-Path $PSScriptRoot '..\src\Cliply.StreamDeck\plugin\imgs'))
Add-Type -AssemblyName System.Drawing
foreach ($d in $OutDir, "$OutDir\actions", "$OutDir\keys") { New-Item -ItemType Directory -Force $d | Out-Null }

$white = [System.Drawing.Color]::White
$violet = [System.Drawing.Color]::FromArgb(255, 124, 92, 255)
$red = [System.Drawing.Color]::FromArgb(255, 255, 77, 94)
$amber = [System.Drawing.Color]::FromArgb(255, 255, 181, 71)
$grey = [System.Drawing.Color]::FromArgb(255, 120, 122, 132)

function New-Canvas([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([System.Drawing.Color]::Transparent)
    return @($bmp, $g)
}

function Draw-KeyBackground($g, [int]$s) {
    $rect = New-Object System.Drawing.Rectangle 0, 0, $s, $s
    $c1 = [System.Drawing.Color]::FromArgb(255, 34, 34, 44); $c2 = [System.Drawing.Color]::FromArgb(255, 18, 18, 24)
    $b = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $c1, $c2, 90.0
    $g.FillRectangle($b, $rect)
}

# Glyphs drawn in a unit box: (cx, cy, r) = center and radius relative to size
function Draw-Glyph($g, [string]$glyph, [float]$cx, [float]$cy, [float]$r, $color) {
    $pen = New-Object System.Drawing.Pen $color, ([Math]::Max(1.5, $r * 0.16))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
    $brush = New-Object System.Drawing.SolidBrush $color
    switch ($glyph) {
        'replay' {
            $g.DrawArc($pen, $cx - $r, $cy - $r, 2 * $r, 2 * $r, -50, 290)
            $a = -50 * [Math]::PI / 180; $ex = $cx + $r * [Math]::Cos($a); $ey = $cy + $r * [Math]::Sin($a); $h = $r * 0.55
            $g.FillPolygon($brush, @((New-Object System.Drawing.PointF ($ex - $h * 0.15), ($ey - $h * 0.95)), (New-Object System.Drawing.PointF ($ex + $h * 0.85), ($ey + $h * 0.15)), (New-Object System.Drawing.PointF ($ex - $h * 0.55), ($ey + $h * 0.55))))
        }
        'dot' { $d = $r * 0.42; $g.FillEllipse($brush, $cx - $d, $cy - $d, 2 * $d, 2 * $d) }
        'pause' { $w = $r * 0.32; $h = $r * 1.3; $g.FillRectangle($brush, $cx - $w * 1.6, $cy - $h / 2, $w, $h); $g.FillRectangle($brush, $cx + $w * 0.6, $cy - $h / 2, $w, $h) }
        'play' { $h = $r * 1.3; $g.FillPolygon($brush, @((New-Object System.Drawing.PointF ($cx - $h * 0.35), ($cy - $h / 2)), (New-Object System.Drawing.PointF ($cx + $h * 0.55), $cy), (New-Object System.Drawing.PointF ($cx - $h * 0.35), ($cy + $h / 2)))) }
        'timer' {
            $g.DrawEllipse($pen, $cx - $r * 0.85, $cy - $r * 0.7, 1.7 * $r, 1.7 * $r)
            $g.DrawLine($pen, $cx, $cy + $r * 0.15, $cx, $cy - $r * 0.4); $g.DrawLine($pen, $cx, $cy + $r * 0.15, $cx + $r * 0.38, $cy + $r * 0.15)
            $g.DrawLine($pen, $cx - $r * 0.25, $cy - $r * 0.95, $cx + $r * 0.25, $cy - $r * 0.95)
        }
        'mic' {
            $w = $r * 0.62; $h = $r * 1.05
            $path = New-Object System.Drawing.Drawing2D.GraphicsPath
            $path.AddArc($cx - $w / 2, $cy - $h * 0.75, $w, $w, 180, 180); $path.AddArc($cx - $w / 2, $cy - $h * 0.75 + $h - $w, $w, $w, 0, 180); $path.CloseFigure()
            $g.FillPath($brush, $path)
            $g.DrawArc($pen, $cx - $r * 0.62, $cy - $r * 0.55, 1.24 * $r, 1.24 * $r, 20, 140)
            $g.DrawLine($pen, $cx, $cy + $r * 0.7, $cx, $cy + $r * 0.95)
        }
        'slash' { $p2 = New-Object System.Drawing.Pen $color, ([Math]::Max(2, $r * 0.2)); $p2.StartCap = 'Round'; $p2.EndCap = 'Round'; $g.DrawLine($p2, $cx - $r * 0.85, $cy - $r * 0.85, $cx + $r * 0.85, $cy + $r * 0.85) }
        'ring' { $g.DrawEllipse($pen, $cx - $r, $cy - $r, 2 * $r, 2 * $r) }
    }
}

function Save([System.Drawing.Bitmap]$bmp, [string]$path) { $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose() }

# Key images: 72 px and 144 px (@2x); glyphs sit in the upper part, the title goes below.
$keys = @{
    'save-on'         = @(@('replay', $white), @('dot', $red))
    'save-off'        = @(@('replay', $grey), @('dot', $grey))
    'pause-recording' = @(,@('pause', $white))
    'pause-paused'    = @(,@('play', $amber))
    'length'          = @(,@('timer', $white))
    'voice-on'        = @(,@('mic', $white))
    'voice-off'       = @(@('mic', $grey), @('slash', $grey))
    'record-on'       = @(@('ring', $white), @('dot', $red))
    'record-off'      = @(@('ring', $grey), @('dot', $grey))
}
foreach ($name in $keys.Keys) {
    foreach ($scale in 1, 2) {
        $s = 72 * $scale
        $bmp, $g = New-Canvas $s
        Draw-KeyBackground $g $s
        if ($name -in 'save-on', 'voice-on', 'record-on') {
            $glow = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(70, 124, 92, 255))
            $g.FillEllipse($glow, $s * 0.2, $s * 0.1, $s * 0.6, $s * 0.6)
        }
        foreach ($part in $keys[$name]) { Draw-Glyph $g $part[0] ($s / 2) ($s * 0.4) ($s * 0.22) $part[1] }
        $g.Dispose()
        Save $bmp (Join-Path "$OutDir\keys" ($name + $(if ($scale -eq 2) { '@2x' } else { '' }) + '.png'))
    }
}

# Action list icons (white on transparent): 20 px and 40 px
$actions = @{ 'save' = @('replay', 'dot'); 'pause' = @('pause'); 'length' = @('timer'); 'voice' = @('mic'); 'record' = @('ring', 'dot') }
foreach ($name in $actions.Keys) {
    foreach ($scale in 1, 2) {
        $s = 20 * $scale
        $bmp, $g = New-Canvas $s
        foreach ($glyph in $actions[$name]) { Draw-Glyph $g $glyph ($s / 2) ($s / 2) ($s * 0.38) $white }
        $g.Dispose()
        Save $bmp (Join-Path "$OutDir\actions" ($name + $(if ($scale -eq 2) { '@2x' } else { '' }) + '.png'))
    }
}

# Category icon (28/56, white) and plugin icon (256/512, the Cliply logo)
foreach ($scale in 1, 2) {
    $s = 28 * $scale
    $bmp, $g = New-Canvas $s
    Draw-Glyph $g 'replay' ($s / 2) ($s / 2) ($s * 0.36) $white; Draw-Glyph $g 'dot' ($s / 2) ($s / 2) ($s * 0.36) $white
    $g.Dispose()
    Save $bmp (Join-Path $OutDir ('category' + $(if ($scale -eq 2) { '@2x' } else { '' }) + '.png'))
}
$logo = [System.Drawing.Image]::FromFile((Resolve-Path (Join-Path $PSScriptRoot '..\assets\logo.png')))
foreach ($scale in 1, 2) {
    $s = 256 * $scale
    $bmp, $g = New-Canvas $s
    $g.InterpolationMode = 'HighQualityBicubic'; $g.DrawImage($logo, 0, 0, $s, $s); $g.Dispose()
    Save $bmp (Join-Path $OutDir ('plugin' + $(if ($scale -eq 2) { '@2x' } else { '' }) + '.png'))
}
$logo.Dispose()

# Preview sheet
$names = 'save-on', 'save-off', 'pause-recording', 'pause-paused', 'length', 'voice-on', 'voice-off', 'record-on', 'record-off'
$sheet = New-Object System.Drawing.Bitmap (($names.Count * 152) + 8), 160
$sg = [System.Drawing.Graphics]::FromImage($sheet); $sg.Clear([System.Drawing.Color]::FromArgb(255, 10, 10, 12))
for ($i = 0; $i -lt $names.Count; $i++) { $img = [System.Drawing.Image]::FromFile("$OutDir\keys\$($names[$i])@2x.png"); $sg.DrawImage($img, 8 + $i * 152, 8, 144, 144); $img.Dispose() }
$sg.Dispose(); $sheet.Save((Join-Path $OutDir '..\..\preview.png'), [System.Drawing.Imaging.ImageFormat]::Png); $sheet.Dispose()
Write-Host "Stream Deck images written to $OutDir"
