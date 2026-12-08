$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$assetsDir = Join-Path $root "assets"
if (-not (Test-Path $assetsDir)) { New-Item -ItemType Directory -Path $assetsDir | Out-Null }
$icoPath = Join-Path $assetsDir "SystemReduct.ico"

function Render-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [float]($size * 0.06)
    $rect = New-Object System.Drawing.RectangleF($pad, $pad, ($size - 2 * $pad), ($size - 2 * $pad))
    $radius = [float]($size * 0.24)

    # Rounded square path
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $radius * 2
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    # Dark slate gradient background
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF($size, $size)),
        [System.Drawing.Color]::FromArgb(255, 19, 28, 46),
        [System.Drawing.Color]::FromArgb(255, 11, 17, 30)
    )
    $g.FillPath($bgBrush, $path)

    # Subtle cyan border
    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(140, 56, 189, 248), [Math]::Max(1.0, $size * 0.03))
    $g.DrawPath($borderPen, $path)

    # Circular gauge track
    $gPad = [float]($size * 0.20)
    $gRect = New-Object System.Drawing.RectangleF($gPad, $gPad, ($size - 2 * $gPad), ($size - 2 * $gPad))
    $stroke = [Math]::Max(1.8, [float]($size * 0.095))
    $trackPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(90, 51, 65, 85), $stroke)
    $trackPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $trackPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawArc($trackPen, $gRect, 135, 270)

    # Vibrant Cyan -> Violet gauge arc
    $arcBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, $size)),
        (New-Object System.Drawing.PointF($size, 0)),
        [System.Drawing.Color]::FromArgb(255, 56, 189, 248),
        [System.Drawing.Color]::FromArgb(255, 167, 139, 250)
    )
    $arcPen = New-Object System.Drawing.Pen($arcBrush, $stroke)
    $arcPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $arcPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawArc($arcPen, $gRect, 135, 215)

    # Central lightning / optimization bolt
    $bolt = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(($size * 0.54), ($size * 0.29))),
        (New-Object System.Drawing.PointF(($size * 0.39), ($size * 0.53))),
        (New-Object System.Drawing.PointF(($size * 0.50), ($size * 0.53))),
        (New-Object System.Drawing.PointF(($size * 0.45), ($size * 0.73))),
        (New-Object System.Drawing.PointF(($size * 0.62), ($size * 0.47))),
        (New-Object System.Drawing.PointF(($size * 0.51), ($size * 0.47)))
    )
    $boltBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 52, 211, 153))
    $g.FillPolygon($boltBrush, $bolt)

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()

    $ms.Dispose()
    $boltBrush.Dispose()
    $arcPen.Dispose()
    $arcBrush.Dispose()
    $trackPen.Dispose()
    $borderPen.Dispose()
    $bgBrush.Dispose()
    $path.Dispose()
    $g.Dispose()
    $bmp.Dispose()
    return ,$bytes
}

$sizes = @(16, 32, 48, 256)
$images = @()
foreach ($s in $sizes) {
    $images += ,@{ Size = $s; Data = (Render-IconPng $s) }
}

$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)

# ICONDIR header (6 bytes)
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$images.Count)

$offset = 6 + (16 * $images.Count)
foreach ($img in $images) {
    $w = if ($img.Size -ge 256) { [byte]0 } else { [byte]$img.Size }
    $bw.Write($w)
    $bw.Write($w)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$img.Data.Length)
    $bw.Write([UInt32]$offset)
    $offset += $img.Data.Length
}

foreach ($img in $images) {
    $bw.Write($img.Data)
}

$bw.Flush()
$bw.Dispose()
$fs.Dispose()

Write-Host "Icone multi-resolucao gerado: $icoPath" -ForegroundColor Green
