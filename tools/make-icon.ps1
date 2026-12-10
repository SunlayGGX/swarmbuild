# Draws assets\swarmbuild.ico (16-256 px, PNG frames): one hub dispatching to four workers.
Add-Type -AssemblyName System.Drawing
$sizes = 16, 24, 32, 48, 64, 128, 256
$frames = foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $r = $s * 0.22
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $r, $r, 180, 90); $path.AddArc($s - $r - 1, 0, $r, $r, 270, 90)
    $path.AddArc($s - $r - 1, $s - $r - 1, $r, $r, 0, 90); $path.AddArc(0, $s - $r - 1, $r, $r, 90, 90); $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(232, 89, 12))), $path)
    $c = $s / 2; $hub = $s * 0.30; $node = $s * 0.20; $d = $s * 0.31
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([Math]::Max(1, $s * 0.07))
    foreach ($p in @(@(-1, -1), @(1, -1), @(-1, 1), @(1, 1))) {
        $x = $c + $p[0] * $d; $y = $c + $p[1] * $d
        $g.DrawLine($pen, $c, $c, $x, $y)
        $g.FillEllipse([System.Drawing.Brushes]::White, $x - $node / 2, $y - $node / 2, $node, $node)
    }
    $g.FillEllipse([System.Drawing.Brushes]::White, $c - $hub / 2, $c - $hub / 2, $hub, $hub)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(232, 89, 12))), $c - $hub / 4, $c - $hub / 4, $hub / 2, $hub / 2)
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    , @($s, $ms.ToArray())
}
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $dim = if ($f[0] -ge 256) { 0 } else { $f[0] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$f[1].Length); $w.Write([uint32]$offset)
    $offset += $f[1].Length
}
foreach ($f in $frames) { $w.Write($f[1]) }
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot '..\assets\swarmbuild.ico'), $out.ToArray())
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot "..\docs\icon.png"), $frames[-1][1])
