[CmdletBinding()]
param(
    [string]$NsisCompiler,
    [string]$PublishDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($env:OS -ne 'Windows_NT') { throw 'Use the Windows NSIS compiler for installer packaging.' }
if (-not $PublishDirectory) { $PublishDirectory = Join-Path $repositoryRoot 'artifacts/win-x64' }
$PublishDirectory = [IO.Path]::GetFullPath($PublishDirectory)
$executable = Join-Path $PublishDirectory 'SaruCodex.exe'
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'Publish SaruCodex first with scripts/build.ps1.' }

[xml]$project = Get-Content -LiteralPath (Join-Path $repositoryRoot 'src/SaruCodex.App/SaruCodex.App.csproj') -Raw
$version = [string]$project.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'The package version must use X.Y.Z.' }
$binaryVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductVersion.Split('+')[0]
if ($binaryVersion -ne $version) { throw 'The published application version differs from the project. Rebuild first.' }
& (Join-Path $PSScriptRoot 'package-zip.ps1') -PublishDirectory $PublishDirectory

if (-not $NsisCompiler) {
    $compilerCandidates = @()
    if ($env:NSIS_HOME) { $compilerCandidates += Join-Path $env:NSIS_HOME 'makensis.exe' }
    $inPath = Get-Command makensis.exe -ErrorAction SilentlyContinue
    if ($inPath) { $compilerCandidates += $inPath.Source }
    $compilerCandidates += @(
        (Join-Path ${env:ProgramFiles(x86)} 'NSIS/makensis.exe'),
        (Join-Path $env:ProgramFiles 'NSIS/makensis.exe')
    )
    $toolsDirectory = Join-Path $repositoryRoot 'artifacts/tools'
    if (Test-Path -LiteralPath $toolsDirectory) {
        $compilerCandidates += Get-ChildItem -LiteralPath $toolsDirectory -Directory -Filter 'nsis-*' |
            Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'makensis.exe' }
    }
    $NsisCompiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $NsisCompiler -or -not (Test-Path -LiteralPath $NsisCompiler -PathType Leaf)) {
    throw 'NSIS 3 Unicode is required. Get the portable ZIP from https://nsis.sourceforge.io/Download and supply -NsisCompiler <path-to-makensis.exe>, or extract it under artifacts/tools.'
}

$installerDirectory = Join-Path $repositoryRoot 'artifacts/installer'
[void][IO.Directory]::CreateDirectory($installerDirectory)
$output = Join-Path $installerDirectory "SaruCodex_${version}_x64-setup.exe"
$uninstallInclude = Join-Path $installerDirectory 'uninstall-files.nsh'
$utf8 = New-Object Text.UTF8Encoding($false)
$prefix = $PublishDirectory.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$files = @(Get-ChildItem -LiteralPath $PublishDirectory -File -Recurse | Where-Object { $_.Extension -ne '.pdb' })
$deleteLines = New-Object 'System.Collections.Generic.List[string]'
$directories = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
foreach ($file in $files) {
    if (-not $file.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'A package file escaped the publish directory.' }
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Package files cannot be symbolic links.' }
    $relative = $file.FullName.Substring($prefix.Length)
    if ($relative -notmatch '^[A-Za-z0-9_.\-\\]+$' -or $relative.Split('\') -contains '..') { throw 'Unsupported package filename.' }
    $deleteLines.Add('Delete "$INSTDIR\' + $relative + '"')
    $parent = [IO.Path]::GetDirectoryName($relative)
    while ($parent) {
        [void]$directories.Add($parent)
        $parent = [IO.Path]::GetDirectoryName($parent)
    }
}
foreach ($directory in @($directories | Sort-Object Length -Descending)) {
    $deleteLines.Add('RMDir "$INSTDIR\' + $directory + '"')
}
[IO.File]::WriteAllLines($uninstallInclude, $deleteLines, $utf8)
$arguments = @('/V2', '/WX', '/INPUTCHARSET', 'UTF8', "/DAPP_VERSION=$version", "/DPAYLOAD_DIRECTORY=$PublishDirectory", "/DPACKAGE_OUTFILE=$output", "/DUNINSTALL_FILES=$uninstallInclude")
$icon = Join-Path $repositoryRoot 'assets/SaruCodex.ico'
if (Test-Path -LiteralPath $icon -PathType Leaf) { $arguments += "/DAPP_ICON=$icon" }
$arguments += Join-Path $repositoryRoot 'installer/SaruCodex.nsi'
& $NsisCompiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'NSIS installer compilation failed.' }
if (-not (Test-Path -LiteralPath $output -PathType Leaf)) { throw 'NSIS did not create the expected installer.' }
$hash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
$zipName = "SaruCodex_${version}_win-x64.zip"
$zipHash = (Get-FileHash -LiteralPath (Join-Path $installerDirectory $zipName) -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $installerDirectory 'SHA256SUMS.txt'), ($hash + '  ' + [IO.Path]::GetFileName($output) + "`n" + $zipHash + '  ' + $zipName + "`n"), $utf8)
Write-Host "Installer: $output"
Write-Host "SHA-256: $hash"
Write-Host 'No release has been uploaded. Publish the installer, ZIP and SHA256SUMS.txt together only when authorized.'
