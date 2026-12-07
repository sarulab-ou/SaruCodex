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
# Match the supplied Sarulab reference: white above, vivid blue below, with a hard split.
$defs = $document.CreateElement('defs', $document.DocumentElement.NamespaceURI)
$gradient = $document.CreateElement('linearGradient', $document.DocumentElement.NamespaceURI)
$gradient.SetAttribute('id', 'saruPalette')
$gradient.SetAttribute('gradientUnits', 'userSpaceOnUse')
$gradient.SetAttribute('x1', '158'); $gradient.SetAttribute('y1', '158')
$gradient.SetAttribute('x2', '158'); $gradient.SetAttribute('y2', '558')
foreach ($spec in @(@('0', '#FFFFFF'), @('0.5', '#FFFFFF'), @('0.5', '#0000FF'), @('1', '#0000FF'))) {
    $stop = $document.CreateElement('stop', $document.DocumentElement.NamespaceURI)
    $stop.SetAttribute('offset', $spec[0]); $stop.SetAttribute('stop-color', $spec[1])
    [void]$gradient.AppendChild($stop)
}
[void]$defs.AppendChild($gradient)
$interiorGradient = $gradient.CloneNode($true)
$interiorGradient.SetAttribute('id', 'saruInterior')
for ($i = 0; $i -lt 4; $i++) {
    $interiorGradient.ChildNodes[$i].SetAttribute('stop-color', $(if ($i -lt 2) { '#000000' } else { '#FFFFFF' }))
}
[void]$defs.AppendChild($interiorGradient)
[void]$document.DocumentElement.PrependChild($defs)
$paths[0].SetAttribute('fill', 'url(#saruPalette)')
# The first closed contour is the blossom's outer silhouette. The interior is black
# above and white below; the two-tone glyph preserves its original lines.
$pathData = $paths[0].GetAttribute('d')
$outerContour = [regex]::Match($pathData, '^\s*[Mm][^Zz]+[Zz]')
if (-not $outerContour.Success) { throw 'The closed outer silhouette is missing.' }
$underlay = $document.CreateElement('path', $document.DocumentElement.NamespaceURI)
$underlay.SetAttribute('d', $outerContour.Value)
$underlay.SetAttribute('fill', 'url(#saruInterior)')
[void]$document.DocumentElement.InsertBefore($underlay, $paths[0])
[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'SaruCodex.svg'), $document.OuterXml)
$geometry = [Windows.Media.Geometry]::Parse($pathData)
$geometry.Freeze()
$backgroundGeometry = [Windows.Media.Geometry]::Parse($outerContour.Value)
$backgroundGeometry.Freeze()
$brush = New-Object Windows.Media.LinearGradientBrush
$brush.MappingMode = [Windows.Media.BrushMappingMode]::Absolute
$brush.StartPoint = New-Object Windows.Point(158, 158)
$brush.EndPoint = New-Object Windows.Point(158, 558)
$brush.GradientStops.Add((New-Object Windows.Media.GradientStop([Windows.Media.Colors]::White, 0)))
$brush.GradientStops.Add((New-Object Windows.Media.GradientStop([Windows.Media.Colors]::White, 0.5)))
$brush.GradientStops.Add((New-Object Windows.Media.GradientStop([Windows.Media.Colors]::Blue, 0.5)))
$brush.GradientStops.Add((New-Object Windows.Media.GradientStop([Windows.Media.Colors]::Blue, 1)))
$backgroundBrush = $brush.Clone()
for ($i = 0; $i -lt 4; $i++) {
    $backgroundBrush.GradientStops[$i].Color = if ($i -lt 2) { [Windows.Media.Colors]::Black } else { [Windows.Media.Colors]::White }
}
$backgroundBrush.Freeze()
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
Write-Output 'Generated SaruCodex.svg/.png/.ico; white upper lines on black, blue RGB(0,0,255) lower lines on white, transparent exterior; 16/24/32/48/64/128/256 px.'
