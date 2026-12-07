[CmdletBinding()]
param([string]$PublishDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($env:OS -ne 'Windows_NT') { throw 'Package Windows binaries using Windows PowerShell.' }
if (-not $PublishDirectory) { $PublishDirectory = Join-Path $repositoryRoot 'artifacts/win-x64' }
$PublishDirectory = [IO.Path]::GetFullPath($PublishDirectory)
[xml]$project = Get-Content -LiteralPath (Join-Path $repositoryRoot 'src/SaruCodex.App/SaruCodex.App.csproj') -Raw
$version = [string]$project.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'The package version must use X.Y.Z.' }
$exe = Join-Path $PublishDirectory 'SaruCodex.exe'
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion.Split('+')[0] -ne $version) { throw 'Rebuild the application before packaging.' }
$prefix = $PublishDirectory.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$manifestName = 'SaruCodex.update.json'
$entries = New-Object 'System.Collections.Generic.List[object]'
$totalBytes = 0L
$files = @(Get-ChildItem -LiteralPath $PublishDirectory -File -Recurse | Where-Object { $_.Extension -ne '.pdb' -and $_.Name -ne $manifestName } | Sort-Object FullName)
foreach ($file in $files) {
    if (-not $file.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'A package file escaped the publish directory.' }
    $ancestor = $file
    while ($null -ne $ancestor) {
        if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Package paths cannot contain symbolic links.' }
        $ancestor = if ($ancestor -is [IO.FileInfo]) { $ancestor.Directory } else { $ancestor.Parent }
    }
    $relative = $file.FullName.Substring($prefix.Length).Replace('\', '/')
    $allowed = $relative -match '^[A-Za-z0-9_.-]+\.dll$' -or $relative -in @('SaruCodex.exe','createdump.exe','SaruCodex.deps.json','SaruCodex.runtimeconfig.json','updater/SaruCodex.Updater.exe') -or $relative -match '^[a-z]{2,3}(-[A-Za-z0-9]{2,8}){0,2}/[A-Za-z0-9_.-]+\.resources\.dll$'
    if (-not $allowed -or $file.Length -le 0 -or $file.Length -gt 256MB) { throw "Unsupported distribution file: $relative" }
    $entries.Add([ordered]@{ Path = $relative; Bytes = $file.Length; Sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() })
    $totalBytes += $file.Length
}
$required = @('SaruCodex.exe','SaruCodex.dll','SaruCodex.Core.dll','SaruCodex.deps.json','SaruCodex.runtimeconfig.json','hostfxr.dll','hostpolicy.dll','coreclr.dll','updater/SaruCodex.Updater.exe')
foreach ($path in $required) { if ($path -notin @($entries | ForEach-Object { $_.Path })) { throw "Missing required file: $path" } }
if ($entries.Count -ge 2048 -or $totalBytes -gt 1GB) { throw 'The update payload exceeds its bounds.' }
$utf8 = New-Object Text.UTF8Encoding($false)
$manifestPath = Join-Path $PublishDirectory $manifestName
[IO.File]::WriteAllText($manifestPath, ([ordered]@{ SchemaVersion = 1; Version = $version; Files = @($entries.ToArray()) } | ConvertTo-Json -Depth 5), $utf8)
$outputDirectory = Join-Path $repositoryRoot 'artifacts/installer'
[void][IO.Directory]::CreateDirectory($outputDirectory)
$output = Join-Path $outputDirectory "SaruCodex_${version}_win-x64.zip"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$stream = [IO.File]::Open($output, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $zip = New-Object IO.Compression.ZipArchive($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($entry in $entries) {
            $source = Join-Path $PublishDirectory $entry.Path.Replace('/', '\')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $source, $entry.Path, [IO.Compression.CompressionLevel]::Optimal)
        }
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $manifestPath, $manifestName, [IO.Compression.CompressionLevel]::Optimal)
    } finally { $zip.Dispose() }
} finally { $stream.Dispose() }
if ((Get-Item -LiteralPath $output).Length -gt 512MB) { throw 'The ZIP exceeds the supported download size.' }
$hash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $outputDirectory 'SHA256SUMS.txt'), ($hash + '  ' + [IO.Path]::GetFileName($output) + "`n"), $utf8)
Write-Host "Update ZIP: $output"
Write-Host "SHA-256: $hash"
