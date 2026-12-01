# Generates Cliply's icons (app icon + tray states) as multi-resolution .ico files and a PNG logo.
# Requires Windows PowerShell 5.1 (System.Drawing). Usage: powershell -ExecutionPolicy Bypass -File tools\make-icons.ps1
param([string]$OutDir = (Join-Path $PSScriptRoot '..\assets'))
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

function New-IconBitmap([int]$s, [string]$state) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([System.Drawing.Color]::Transparent)

    $c1 = [System.Drawing.Color]::FromArgb(255, 124, 92, 255); $c2 = [System.Drawing.Color]::FromArgb(255, 77, 140, 255)
    if ($state -eq 'stopped') { $c1 = [System.Drawing.Color]::FromArgb(255, 110, 112, 122); $c2 = [System.Drawing.Color]::FromArgb(255, 80, 82, 92) }

    $pad = [Math]::Max(0.5, $s * 0.04); $r = $s * 0.24
    $rect = New-Object System.Drawing.RectangleF $pad, $pad, ($s - 2 * $pad), ($s - 2 * $pad)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90); $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90); $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90); $path.CloseFigure()
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $c1, $c2, 45.0
    $g.FillPath($brush, $path)

    $white = [System.Drawing.Color]::White
    $cx = $s / 2.0; $cy = $s / 2.0; $rr = $s * 0.27
    $pw = [Math]::Max(1.6, $s * 0.09)
    $pen = New-Object System.Drawing.Pen $white, $pw
    $pen.StartCap = 'Round'; $pen.EndCap = 'Flat'
    # replay ring: open arc with arrowhead
    $g.DrawArc($pen, ($cx - $rr), ($cy - $rr), (2 * $rr), (2 * $rr), -50, 290)
    $a = (-50) * [Math]::PI / 180.0
    $ex = $cx + $rr * [Math]::Cos($a); $ey = $cy + $rr * [Math]::Sin($a)
    $ah = [Math]::Max(2.4, $s * 0.16)
    $tri = @(
        (New-Object System.Drawing.PointF ($ex - $ah * 0.15), ($ey - $ah * 0.95)),
        (New-Object System.Drawing.PointF ($ex + $ah * 0.85), ($ey + $ah * 0.15)),
        (New-Object System.Drawing.PointF ($ex - $ah * 0.55), ($ey + $ah * 0.55)))
    $g.FillPolygon((New-Object System.Drawing.SolidBrush $white), $tri)

    $dot = $s * 0.105
    switch ($state) {
        'paused' {
            $bw = [Math]::Max(1.2, $s * 0.055); $bh = $s * 0.2; $gap = $s * 0.05
            $g.FillRectangle((New-Object System.Drawing.SolidBrush $white), ($cx - $gap - $bw), ($cy - $bh / 2), $bw, $bh)
            $g.FillRectangle((New-Object System.Drawing.SolidBrush $white), ($cx + $gap), ($cy - $bh / 2), $bw, $bh)
        }
        'recording' {
            $red = [System.Drawing.Color]::FromArgb(255, 255, 77, 94)
            $g.FillEllipse((New-Object System.Drawing.SolidBrush $red), ($cx - $dot * 1.15), ($cy - $dot * 1.15), (2.3 * $dot), (2.3 * $dot))
        }
        default { $g.FillEllipse((New-Object System.Drawing.SolidBrush $white), ($cx - $dot), ($cy - $dot), (2 * $dot), (2 * $dot)) }
    }
    $g.Dispose()
    return $bmp
}

function Save-Ico([string]$file, [string]$state, [int[]]$sizes) {
    $images = foreach ($s in $sizes) {
        $bmp = New-IconBitmap $s $state
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
        , $ms.ToArray()
    }
    $fs = [System.IO.File]::Create($file); $bw = New-Object System.IO.BinaryWriter $fs
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
        $bw.Write([byte]$b); $bw.Write([byte]$b); $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$images[$i].Length); $bw.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($img in $images) { $bw.Write($img) }
    $bw.Close(); $fs.Close()
    Write-Host "wrote $file"
}

Save-Ico (Join-Path $OutDir 'cliply.ico') 'normal' @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
Save-Ico (Join-Path $OutDir 'tray-recording.ico') 'recording' @(16, 20, 24, 32, 40, 48, 64)
Save-Ico (Join-Path $OutDir 'tray-paused.ico') 'paused' @(16, 20, 24, 32, 40, 48, 64)
Save-Ico (Join-Path $OutDir 'tray-stopped.ico') 'stopped' @(16, 20, 24, 32, 40, 48, 64)
$logo = New-IconBitmap 256 'normal'; $logo.Save((Join-Path $OutDir 'logo.png'), [System.Drawing.Imaging.ImageFormat]::Png); $logo.Dispose()
$preview = New-Object System.Drawing.Bitmap 520, 140
$pg = [System.Drawing.Graphics]::FromImage($preview); $pg.Clear([System.Drawing.Color]::FromArgb(255, 32, 32, 36))
$x = 10
foreach ($st in 'normal', 'recording', 'paused', 'stopped') { $b = New-IconBitmap 96 $st; $pg.DrawImage($b, $x, 10); $b.Dispose(); $b2 = New-IconBitmap 16 $st; $pg.DrawImage($b2, $x + 40, 115); $b2.Dispose(); $x += 128 }
$pg.Dispose(); $preview.Save((Join-Path $OutDir 'icon-preview.png'), [System.Drawing.Imaging.ImageFormat]::Png); $preview.Dispose()
