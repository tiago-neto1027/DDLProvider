[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$smokeRoot = Join-Path $repositoryRoot 'artifacts\installer-smoke'
$runId = [Guid]::NewGuid().ToString('N')
$runRoot = Join-Path $smokeRoot $runId
$publishDirectory = Join-Path $repositoryRoot 'artifacts\publish\win-x64'
$releaseDirectory = Join-Path $runRoot 'release'
$installerScript = Join-Path $repositoryRoot 'installer\DatabaseDdlMcp.nsi'
$makensis = Join-Path $repositoryRoot 'artifacts\tools\nsis-portable\makensis.exe'
if (-not (Test-Path -LiteralPath $makensis)) {
    $command = Get-Command makensis.exe -ErrorAction SilentlyContinue
    if ($command) { $makensis = $command.Source }
}
if (-not (Test-Path -LiteralPath $makensis)) { throw 'NSIS 3.13 makensis.exe was not found.' }
if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory 'DDLProvider.exe'))) {
    throw 'Publish the self-contained application before running installer smoke tests.'
}

New-Item -ItemType Directory -Force -Path $releaseDirectory | Out-Null
$installDirectory = Join-Path $runRoot 'application'
$testConfigPath = Join-Path $runRoot 'config\appsettings.json'
$productKey = "Software\Microsoft\Windows\CurrentVersion\Uninstall\DatabaseDdlMcp-Smoke-$runId"
$startMenuFolder = "Database DDL MCP Smoke $runId"
$oldConfigOverride = $env:DATABASE_DDL_MCP_CONFIG
$env:DATABASE_DDL_MCP_CONFIG = $testConfigPath

function Build-SmokeInstaller {
    param(
        [Parameter(Mandatory)] [string] $Version,
        [Parameter(Mandatory)] [string] $InstalledSelfTestCommand
    )

    $fileVersion = "$Version.0"
    $arguments = @(
        "/DAppVersion=$Version",
        "/DFileVersion=$fileVersion",
        "/DPublishDir=$publishDirectory",
        "/DOutputDir=$releaseDirectory",
        "/DProjectRoot=$repositoryRoot",
        "/DProductKey=$productKey",
        "/DStartMenuFolder=$startMenuFolder",
        '/DStageSelfTestCommand=--self-test',
        "/DInstalledSelfTestCommand=$InstalledSelfTestCommand",
        $installerScript
    )
    & $makensis @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "NSIS smoke installer compilation failed with exit code $LASTEXITCODE." }
    return Join-Path $releaseDirectory "DatabaseDdlMcp-Setup-$Version-win-x64.exe"
}

function Invoke-Installer {
    param(
        [Parameter(Mandatory)] [string] $Executable,
        [Parameter(Mandatory)] [string[]] $Arguments
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $Executable
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    # NSIS treats /D= as the final command-line parameter and reads its path
    # through the end of the command line, including spaces, without quotes.
    $startInfo.Arguments = $Arguments -join ' '
    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        $process.WaitForExit()
        return $process.ExitCode
    }
    finally {
        $process.Dispose()
    }
}

