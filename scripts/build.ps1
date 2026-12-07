[CmdletBinding()]
param([switch]$Installer, [string]$NsisCompiler, [string]$PublishDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'

if ($env:OS -ne 'Windows_NT') {
    throw 'SaruCodex must be built with the Windows .NET SDK.'
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'Install the .NET 10 SDK for Windows x64, then run this script again.'
}

$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$outputDirectory = if ([string]::IsNullOrWhiteSpace($PublishDirectory)) { Join-Path $repositoryRoot 'artifacts/win-x64' }
    elseif ([System.IO.Path]::IsPathRooted($PublishDirectory)) { [System.IO.Path]::GetFullPath($PublishDirectory) }
    else { [System.IO.Path]::GetFullPath((Join-Path $repositoryRoot $PublishDirectory)) }
Push-Location -LiteralPath $repositoryRoot
try {
    & dotnet build 'SaruCodex.sln' --configuration Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }

    & dotnet run --project 'tests/SaruCodex.Tests/SaruCodex.Tests.csproj' --configuration Release --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Validation tests failed. Publishing was not performed.' }

    & dotnet run --project 'tests/SaruCodex.App.Tests/SaruCodex.App.Tests.csproj' --configuration Release --no-build
    if ($LASTEXITCODE -ne 0) { throw 'WPF behavior tests failed. Publishing was not performed.' }

    & dotnet publish 'src/SaruCodex.App/SaruCodex.App.csproj' --configuration Release --runtime win-x64 --self-contained true --output $outputDirectory --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Windows publishing failed.' }

    [xml]$appProject = Get-Content -LiteralPath 'src/SaruCodex.App/SaruCodex.App.csproj' -Raw
    $version = [string]$appProject.Project.PropertyGroup.Version
    $helperDirectory = Join-Path $repositoryRoot 'artifacts/updater'
    & dotnet publish 'src/SaruCodex.Updater/SaruCodex.Updater.csproj' --configuration Release --runtime win-x64 --self-contained true --output $helperDirectory --nologo "-p:Version=$version"
    if ($LASTEXITCODE -ne 0) { throw 'Updater publishing failed.' }
    [void][IO.Directory]::CreateDirectory((Join-Path $outputDirectory 'updater'))
    Copy-Item -LiteralPath (Join-Path $helperDirectory 'SaruCodex.Updater.exe') -Destination (Join-Path $outputDirectory 'updater/SaruCodex.Updater.exe') -Force

    $executablePath = Join-Path $outputDirectory 'SaruCodex.exe'
    if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
        throw 'The publish command did not produce SaruCodex.exe.'
    }
    Write-Host "Build and tests succeeded. Executable: $executablePath"
    Write-Host 'Keep every file in the publish directory together when copying the application.'
    if ($Installer) {
        & (Join-Path $PSScriptRoot 'package-installer.ps1') -NsisCompiler $NsisCompiler -PublishDirectory $outputDirectory
    } else {
        & (Join-Path $PSScriptRoot 'package-zip.ps1') -PublishDirectory $outputDirectory
    }
}
finally {
    Pop-Location
}
