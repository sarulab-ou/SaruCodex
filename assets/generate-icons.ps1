# Rebuild the local icon from the preserved official vector. No network or external packages.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

$source = Join-Path $PSScriptRoot 'source\openai-blossom.svg'
$expected = '75C1E9FFFA5E8C437BEC1D67197A73992BCA45D166C6FF23215185DEA8FAE92A'
if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $expected) {
    throw 'Unexpected source SVG; inspect and document the changed source first.'
}
[xml]$document = [IO.File]::ReadAllText($source)
$namespaces = New-Object Xml.XmlNamespaceManager($document.NameTable)
$namespaces.AddNamespace('s', 'http://www.w3.org/2000/svg')
$paths = $document.SelectNodes('//s:path', $namespaces)
if ($paths.Count -ne 1) { throw 'The original single glyph path is missing.' }
# Keep the path geometry intact and reduce excess outer whitespace for tray-size readability.
$document.DocumentElement.SetAttribute('viewBox', '158 158 400 400')
$document.DocumentElement.SetAttribute('width', '256')
$document.DocumentElement.SetAttribute('height', '256')
$paths[0].SetAttribute('fill', '#00007F')
# The first closed contour is the blossom's outer silhouette. A black underlay fills
# every enclosed opening while the unchanged blue glyph preserves its original lines.
$pathData = $paths[0].GetAttribute('d')
$outerContour = [regex]::Match($pathData, '^\s*[Mm][^Zz]+[Zz]')
if (-not $outerContour.Success) { throw 'The closed outer silhouette is missing.' }
$underlay = $document.CreateElement('path', $document.DocumentElement.NamespaceURI)
$underlay.SetAttribute('d', $outerContour.Value)
$underlay.SetAttribute('fill', '#000000')
[void]$document.DocumentElement.InsertBefore($underlay, $paths[0])
[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'SaruCodex.svg'), $document.OuterXml)
$geometry = [Windows.Media.Geometry]::Parse($pathData)
$geometry.Freeze()
$backgroundGeometry = [Windows.Media.Geometry]::Parse($outerContour.Value)
$backgroundGeometry.Freeze()
$backgroundBrush = [Windows.Media.Brushes]::Black
$brush = New-Object Windows.Media.SolidColorBrush([Windows.Media.Color]::FromRgb(0, 0, 127))
$brush.Freeze()
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$frames = New-Object 'System.Collections.Generic.List[byte[]]'
foreach ($size in $sizes) {
    $visual = New-Object Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.PushTransform((New-Object Windows.Media.ScaleTransform(($size / 400.0), ($size / 400.0))))
    $context.PushTransform((New-Object Windows.Media.TranslateTransform(-158, -158)))
    $context.DrawGeometry($backgroundBrush, $null, $backgroundGeometry)
    $context.DrawGeometry($brush, $null, $geometry)
    $context.Pop()
    $context.Pop()
    $context.Close()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $memory = New-Object IO.MemoryStream
    try { $encoder.Save($memory); $frames.Add($memory.ToArray()) } finally { $memory.Dispose() }
}
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'SaruCodex.png'), $frames[$frames.Count - 1])
# Windows Vista and later support PNG image payloads in ICO resources.
$output = [IO.File]::Create((Join-Path $PSScriptRoot 'SaruCodex.ico'))
$writer = New-Object IO.BinaryWriter($output)
try {
    $writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dimension = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
        $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([UInt16]1); $writer.Write([UInt16]32)
        $writer.Write([UInt32]$frames[$i].Length); $writer.Write([UInt32]$offset)
        $offset += $frames[$i].Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
} finally { $writer.Dispose(); $output.Dispose() }
Write-Output 'Generated SaruCodex.svg/.png/.ico; blue RGB(0,0,127) lines, black interior, transparent exterior; 16/24/32/48/64/128/256 px.'
