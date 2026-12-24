# アプリのアイコン（assets\app.ico）を作る。青い角丸の上に白い書類と消しゴムの跡
Add-Type -AssemblyName System.Drawing
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $k = $s / 256.0

    # 背景（青い角丸）
    $bg = New-RoundRect (8*$k) (8*$k) (240*$k) (240*$k) (52*$k)
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(37, 99, 235))), $bg)

    # 書類（白、右上を折り返し）
    $doc = New-Object System.Drawing.Drawing2D.GraphicsPath
    $doc.AddPolygon(@(
        [System.Drawing.PointF]::new(64*$k, 44*$k), [System.Drawing.PointF]::new(158*$k, 44*$k),
        [System.Drawing.PointF]::new(196*$k, 82*$k), [System.Drawing.PointF]::new(196*$k, 212*$k),
        [System.Drawing.PointF]::new(64*$k, 212*$k)))
    $g.FillPath([System.Drawing.Brushes]::White, $doc)
    $fold = New-Object System.Drawing.Drawing2D.GraphicsPath
    $fold.AddPolygon(@([System.Drawing.PointF]::new(158*$k, 44*$k), [System.Drawing.PointF]::new(158*$k, 82*$k), [System.Drawing.PointF]::new(196*$k, 82*$k)))
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(191, 208, 248))), $fold)

    # 文字の行（グレー）。2行目の途中が白く消されている
    $line = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(120, 130, 148))
    if ($s -ge 24) {
        $g.FillRectangle($line, 84*$k, 100*$k, 92*$k, 14*$k)
        $g.FillRectangle($line, 84*$k, 132*$k, 22*$k, 14*$k)
        $g.FillRectangle($line, 150*$k, 132*$k, 26*$k, 14*$k)
        $g.FillRectangle($line, 84*$k, 164*$k, 70*$k, 14*$k)
    } else {
        $g.FillRectangle($line, 5, 7, 6, 1)
        $g.FillRectangle($line, 5, 10, 2, 1)
        $g.FillRectangle($line, 9, 10, 2, 1)
    }
    # 消した所を示すオレンジの点線枠
    if ($s -ge 32) {
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(232, 115, 12)), ([Math]::Max(1.5, 7*$k))
        $pen.DashPattern = @(1.6, 1.0)
        $g.DrawRectangle($pen, 104*$k, 124*$k, 48*$k, 30*$k)
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    if ($s -eq 256) { $bmp.Save((Join-Path $PSScriptRoot "app-256.png"), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

# ICO にまとめる（PNG 埋め込み形式）
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$b); $w.Write([byte]$b); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$pngs[$i].Length); $w.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot "app.ico"), $out.ToArray())
"app.ico を作成しました"
