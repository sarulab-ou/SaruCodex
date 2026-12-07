[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$outputDirectory = Join-Path $repositoryRoot 'artifacts/win-x64'
$executablePath = Join-Path $outputDirectory 'SaruCodex.exe'

if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw 'SaruCodex.exe was not found. First run: powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1'
}

# This command intentionally opens the requested desktop application's visible window.
Start-Process -FilePath $executablePath -WorkingDirectory $outputDirectory -WindowStyle Normal
