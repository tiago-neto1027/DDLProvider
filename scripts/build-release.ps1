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
$installerScript = Join-Path $repositoryRoot "installer\DatabaseDdlMcp.iss"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "The .NET 10 SDK is required to build the release."
}

$isccCommand = Get-Command ISCC.exe -ErrorAction SilentlyContinue
$isccPath = if ($isccCommand) { $isccCommand.Source } else { $null }
if (-not $isccPath) {
    $candidate = Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"
    if (Test-Path -LiteralPath $candidate) { $isccPath = $candidate }
}
if (-not $isccPath) {
    throw "Inno Setup 6 was not found. Install it and ensure ISCC.exe is on PATH."
}

New-Item -ItemType Directory -Force -Path $publishDirectory, $releaseDirectory | Out-Null
$env:NUGET_PACKAGES = Join-Path $repositoryRoot ".nuget-packages"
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

& (Join-Path $PSScriptRoot "generate-third-party-notices.ps1") -OutputDirectory $publishDirectory
if ($LASTEXITCODE -ne 0) { throw "Third-party notices generation failed." }

& $isccPath "/DAppVersion=$Version" "/DPublishDir=$publishDirectory" "/DOutputDir=$releaseDirectory" $installerScript
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }

$installerPath = Join-Path $releaseDirectory "DatabaseDdlMcp-Setup-$Version-win-x64.exe"
if (-not (Test-Path -LiteralPath $installerPath)) { throw "Expected installer was not produced: $installerPath" }
$hash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath ($installerPath + ".sha256") -Encoding ascii -Value "$hash  $(Split-Path -Leaf $installerPath)"
Write-Output "Created installer: $installerPath"
Write-Output "SHA-256: $hash"
