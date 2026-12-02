[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot "..\artifacts\publish\win-x64")
)

$ErrorActionPreference = "Stop"
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$projectFile = Join-Path $projectRoot "DDLProvider.csproj"
$assetsPath = Join-Path $projectRoot "obj\project.assets.json"
if (-not (Test-Path -LiteralPath $assetsPath)) { throw "Restore the project before generating notices: dotnet restore" }

$assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
$packageRoot = $assets.packageFolders.PSObject.Properties.Name | Select-Object -First 1
if (-not $packageRoot) { throw "Could not determine the NuGet package cache from project.assets.json." }
$packageRoot = $packageRoot.TrimEnd('\', '/')
$packages = @($assets.libraries.PSObject.Properties.Name | Where-Object { $_ -match '^[^/]+/[^/]+' } | Sort-Object -Unique)

$licenseDirectory = Join-Path $OutputDirectory "licenses"
New-Item -ItemType Directory -Force -Path $OutputDirectory, $licenseDirectory | Out-Null
Get-ChildItem -LiteralPath $licenseDirectory -Force -ErrorAction SilentlyContinue | Remove-Item -Force -Recurse

$rows = [System.Collections.Generic.List[string]]::new()
$copiedContent = @{}
foreach ($package in $packages) {
    $parts = $package.Split('/', 2)
    $id = $parts[0]
    $version = $parts[1]
    $packageDirectory = Join-Path (Join-Path $packageRoot $id.ToLowerInvariant()) $version
    $nuspec = Get-ChildItem -LiteralPath $packageDirectory -Filter '*.nuspec' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $nuspec) {
        $rows.Add("| $id | $version | License metadata not found in package metadata |")
        continue
    }

    [xml]$spec = Get-Content -LiteralPath $nuspec.FullName
    $licenseElement = $spec.package.metadata.license
    $license = if ($licenseElement) { $licenseElement.InnerText } else { $spec.package.metadata.licenseUrl }
    if ([string]::IsNullOrWhiteSpace($license)) { $license = "Review package metadata" }

    $licenseUrl = "https://www.nuget.org/packages/$id/$version"
    $rows.Add("| [$id]($licenseUrl) | $version | $license |")

    $candidateFiles = Get-ChildItem -LiteralPath $packageDirectory -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^(LICENSE|LICENCE|COPYING|THIRD-PARTY-NOTICES)(\..*)?$' }
    foreach ($file in $candidateFiles) {
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        if ($copiedContent.ContainsKey($hash)) { continue }
        $safeId = ($id -replace '[^A-Za-z0-9._-]', '_')
        $destinationName = "$safeId-$version-$($file.Name)"
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $licenseDirectory $destinationName)
        $copiedContent[$hash] = $destinationName
    }
}

$content = @(
    "# Third-party notices included in this release",
    "",
    "Generated from the exact package graph in `DDLProvider.csproj` and `obj/project.assets.json`.",
    "Bundled license and notice files are in the adjacent `licenses` directory.",
    "",
    "| Package | Version | Declared license |",
    "| --- | --- | --- |"
) + $rows + @("", "Review each upstream package's license and notices before redistribution.", "")
Set-Content -LiteralPath (Join-Path $OutputDirectory "THIRD-PARTY-NOTICES.md") -Encoding utf8 -Value $content
Write-Output "Generated notices for $($packages.Count) packages in $OutputDirectory."
