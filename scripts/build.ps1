#!/usr/bin/env pwsh
$ErrorActionPreference = "Continue"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
Write-Host "=== backend restore + Release build ==="
dotnet restore UWatchTube.slnx
if ($LASTEXITCODE -ne 0) { throw "restore failed" }
dotnet build UWatchTube.slnx -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Write-Host "=== frontend build ==="
Push-Location src/UWatchTube.Web
npm ci --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { throw "npm ci failed" }
npm run typecheck
if ($LASTEXITCODE -ne 0) { throw "typecheck failed" }
npm run build
if ($LASTEXITCODE -ne 0) { throw "frontend build failed" }
Pop-Location
$wwwroot = "src/UWatchTube.Api/wwwroot"
if (Test-Path $wwwroot) { Remove-Item $wwwroot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
Copy-Item "src/UWatchTube.Web/dist/*" $wwwroot -Recurse -Force
Write-Host "Build OK"
