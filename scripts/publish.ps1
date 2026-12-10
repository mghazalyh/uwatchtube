#!/usr/bin/env pwsh
# Builds self-contained portable bundles:
#   dist/uwatchtube-win-x64/
#   dist/uwatchtube-osx-arm64/
#   dist/uwatchtube-osx-x64/
# Each bundle runs with its own .NET runtime (no SDK needed) and connects to
# the SAME LAN SQL Server (see config/uwatchtube.env.example).
param(
  [string]$Runtime = "",
  [switch]$SkipTests,
  [string]$OutDir = "publish",
  [switch]$All
)
$ErrorActionPreference = "Continue"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Build-Frontend {
  Write-Host "=== frontend ==="
  Push-Location (Join-Path $root "src/UWatchTube.Web")
  npm ci --no-audit --no-fund
  if ($LASTEXITCODE -ne 0) {
    # A running Vite dev server locks native binding files, making `npm ci`
    # (which wipes node_modules first) fail. `npm install` updates in place
    # without unlinking locked files, then we verify the install works.
    Write-Host "npm ci failed; attempting in-place npm install ..."
    npm install --no-audit --no-fund --prefer-offline
    if ($LASTEXITCODE -ne 0) { throw "npm install failed" }
    npx --no-install vite --version
    if ($LASTEXITCODE -ne 0) { throw "frontend dependencies unusable" }
    Write-Host "Proceeding with repaired node_modules."
  }
  npm run build
  if ($LASTEXITCODE -ne 0) { throw "frontend build failed" }
  Pop-Location
  $wwwroot = Join-Path $root "src/UWatchTube.Api/wwwroot"
  if (Test-Path $wwwroot) { Remove-Item $wwwroot -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
  Copy-Item (Join-Path $root "src/UWatchTube.Web/dist/*") $wwwroot -Recurse -Force
}

function Build-Bundle([string]$rid, [string]$dest) {
  Write-Host "=== bundle $rid -> $dest ==="
  if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  if ([string]::IsNullOrWhiteSpace($rid)) {
    dotnet publish (Join-Path $root "src/UWatchTube.Api/UWatchTube.Api.csproj") -c Release -o $dest
  } else {
    dotnet publish (Join-Path $root "src/UWatchTube.Api/UWatchTube.Api.csproj") -c Release -o $dest -r $rid --self-contained true
  }
  if ($LASTEXITCODE -ne 0) { throw "publish failed for $rid" }
  $tpl = Join-Path $root "dist-template"
  Copy-Item (Join-Path $tpl "run.ps1") $dest -Force
  Copy-Item (Join-Path $tpl "run.sh") $dest -Force
  Copy-Item (Join-Path $tpl "README.md") $dest -Force
  Copy-Item (Join-Path $tpl "config") (Join-Path $dest "config") -Recurse -Force
  New-Item -ItemType Directory -Force -Path (Join-Path $dest "data/media") | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path $dest "data/temp") | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path $dest "data/logs") | Out-Null
  New-Item -ItemType Directory -Force -Path (Join-Path $dest "tools") | Out-Null
  Copy-Item (Join-Path $tpl "tools/*") (Join-Path $dest "tools") -Recurse -Force
  New-Item -ItemType Directory -Force -Path (Join-Path $dest "scripts") | Out-Null
  Copy-Item (Join-Path $root "scripts/zrok-share.ps1") (Join-Path $dest "scripts") -Force
  Copy-Item (Join-Path $root "scripts/zrok-share.sh") (Join-Path $dest "scripts") -Force
  Write-Host "Bundle ready: $dest"
}

if (-not $SkipTests) {
  Write-Host "=== running tests ==="
  & "$root/scripts/test.ps1"
  if ($LASTEXITCODE -ne 0) { throw "tests failed" }
}
Build-Frontend
if ($All) {
  Build-Bundle "win-x64" (Join-Path $root "dist/uwatchtube-win-x64")
  Build-Bundle "osx-arm64" (Join-Path $root "dist/uwatchtube-osx-arm64")
  Build-Bundle "osx-x64" (Join-Path $root "dist/uwatchtube-osx-x64")
} else {
  Build-Bundle $Runtime (Join-Path $root $OutDir)
}
Write-Host "Done"
