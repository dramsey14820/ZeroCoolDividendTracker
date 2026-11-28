<#
.SYNOPSIS
    Publishes the unpackaged Windows Desktop .NET MAUI app and builds the WiX v7 MSI installer.

.EXAMPLE
    .\scripts\build-windows-msi.ps1 -Version 1.0.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$Configuration = 'Release',

    [Parameter(Mandatory = $false)]
    [string]$Version = '1.0.0',

    [Parameter(Mandatory = $false)]
    [string]$Runtime = 'win-x64',

    [Parameter(Mandatory = $false)]
    [string]$OutputDir = 'artifacts/installer'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    throw 'Building the Windows WiX MSI installer requires Windows.'
}

if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
    throw "Invalid Version '$Version'. Expected semantic/MSI numeric format such as '1.0.0' or '1.0.0.0'."
}

$repoRoot = Split-Path -Path $PSScriptRoot -Parent
$mauiProject = Join-Path -Path $repoRoot -ChildPath 'src\DividendTracker.Maui\DividendTracker.Maui.csproj'
$wixProject = Join-Path -Path $repoRoot -ChildPath 'installer\DividendTracker.Setup\DividendTracker.Setup.wixproj'
$fullPublishPath = Join-Path -Path $repoRoot -ChildPath "artifacts\publish\$Runtime"
$fullOutputDir = if ([System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir
} else {
    Join-Path -Path $repoRoot -ChildPath $OutputDir
}

if (Test-Path -Path $fullPublishPath) {
    Remove-Item -Path $fullPublishPath -Recurse -Force
}

New-Item -Path $fullOutputDir -ItemType Directory -Force | Out-Null

Write-Host "[1/3] Publishing unpackaged Windows MAUI app ($Runtime, $Configuration, v$Version)..." -ForegroundColor Cyan
& dotnet publish $mauiProject `
    -f net10.0-windows10.0.19041.0 `
    -c $Configuration `
    -p:RuntimeIdentifierOverride=$Runtime `
    -p:WindowsPackageType=None `
    -p:WindowsAppSDKSelfContained=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -p:ApplicationDisplayVersion=$Version `
    -o $fullPublishPath

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

Write-Host "[2/3] Building WiX v7 MSI installer..." -ForegroundColor Cyan
$wixOutput = & dotnet build $wixProject `
    -c $Configuration `
    "-p:PublishDir=$fullPublishPath" `
    "-p:PackageVersion=$Version" 2>&1

$wixOutput | ForEach-Object { Write-Host $_ }

if ($LASTEXITCODE -ne 0) {
    if (($wixOutput -join "`n") -match 'WIX7015') {
        Write-Warning "WiX v7 requires a one-time EULA acceptance. Review https://wixtoolset.org/osmf/ and run: wix eula accept wix7"
    }
    throw "WiX MSI build failed with exit code $LASTEXITCODE."
}

Write-Host "[3/3] Copying MSI to '$fullOutputDir'..." -ForegroundColor Cyan
$wixBinDir = Join-Path -Path $repoRoot -ChildPath 'installer\DividendTracker.Setup\bin'
$builtMsi = Get-ChildItem -Path $wixBinDir -Recurse -Filter 'ZeroCoolDividendTracker.msi' |
    Sort-Object LastWriteTimeUtc -Descending |
    Select-Object -First 1

if ($null -eq $builtMsi) {
    throw "Could not find generated ZeroCoolDividendTracker.msi under '$wixBinDir'."
}

$targetMsiPath = Join-Path -Path $fullOutputDir -ChildPath "ZeroCoolDividendTracker-$Version-$Runtime.msi"
Copy-Item -Path $builtMsi.FullName -Destination $targetMsiPath -Force

$sizeMb = [math]::Round((Get-Item -Path $targetMsiPath).Length / 1MB, 2)
Write-Host ""
Write-Host "MSI build succeeded: $targetMsiPath ($sizeMb MB)" -ForegroundColor Green
