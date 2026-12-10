#!/usr/bin/env pwsh
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
Write-Host "=== uWatchTube dev ==="
if (Test-Path .env) { Get-Content .env | ForEach-Object { if ($_ -match '^\s*([^#=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1].Trim(), $Matches[2].Trim(), "Process") } } }
# Single source of truth for dev backend port is UWatchTube:HttpPort (appsettings.json, default 8080).
# --no-launch-profile prevents Properties/launchSettings.json from overriding the port (e.g. 5089 drift -> Vite 502).
# Vite proxy (vite.config.ts) defaults to http://localhost:8080; override with $env:VITE_BACKEND_URL if needed.
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/UWatchTube.Api/UWatchTube.Api.csproj --no-launch-profile
