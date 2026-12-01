<#
.SYNOPSIS
    Synchronizes assets\app.ico into both Windows and iOS app icons.
.DESCRIPTION
    Reads the highest-resolution image embedded in assets\app.ico using ImageMagick
    and generates the 1024x1024 PNG required by Xcode's AppIcon.appiconset.
#>
param(
    [string]$RootDir = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = "Stop"

$icoPath = Join-Path $RootDir "assets\app.ico"
if (-not (Test-Path $icoPath)) {
    throw "Icon file not found: $icoPath`nPlease place your multi-resolution .ico icon at $icoPath"
}

if (-not (Get-Command magick -ErrorAction SilentlyContinue)) {
    throw "ImageMagick ('magick') is required to convert app.ico to iOS AppIcon PNG."
}

$iconSetDir = Join-Path $RootDir "ios\SnapBeam\Assets.xcassets\AppIcon.appiconset"
New-Item -ItemType Directory -Force -Path $iconSetDir | Out-Null

# Inspect all frames in the .ico and pick the frame with the largest pixel area
$frameLines = & magick identify -format "%p %w %h`n" $icoPath
$bestIndex = 0
$bestArea = -1
foreach ($line in $frameLines) {
    $parts = $line.Trim() -split "\s+"
    if ($parts.Length -ge 3) {
        $idx = [int]$parts[0]
        $w = [int]$parts[1]
        $h = [int]$parts[2]
        $area = $w * $h
        if ($area -gt $bestArea) {
            $bestArea = $area
            $bestIndex = $idx
        }
    }
}

Write-Host "[sync-icons] Using frame [$bestIndex] (area=$bestArea) from $icoPath"

$iosIconOut = Join-Path $iconSetDir "AppIcon-1024.png"

# Render a crisp 1024x1024 opaque PNG (iOS icons require no alpha channel)
& magick "${icoPath}[$bestIndex]" `
    -background "#12141A" -alpha remove -alpha off `
    -filter Lanczos -resize 1024x1024! `
    -strip `
    "PNG24:$iosIconOut"

# Also copy app.ico into windows project resources if needed (csproj links ..\assets\app.ico directly)
$assetsRootJson = Join-Path $RootDir "ios\SnapBeam\Assets.xcassets\Contents.json"
@'
{
  "info" : {
    "author" : "xcode",
    "version" : 1
  }
}
'@ | Set-Content -Path $assetsRootJson -Encoding UTF8

$appIconJson = Join-Path $iconSetDir "Contents.json"
@'
{
  "images" : [
    {
      "filename" : "AppIcon-1024.png",
      "idiom" : "universal",
      "platform" : "ios",
      "size" : "1024x1024"
    }
  ],
  "info" : {
    "author" : "xcode",
    "version" : 1
  }
}
'@ | Set-Content -Path $appIconJson -Encoding UTF8

Write-Host "[sync-icons] Generated iOS AppIcon -> $iosIconOut"