function Cancel-InstallerBeforeInstall {
    param([Parameter(Mandatory)] [string] $Executable)

    if (-not ('InstallerSmokeNative' -as [type])) {
        Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class InstallerSmokeNative {
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);
}
'@
    }

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $Executable
    $startInfo.UseShellExecute = $false
    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        $window = [IntPtr]::Zero
        while ([DateTime]::UtcNow -lt $deadline) {
            $process.Refresh()
            $window = $process.MainWindowHandle
            if ($window -ne [IntPtr]::Zero) { break }
            Start-Sleep -Milliseconds 100
        }
        if ($window -eq [IntPtr]::Zero) { throw 'Could not find the installer wizard to exercise cancellation.' }
        [void] [InstallerSmokeNative]::SendMessage($window, 0x0111, [IntPtr] 2, [IntPtr]::Zero)
        if (-not $process.WaitForExit(10000)) { throw 'Installer did not close after cancellation.' }
    }
    finally {
        if (-not $process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
}

function Invoke-AppSelfTestWithoutDotnet {
    param([Parameter(Mandatory)] [string] $Executable)

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $Executable
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.EnvironmentVariables['PATH'] = "$env:SystemRoot\System32"
    $startInfo.Arguments = '--self-test'
    $process = [System.Diagnostics.Process]::Start($startInfo)
    try {
        $process.WaitForExit()
        return $process.ExitCode
    }
    finally {
        $process.Dispose()
    }
}

try {
    $firstInstaller = Build-SmokeInstaller -Version '1.0.2' -InstalledSelfTestCommand '--self-test'
    $exitCode = Invoke-Installer -Executable $firstInstaller -Arguments @('/S', "/D=$installDirectory")
    if ($exitCode -ne 0) { throw "Clean install returned exit code $exitCode." }
    if (-not (Test-Path -LiteralPath (Join-Path $installDirectory 'DDLProvider.exe'))) { throw 'Clean install did not place the executable in the target directory.' }
    if ((Get-ItemPropertyValue -Path "Registry::HKEY_CURRENT_USER\$productKey" -Name DisplayVersion) -ne '1.0.2') { throw 'Clean install did not register the expected version.' }
    if ((Invoke-AppSelfTestWithoutDotnet -Executable (Join-Path $installDirectory 'DDLProvider.exe')) -ne 0) { throw 'The installed application failed its startup check without .NET on PATH.' }
    Set-Content -LiteralPath (Join-Path $installDirectory 'rollback-marker.txt') -Value 'preserve-on-failed-update' -Encoding ascii
    Write-Output 'PASS: clean per-user install and startup check'

    $failedUpdate = Build-SmokeInstaller -Version '1.0.3' -InstalledSelfTestCommand '--intentional-self-test-failure'
    $exitCode = Invoke-Installer -Executable $failedUpdate -Arguments @('/S', "/D=$installDirectory")
    if ($exitCode -eq 0) { throw 'The intentionally failing update unexpectedly returned success.' }
    if (-not (Test-Path -LiteralPath (Join-Path $installDirectory 'rollback-marker.txt'))) { throw 'Failed update did not restore the previous installation directory.' }
    if ((Get-ItemPropertyValue -Path "Registry::HKEY_CURRENT_USER\$productKey" -Name DisplayVersion) -ne '1.0.2') { throw 'Failed update did not preserve the previous registered version.' }
    if (Test-Path -LiteralPath "$installDirectory.__previous") { throw 'Failed update left an unexpected backup directory.' }
    Write-Output 'PASS: failed update rolled back files and registration'

    $successfulUpdate = Build-SmokeInstaller -Version '1.0.4' -InstalledSelfTestCommand '--self-test'
    $exitCode = Invoke-Installer -Executable $successfulUpdate -Arguments @('/S', "/D=$installDirectory")
    if ($exitCode -ne 0) { throw "Successful update returned exit code $exitCode." }
    if ((Get-ItemPropertyValue -Path "Registry::HKEY_CURRENT_USER\$productKey" -Name DisplayVersion) -ne '1.0.4') { throw 'Successful update did not update its registered version.' }
    if (Test-Path -LiteralPath "$installDirectory.__previous") { throw 'Successful update left its backup directory behind.' }
    if ((Invoke-AppSelfTestWithoutDotnet -Executable (Join-Path $installDirectory 'DDLProvider.exe')) -ne 0) { throw 'Updated application failed its startup check without .NET on PATH.' }
    Write-Output 'PASS: successful update and backup cleanup'

    $cancelledUpdate = Build-SmokeInstaller -Version '1.0.5' -InstalledSelfTestCommand '--self-test'
    Cancel-InstallerBeforeInstall -Executable $cancelledUpdate
    if ((Get-ItemPropertyValue -Path "Registry::HKEY_CURRENT_USER\$productKey" -Name DisplayVersion) -ne '1.0.4') { throw 'Cancelling before installation changed the registered version.' }
    if (-not (Test-Path -LiteralPath (Join-Path $installDirectory 'DDLProvider.exe'))) { throw 'Cancelling before installation changed the existing application files.' }
    if (Test-Path -LiteralPath "$installDirectory.__previous") { throw 'Cancelling before installation created or retained a previous-version backup.' }
    Write-Output 'PASS: cancelling the wizard before installation leaves the existing version untouched'

    $uninstaller = Join-Path $installDirectory 'Uninstall.exe'
    if (-not (Test-Path -LiteralPath $uninstaller)) { throw 'Installer did not create an uninstaller.' }
    $exitCode = Invoke-Installer -Executable $uninstaller -Arguments @('/S')
    if ($exitCode -ne 0) { throw "Silent uninstall returned exit code $exitCode." }
    $uninstallDeadline = [DateTime]::UtcNow.AddSeconds(10)
    while ((Test-Path -LiteralPath $installDirectory) -and [DateTime]::UtcNow -lt $uninstallDeadline) { Start-Sleep -Milliseconds 100 }
    if (Test-Path -LiteralPath $installDirectory) { throw 'Uninstall left the isolated application directory behind.' }
    if (Test-Path -LiteralPath "Registry::HKEY_CURRENT_USER\$productKey") { throw 'Uninstall left its isolated registry entry behind.' }
    if (Test-Path -LiteralPath $testConfigPath) { throw 'Uninstall did not remove the isolated test configuration.' }
    Write-Output 'PASS: isolated uninstall and user-data cleanup'
}
finally {
    if ($null -eq $oldConfigOverride) {
        Remove-Item Env:DATABASE_DDL_MCP_CONFIG -ErrorAction SilentlyContinue
    }
    else {
        $env:DATABASE_DDL_MCP_CONFIG = $oldConfigOverride
    }
}
