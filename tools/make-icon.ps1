# VeriCopy のアイコン (.ico) を生成する: 青い角丸の背景に、重なった2枚の書類と緑のチェック
param([string]$Out = "$PSScriptRoot\..\src\Gui\Assets\VeriCopy.ico")
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = "Stop"

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return $p
}

function New-Doc([float]$x, [float]$y, [float]$w, [float]$h, [float]$fold) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddLine($x, $y, $x + $w - $fold, $y); $p.AddLine($x + $w - $fold, $y, $x + $w, $y + $fold)
    $p.AddLine($x + $w, $y + $fold, $x + $w, $y + $h); $p.AddLine($x + $w, $y + $h, $x, $y + $h)
    $p.CloseFigure(); return $p
}

function Render([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = "AntiAlias"; $g.PixelOffsetMode = "HighQuality"
    $s = $size / 256.0
    $g.ScaleTransform($s, $s)

    $bg = New-RoundRect 8 8 240 240 52
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF 256, 256), ([System.Drawing.Color]::FromArgb(255, 37, 99, 235)), ([System.Drawing.Color]::FromArgb(255, 14, 165, 233))
    $g.FillPath($grad, $bg)

    $back = New-Doc 52 40 108 136 30
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(140, 255, 255, 255))), $back)
    $front = New-Doc 88 72 108 136 30
    $g.FillPath([System.Drawing.Brushes]::White, $front)
    $lineBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 147, 197, 253))
    foreach ($yy in 118, 140, 162) { $g.FillRectangle($lineBrush, 106, $yy, 64, 9) }

    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 22, 163, 74))), 138, 138, 100, 100)
    $g.DrawEllipse((New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 8), 138, 138, 100, 100)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 15
    $pen.StartCap = "Round"; $pen.EndCap = "Round"; $pen.LineJoin = "Round"
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF 162, 189), (New-Object System.Drawing.PointF 182, 208), (New-Object System.Drawing.PointF 215, 168)))
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = $sizes | ForEach-Object { ,(Render $_) }
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out); $bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $images[$i].Length
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz }))); $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset); $offset += $len
}
foreach ($img in $images) { $bw.Write($img) }
$bw.Close()
# 確認用の PNG も出力
[System.IO.File]::WriteAllBytes([System.IO.Path]::ChangeExtension($Out, ".png"), $images[-1])
"icon written: $Out"
