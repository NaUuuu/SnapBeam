<#
.SYNOPSIS
    Compiles SnapBeam Windows executable locally and outputs SnapBeam.exe to the project root.
#>
param(
    [string]$RootDir = (Split-Path -Parent $PSScriptRoot),
    [string]$Proxy = $env:HTTPS_PROXY
)

$ErrorActionPreference = "Stop"

if ($Proxy) {
    $env:HTTP_PROXY = $Proxy
    $env:HTTPS_PROXY = $Proxy
    $env:ALL_PROXY = $Proxy
}

# Sync icon first
& "$PSScriptRoot\sync-icons.ps1" -RootDir $RootDir

# Stop running SnapBeam.exe if currently active so output exe can be replaced
Get-Process -Name "SnapBeam" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

$csproj = Join-Path $RootDir "windows\SnapBeam.csproj"
$publishDir = Join-Path $RootDir "windows\bin\publish"

Write-Host "[build-windows] Publishing SnapBeam.exe..."
& dotnet publish $csproj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$builtExe = Join-Path $publishDir "SnapBeam.exe"
$targetExe = Join-Path $RootDir "SnapBeam.exe"

Copy-Item -Path $builtExe -Destination $targetExe -Force
$info = Get-Item $targetExe
Write-Host "[build-windows] Success! -> $($info.FullName) ($([Math]::Round($info.Length / 1MB, 2)) MB)"
