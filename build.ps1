<#
.SYNOPSIS
    Builds and optionally packages RedisAssetCache (Release / net8.0) on Windows.
.EXAMPLE
    .\build.ps1 -OpenSimLibDir "C:\opensim\bin"
.EXAMPLE
    .\build.ps1 -OpenSimLibDir "C:\opensim\bin" -Package
#>
[CmdletBinding()]
param(
    [string]$OpenSimLibDir = $env:OPENSIM_LIB_DIR,
    [switch]$Package
)

$ErrorActionPreference = "Stop"

$Version = "1.0.0"
$RootDir = $PSScriptRoot
$Proj = Join-Path $RootDir "RedisAssetCache.csproj"
$DistDir = Join-Path $RootDir "dist"

if ([string]::IsNullOrWhiteSpace($OpenSimLibDir)) {
    $DefaultLib = Join-Path $RootDir "refs"
    if (Test-Path (Join-Path $DefaultLib "OpenSim.Framework.dll")) {
        $OpenSimLibDir = $DefaultLib
    } else {
        Write-Error "OpenSim.Framework.dll not found in $DefaultLib. Copy the required OpenSimulator 0.9.3+ DLLs into refs\ (see refs\README.md) or pass -OpenSimLibDir C:\path\to\opensim\bin."
    }
}

if (-not (Test-Path $OpenSimLibDir -PathType Container)) {
    Write-Error "OpenSimLibDir directory does not exist: $OpenSimLibDir"
}
$LibDir = (Resolve-Path $OpenSimLibDir).Path

if (-not (Test-Path (Join-Path $LibDir "OpenSim.Framework.dll"))) {
    Write-Error "OpenSim.Framework.dll not found in $LibDir"
}

Write-Host "==> Building RedisAssetCache v$Version (Release / net8.0)"
Write-Host "    OpenSim libs: $LibDir"

& dotnet build $Proj -c Release "-p:OpenSimLibDir=$LibDir"
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$OutDir = Join-Path $RootDir "bin\Release\net8.0"
if (-not (Test-Path $DistDir)) {
    New-Item -ItemType Directory -Path $DistDir | Out-Null
} else {
    Get-ChildItem -Path $DistDir -Force | Remove-Item -Recurse -Force
}

Get-ChildItem -Path $OutDir -Filter "*.dll" | ForEach-Object {
    if (Test-Path (Join-Path $LibDir $_.Name)) {
        Write-Host "  Skipping OpenSim core DLL: $($_.Name)"
    } else {
        Copy-Item $_.FullName $DistDir -Force
    }
}

Copy-Item (Join-Path $RootDir "RedisCache.ini.example") $DistDir -Force

if ($Package) {
    $StageName = "RedisAssetCache-v$Version"
    $StageDir = Join-Path $DistDir $StageName
    $StageBin = Join-Path $StageDir "bin"
    New-Item -ItemType Directory -Path $StageBin -Force | Out-Null

    Get-ChildItem -Path $DistDir -Filter "*.dll" | Copy-Item -Destination $StageBin -Force
    foreach ($doc in @("README.md", "LICENSE", "CHANGELOG.md", "RedisCache.ini.example", "QA_CHECKLIST.md")) {
        $docPath = Join-Path $RootDir $doc
        if (Test-Path $docPath) { Copy-Item $docPath $StageDir -Force }
    }

    $ZipPath = Join-Path $DistDir "$StageName.zip"
    Compress-Archive -Path $StageDir -DestinationPath $ZipPath -CompressionLevel Optimal -Force
    Remove-Item $StageDir -Recurse -Force
    Write-Host "==> Packaged release archive: $ZipPath"
}

Write-Host ""
Write-Host "==> RedisAssetCache build complete! Ready-to-deploy files in: $DistDir"
Get-ChildItem $DistDir | Format-Table Name, Length -AutoSize
