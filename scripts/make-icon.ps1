Add-Type -AssemblyName System.Drawing

$out = Join-Path $PSScriptRoot '..\src\Spektor\Assets\Spektor.ico'
$out = [System.IO.Path]::GetFullPath($out)
$dir = Split-Path $out -Parent
New-Item -ItemType Directory -Force -Path $dir | Out-Null

function New-SpektorPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    # Transparent corners: only the rounded card is visible on any taskbar or background color.
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [single]($size * 0.07)
    $side = [single]($size - 2 * $pad)
    $radius = [single]($size * 0.21)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $radius * 2
    $path.AddArc($pad, $pad, $d, $d, 180, 90)
    $path.AddArc($pad + $side - $d, $pad, $d, $d, 270, 90)
    $path.AddArc($pad + $side - $d, $pad + $side - $d, $d, $d, 0, 90)
    $path.AddArc($pad, $pad + $side - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $bg = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 23, 26, 31))
    $g.FillPath($bg, $path)
    $edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 47, 53, 62)), ([single]($size * 0.025))
    $g.DrawPath($edge, $path)

    $purple = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 167, 123, 255))
    $light = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 243, 230))

    # Play card: the purple signal.
    $pts = @(
        (New-Object System.Drawing.PointF ([single]($size * 0.34)), ([single]($size * 0.27))),
        (New-Object System.Drawing.PointF ([single]($size * 0.34)), ([single]($size * 0.61))),
        (New-Object System.Drawing.PointF ([single]($size * 0.63)), ([single]($size * 0.44)))
    )
    $g.FillPolygon($purple, $pts)

    # Two buffered-track marks: the "quiet window" motif.
    $barH = [single]($size * 0.055)
    $g.FillRectangle($light, [single]($size * 0.30), [single]($size * 0.71), [single]($size * 0.40), $barH)
    $g.FillRectangle($purple, [single]($size * 0.30), [single]($size * 0.71), [single]($size * 0.24), $barH)

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return $ms.ToArray()
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = @()
foreach ($s in $sizes) { $images += ,@($s, (New-SpektorPng $s)) }

$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($img in $images) {
    $size = [int]$img[0]
    $bytes = [byte[]]$img[1]
    $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
    $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += $bytes.Length
}
foreach ($img in $images) { $bw.Write([byte[]]$img[1]) }
$bw.Close()
$fs.Close()
Write-Output "Wrote $out"
