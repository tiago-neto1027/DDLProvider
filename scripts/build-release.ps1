[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:\.\d+)?$')]
    [string]$Version
)

$ErrorActionPreference = "Stop"
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$publishDirectory = Join-Path $repositoryRoot "artifacts\publish\win-x64"
$releaseDirectory = Join-Path $repositoryRoot "artifacts\release"
$installerScript = Join-Path $repositoryRoot "installer\DatabaseDdlMcp.nsi"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "The .NET 10 SDK is required to build the release."
}

$makensisCommand = Get-Command makensis.exe -ErrorAction SilentlyContinue
$makensisPath = if ($makensisCommand) { $makensisCommand.Source } else { $null }
if (-not $makensisPath) {
    $candidate = Join-Path $repositoryRoot "artifacts\tools\nsis-portable\makensis.exe"
    if (Test-Path -LiteralPath $candidate) { $makensisPath = $candidate }
}
if (-not $makensisPath) {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} "NSIS\makensis.exe"),
        (Join-Path $env:ProgramFiles "NSIS\makensis.exe")
    )
    $makensisPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $makensisPath) {
    throw "NSIS 3.13 was not found. Install NSIS or provide makensis.exe on PATH."
}

New-Item -ItemType Directory -Force -Path $publishDirectory, $releaseDirectory | Out-Null
$previousNuGetPackages = $env:NUGET_PACKAGES
$env:NUGET_PACKAGES = Join-Path $repositoryRoot ".nuget-packages"
try {
    dotnet publish (Join-Path $repositoryRoot "DDLProvider.csproj") `
        --configuration Release `
        --runtime win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -p:PublishTrimmed=false `
        --output $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
}
finally {
    if ($null -eq $previousNuGetPackages) {
        Remove-Item Env:NUGET_PACKAGES -ErrorAction SilentlyContinue
    }
    else {
        $env:NUGET_PACKAGES = $previousNuGetPackages
    }
}

& (Join-Path $PSScriptRoot "generate-third-party-notices.ps1") -OutputDirectory $publishDirectory
if ($LASTEXITCODE -ne 0) { throw "Third-party notices generation failed." }

$versionParts = $Version.Split('.')
$fileVersion = if ($versionParts.Count -eq 3) { "$Version.0" } else { $Version }
& $makensisPath "/DAppVersion=$Version" "/DFileVersion=$fileVersion" "/DPublishDir=$publishDirectory" "/DOutputDir=$releaseDirectory" "/DProjectRoot=$repositoryRoot" $installerScript
if ($LASTEXITCODE -ne 0) { throw "NSIS failed with exit code $LASTEXITCODE." }

$installerPath = Join-Path $releaseDirectory "DatabaseDdlMcp-Setup-$Version-win-x64.exe"
if (-not (Test-Path -LiteralPath $installerPath)) { throw "Expected installer was not produced: $installerPath" }
$hash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath ($installerPath + ".sha256") -Encoding ascii -Value "$hash  $(Split-Path -Leaf $installerPath)"
Write-Output "Created installer: $installerPath"
Write-Output "SHA-256: $hash"
