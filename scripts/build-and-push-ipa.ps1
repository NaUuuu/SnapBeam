<#
.SYNOPSIS
    Syncs assets\app.ico, rebuilds SnapBeam.exe locally, pushes to GitHub,
    waits for GitHub Actions to compile SnapBeam.ipa, and downloads SnapBeam.ipa to the project root.
#>
param(
    [string]$RootDir = (Split-Path -Parent $PSScriptRoot),
    [string]$Proxy = $env:HTTPS_PROXY,
    [string]$CommitMessage = "Update SnapBeam and trigger iOS IPA build"
)

$ErrorActionPreference = "Stop"

if ($Proxy) {
    $env:HTTP_PROXY = $Proxy
    $env:HTTPS_PROXY = $Proxy
    $env:ALL_PROXY = $Proxy
}

# 1. Sync icons & rebuild Windows exe locally
& "$PSScriptRoot\build-windows.ps1" -RootDir $RootDir -Proxy $Proxy

# 2. Commit & push changes to GitHub
Push-Location $RootDir
try {
    if (-not (Test-Path ".git")) {
        throw "Git repository not initialized in $RootDir yet."
    }

    if ($Proxy) {
        git config http.proxy $Proxy
        git config https.proxy $Proxy
    }

    git add -A
    $status = git status --porcelain
    if ($status) {
        git commit -m $CommitMessage
    }

    Write-Host "[ipa-build] Pushing to GitHub..."
    git push -u origin main

    # 3. Query GitHub Actions via GitHub REST API (using git credential manager token)
    $remoteUrl = git remote get-url origin
    if ($remoteUrl -match "github\.com[:/](.+?/.+?)(?:\.git)?$") {
        $repoFull = $Matches[1]
    } else {
        throw "Could not parse GitHub owner/repo from origin: $remoteUrl"
    }

    $credOut = "protocol=https`nhost=github.com`n" | git credential fill
    $token = ($credOut | Where-Object { $_ -match "^password=" } | Select-Object -First 1) -replace "^password=", ""
    if (-not $token) {
        Write-Host "[ipa-build] Pushed! Visit https://github.com/$repoFull/actions to download SnapBeam.ipa."
        return
    }

    $headers = @{
        "Authorization" = "Bearer $token"
        "Accept" = "application/vnd.github+json"
        "User-Agent" = "SnapBeam-Builder"
    }

    $proxyArgs = @{}
    if ($Proxy) { $proxyArgs["Proxy"] = $Proxy }

    $sha = (git rev-parse HEAD).Trim()
    Write-Host "[ipa-build] Waiting for GitHub Actions workflow on commit $($sha.Substring(0,7))..."

    $runId = $null
    for ($i = 0; $i -lt 24; $i++) {
        Start-Sleep -Seconds 5
        $runs = Invoke-RestMethod -Uri "https://api.github.com/repos/$repoFull/actions/runs?head_sha=$sha" -Headers $headers @proxyArgs
        if ($runs.workflow_runs.Count -gt 0) {
            $run = $runs.workflow_runs[0]
            $runId = $run.id
            Write-Host "[ipa-build] Workflow run #$runId status=$($run.status) conclusion=$($run.conclusion)"
            if ($run.status -eq "completed") {
                if ($run.conclusion -ne "success") {
                    throw "GitHub Actions build failed! Check https://github.com/$repoFull/actions/runs/$runId"
                }
                break
            }
        }
    }

    if (-not $runId) {
        Write-Host "[ipa-build] Workflow queued. Check https://github.com/$repoFull/actions"
        return
    }

    # Poll until completed (max ~10 minutes)
    for ($i = 0; $i -lt 60; $i++) {
        $run = Invoke-RestMethod -Uri "https://api.github.com/repos/$repoFull/actions/runs/$runId" -Headers $headers @proxyArgs
        Write-Host "[ipa-build] Run #$runId : $($run.status) ($($run.conclusion))"
        if ($run.status -eq "completed") {
            if ($run.conclusion -ne "success") {
                throw "GitHub Actions build failed! Check https://github.com/$repoFull/actions/runs/$runId"
            }
            break
        }
        Start-Sleep -Seconds 10
    }

    # Download SnapBeam-iOS-IPA artifact
    $artifacts = Invoke-RestMethod -Uri "https://api.github.com/repos/$repoFull/actions/runs/$runId/artifacts" -Headers $headers @proxyArgs
    $ipaArt = $artifacts.artifacts | Where-Object { $_.name -eq "SnapBeam-iOS-IPA" } | Select-Object -First 1
    if (-not $ipaArt) {
        throw "Artifact SnapBeam-iOS-IPA not found in run #$runId"
    }

    $zipPath = Join-Path $env:TEMP "SnapBeam-iOS-IPA.zip"
    $extractDir = Join-Path $env:TEMP "SnapBeam-iOS-IPA-extract"
    if (Test-Path $extractDir) { Remove-Item $extractDir -Recurse -Force }

    Write-Host "[ipa-build] Downloading SnapBeam.ipa artifact..."
    Invoke-WebRequest -Uri $ipaArt.archive_download_url -Headers $headers @proxyArgs -OutFile $zipPath
    Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

    $downloadedIpa = Join-Path $extractDir "SnapBeam.ipa"
    $finalIpa = Join-Path $RootDir "SnapBeam.ipa"
    Copy-Item $downloadedIpa $finalIpa -Force
    Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
    Remove-Item $extractDir -Recurse -Force -ErrorAction SilentlyContinue

    $ipaInfo = Get-Item $finalIpa
    Write-Host "[ipa-build] Success! -> $($ipaInfo.FullName) ($([Math]::Round($ipaInfo.Length / 1MB, 2)) MB)"
}
finally {
    Pop-Location
}
