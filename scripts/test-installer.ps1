[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:CI = 'true'

$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifacts = [IO.Path]::GetFullPath((Join-Path $repository 'artifacts'))
$target = [IO.Path]::GetFullPath((Join-Path $artifacts 'install-smoke'))
if (-not $target.StartsWith($artifacts + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid smoke-test directory.' }
[xml]$project = Get-Content -LiteralPath (Join-Path $repository 'src/SaruCodex.App/SaruCodex.App.csproj') -Raw
$version = [string]$project.Project.PropertyGroup.Version
$installer = Join-Path $artifacts "installer/SaruCodex_${version}_x64-setup.exe"
$registration = 'HKCU:\Software\SaruCodex'
$uninstallRegistration = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruCodex'
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'SaruCodex'
$desktopLink = Join-Path ([Environment]::GetFolderPath('Desktop')) 'SaruCodex.lnk'
foreach ($existing in @($target, $registration, $uninstallRegistration, $startMenu, $desktopLink)) {
    if (Test-Path -LiteralPath $existing) { throw 'An existing SaruCodex installation or smoke-test directory was found. It was not modified.' }
}
if (Get-Process -Name SaruCodex -ErrorAction SilentlyContinue) { throw 'Close SaruCodex before this installer test.' }
$startupKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
try { if ($startupKey -and $null -ne $startupKey.GetValue('SaruCodex')) { throw 'An existing SaruCodex startup preference was found. It was not modified.' } }
finally { if ($startupKey) { $startupKey.Dispose() } }
$settingsFile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SaruCodex/settings.json'
$settingsHash = if (Test-Path -LiteralPath $settingsFile) { (Get-FileHash -LiteralPath $settingsFile).Hash } else { $null }

function Start-TestProcess([string]$Path, [string]$Arguments) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Path
    $info.Arguments = $Arguments
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($name in @($info.EnvironmentVariables.Keys)) {
        if ($name -like 'CODEX_*') { $info.EnvironmentVariables.Remove($name) }
    }
    return [Diagnostics.Process]::Start($info)
}
function Run-Setup([string]$Path, [string]$Arguments) {
    $process = Start-TestProcess $Path $Arguments
    if (-not $process.WaitForExit(60000)) { throw 'Installer exceeded the 60-second test limit.' }
    return $process.ExitCode
}

$code = Run-Setup $installer "/S /D=$target"
if ($code -ne 0) { throw "Silent installation failed: $code" }
$installedExe = Join-Path $target 'SaruCodex.exe'
$installedUninstaller = Join-Path $target 'Uninstall.exe'
if (-not (Test-Path -LiteralPath $installedExe) -or -not (Test-Path -LiteralPath $installedUninstaller)) { throw 'Installation outputs are missing.' }
if ((Get-ItemProperty -LiteralPath $registration).InstallLocation -ne $target) { throw 'Incorrect installation registration.' }
foreach ($name in @('SaruCodex.exe', 'SaruCodex.dll', 'SaruCodex.Core.dll')) {
    $publishedHash = (Get-FileHash -LiteralPath (Join-Path $artifacts "win-x64/$name")).Hash
    if ((Get-FileHash -LiteralPath (Join-Path $target $name)).Hash -ne $publishedHash) { throw 'Installed payload differs from the published build.' }
}
Write-Host 'PASS silent per-user installation and published payload hashes'

$app = Start-TestProcess $installedExe '--background'
try {
    Start-Sleep -Seconds 3
    $app.Refresh()
    if ($app.HasExited) { throw "Installed application failed to start: $($app.ExitCode)" }
    if ($app.MainWindowHandle -ne [IntPtr]::Zero) { throw 'Background launch unexpectedly exposed a main window.' }
    Write-Host 'PASS installed background launch with CODEX execution variables removed'
    $code = Run-Setup $installer "/S /D=$target"
    if ($code -ne 2) { throw "Installer did not reject a running SaruCodex: $code" }
    if ($app.HasExited) { throw 'The installer stopped the running app.' }
    Write-Host 'PASS running-app guard rejects installation without terminating the application'
}
finally {
    if (-not $app.HasExited) {
        $actualPath = (Get-Process -Id $app.Id).Path
        if ($actualPath -ne $installedExe) { throw 'Unexpected test process identity; it was not stopped.' }
        $app.Kill()
        $app.WaitForExit()
    }
}

# Exercise the updater handoff for an actual, now-exited test process, never an invented caller ID.
$code = Run-Setup $installer "/S /WAITPID=$($app.Id) /D=$target"
if ($code -ne 0) { throw "Update handoff for the exited process failed: $code" }
Write-Host 'PASS updater handoff after the application process exits'

$sentinel = Join-Path $target 'preserve-user-file.txt'
[IO.File]::WriteAllText($sentinel, 'This test-created file must survive uninstall.')
# _?= runs the NSIS uninstaller in-place so its process completion is observable.
$code = Run-Setup $installedUninstaller "/S _?=$target"
if ($code -ne 0) { throw "Silent uninstall failed: $code" }
if (Test-Path -LiteralPath $installedExe) { throw 'Uninstall left the application executable.' }
if (-not (Test-Path -LiteralPath $sentinel)) { throw 'Uninstall removed an unrelated file.' }
if ((Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath $uninstallRegistration) -or (Test-Path -LiteralPath $startMenu)) { throw 'Uninstall registration or shortcuts were not cleaned up.' }
$settingsHashAfter = if (Test-Path -LiteralPath $settingsFile) { (Get-FileHash -LiteralPath $settingsFile).Hash } else { $null }
if ($settingsHashAfter -ne $settingsHash) { throw 'Installer smoke test altered existing SaruCodex preferences.' }
Write-Host 'PASS uninstall preserves unrelated files and user preferences'

# Only remove known test files from the verified workspace directory, never recursively.
Remove-Item -LiteralPath $sentinel
if (Test-Path -LiteralPath $installedUninstaller) { Remove-Item -LiteralPath $installedUninstaller }
if (@(Get-ChildItem -LiteralPath $target -Force).Count -eq 0) { Remove-Item -LiteralPath $target }
Write-Host 'Installer smoke test complete. Codex was not stopped or configured.'
