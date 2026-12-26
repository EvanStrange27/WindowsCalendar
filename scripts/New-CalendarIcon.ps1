#requires -Version 7.5
param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'

# Draw the calendar and check mark at each native Windows icon size.
function New-CalendarFrame([int]$Size) {
    $bitmap = [Drawing.Bitmap]::new($Size, $Size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $red = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(255, 56, 60))
    $pen = [Drawing.Pen]::new($red, 3)
    $png = [IO.MemoryStream]::new()
    try {
        $graphics.ScaleTransform($Size / 32, $Size / 32)
        $graphics.FillRectangle($red, 1, 4, 30, 26)
        $graphics.FillRectangle([Drawing.Brushes]::White, 4, 11, 24, 16)
        foreach ($x in 7, 21) { $graphics.FillRectangle($red, $x, 1, 4, 9) }
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.DrawLines($pen, [Drawing.Point[]]@(
            [Drawing.Point]::new(9, 18), [Drawing.Point]::new(14, 22), [Drawing.Point]::new(23, 14)))
        $bitmap.Save($png, [Drawing.Imaging.ImageFormat]::Png)
        return ,$png.ToArray()
    } finally {
        $png.Dispose()
        $pen.Dispose()
        $red.Dispose()
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

$sizes = 16, 24, 32, 48, 64, 96, 128, 256
$frames = foreach ($size in $sizes) { New-CalendarFrame $size }
$buffer = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($buffer)
try {
    # ICONDIR followed by one ICONDIRENTRY per PNG. Zero denotes a 256 px side.
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $side = [byte]($sizes[$i] % 256)
        $writer.Write($side)
        $writer.Write($side)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frames[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $frames[$i].Length
    }
    foreach ($frame in $frames) { $writer.Write($frame) }
    [IO.File]::WriteAllBytes($Path, $buffer.ToArray())
} finally {
    $writer.Dispose()
    $buffer.Dispose()
}
