#!/usr/bin/env pwsh
# REAL end-to-end run: dedicated TEST SQL Server database + real ASP.NET Core
# backend + real Vite proxy + Playwright with zero API mocks.
# Never touches the user database: refuses unless the catalog looks like a test DB.
param([int]$ApiPort = 18081, [int]$WebPort = 5174)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (Test-Path .env) { Get-Content .env | ForEach-Object { if ($_ -match '^\s*([^#=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1].Trim(), $Matches[2].Trim(), "Process") } } }

$testConn = $env:TEST_SQLSERVER_CONNECTION_STRING
if ([string]::IsNullOrWhiteSpace($testConn)) { Write-Host "ERROR: TEST_SQLSERVER_CONNECTION_STRING not set."; exit 1 }
if ($testConn -notmatch '(?i)Database\s*=\s*([^;]*test[^;]*)') {
  Write-Host "ERROR: refusing real E2E: TEST_SQLSERVER_CONNECTION_STRING must target a dedicated test database."
  exit 1
}
$dbName = $Matches[1].Trim()
Write-Host "Real E2E against test database [$dbName]"

$backend = $null; $frontend = $null
try {
  Write-Host "Starting backend on :$ApiPort ..."
  $env:SQLSERVER_CONNECTION_STRING = $testConn
  $env:UWatchTube__SqlServerConnectionString = $testConn
  $env:UWatchTube__DatabaseProvider = "SqlServer"
  $env:ASPNETCORE_URLS = "http://localhost:$ApiPort"
  $env:ASPNETCORE_ENVIRONMENT = "Development"
  $backend = Start-Process -FilePath "dotnet" -ArgumentList "run --project src/UWatchTube.Api/UWatchTube.Api.csproj -c Release --no-launch-profile" -WorkingDirectory $root -PassThru -WindowStyle Hidden
  $deadline = (Get-Date).AddSeconds(120)
  while ((Get-Date) -lt $deadline) {
    try { $h = Invoke-RestMethod "http://localhost:$ApiPort/api/v1/health" -TimeoutSec 5; if ($h.status -eq 'healthy') { break } } catch { Start-Sleep -Seconds 3 }
  }
  try { $h = Invoke-RestMethod "http://localhost:$ApiPort/api/v1/health" -TimeoutSec 5 } catch { Write-Host "ERROR: backend never became healthy."; exit 1 }
  Write-Host "Backend healthy."

  Write-Host "Starting Vite proxy on :$WebPort ..."
  $env:VITE_BACKEND_URL = "http://localhost:$ApiPort"
  $env:E2E_BASE_URL = "http://localhost:$WebPort"
  $frontend = Start-Process -FilePath "cmd" -ArgumentList "/c npx vite --port $WebPort --strictPort" -WorkingDirectory (Join-Path $root "src/UWatchTube.Web") -PassThru -WindowStyle Hidden
  $deadline = (Get-Date).AddSeconds(90)
  while ((Get-Date) -lt $deadline) {
    try { Invoke-WebRequest "http://localhost:$WebPort/" -UseBasicParsing -TimeoutSec 5 | Out-Null; break } catch { Start-Sleep -Seconds 2 }
  }

  Write-Host "Running Playwright real suite ..."
  $env:E2E_BASE_URL = "http://localhost:$WebPort"
  Push-Location (Join-Path $root "tests/UWatchTube.E2E")
  try {
    npx --yes playwright test -c playwright.real.config.ts --reporter=list
    if ($LASTEXITCODE -ne 0) { throw "Playwright real suite failed" }
  } finally { Pop-Location }
  Write-Host "Real E2E passed"
}
finally {
  try {
    $owner = (Get-NetTCPConnection -LocalPort $WebPort -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess
    if ($owner) { Stop-Process -Id $owner -Force -ErrorAction SilentlyContinue }
  } catch { }
  if ($frontend -ne $null -and -not $frontend.HasExited) { Stop-Process -Id $frontend.Id -Force -ErrorAction SilentlyContinue }
  if ($backend -ne $null -and -not $backend.HasExited) { Stop-Process -Id $backend.Id -Force -ErrorAction SilentlyContinue }
}
