#!/usr/bin/env pwsh
# Exposes the local uWatchTube backend through zrok (or any similar tunnel).
# Usage: .\scripts\zrok-share.ps1 [-Port 8080]
param([int]$Port = 8080)
$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($env:UWatchTube__HttpPort) -eq $false) { $Port = [int]$env:UWatchTube__HttpPort }

Write-Host "Checking http://localhost:$Port/api/v1/health ..."
try {
  $h = Invoke-RestMethod "http://localhost:$Port/api/v1/health" -TimeoutSec 10
  Write-Host ("Backend healthy (" + $h.status + ").")
} catch {
  Write-Host "ERROR: backend not reachable at http://localhost:$Port. Start uWatchTube first (scripts/dev.ps1 or run.ps1)."
  exit 1
}

if ($null -eq (Get-Command zrok -ErrorAction SilentlyContinue)) {
  Write-Host "ERROR: zrok executable not found in PATH. Install from https://zrok.io."
  exit 1
}

Write-Host "Starting: zrok share public localhost:$Port"
& zrok share public "localhost:$Port"
