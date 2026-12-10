#!/usr/bin/env pwsh
# Full quality gate. Prints "All tests passed" ONLY if every applicable step succeeds.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (Test-Path .env) { Get-Content .env | ForEach-Object { if ($_ -match '^\s*([^#=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1].Trim(), $Matches[2].Trim(), "Process") } } }

function Step($name, [scriptblock]$body) {
  Write-Host "=== $name ==="
  & $body
  if ($LASTEXITCODE -ne 0) { throw "$name failed" }
}

Step "restore + Release build" { dotnet build UWatchTube.slnx -c Release --nologo -v q }
Step "backend unit tests" { dotnet test tests/UWatchTube.UnitTests/UWatchTube.UnitTests.csproj -c Release --no-build --nologo }
Step "SQL Server integration tests" {
  if ([string]::IsNullOrWhiteSpace($env:TEST_SQLSERVER_CONNECTION_STRING)) {
    Write-Host "(no TEST_SQLSERVER_CONNECTION_STRING; SQL tests self-skip)"
    cmd /c exit 0
  } else {
    dotnet test tests/UWatchTube.IntegrationTests/UWatchTube.IntegrationTests.csproj -c Release --no-build --nologo
  }
}
Step "API tests" { dotnet test tests/UWatchTube.ApiTests/UWatchTube.ApiTests.csproj -c Release --no-build --nologo }

Step "frontend" {
  Push-Location (Join-Path $root "src/UWatchTube.Web")
  try {
    npm ci --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) {
      Write-Host "npm ci failed; attempting in-place npm install ..."
      npm install --no-audit --no-fund --prefer-offline
      if ($LASTEXITCODE -ne 0) { throw "npm install failed" }
      npx --no-install vite --version
      if ($LASTEXITCODE -ne 0) { throw "frontend dependencies unusable" }
      Write-Host "Proceeding with repaired node_modules."
    }
    npm run typecheck
    if ($LASTEXITCODE -ne 0) { throw "typecheck failed" }
    npx vitest run
    if ($LASTEXITCODE -ne 0) { throw "vitest failed" }
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "frontend build failed" }
  } finally { Pop-Location }
}

# Playwright needs the real backend for proxy/thumbnail/player suites, and a
# healthy frontend built from current source. The suite runs against a
# DEDICATED test Vite instance (:5199, force-fresh optimizer cache) so a
# stale/broken shared dev server can never falsify results.
$startedBackend = $false
$backend = $null
$testVitePid = $null
try {
  $ok = $false
  try { $ok = (Invoke-RestMethod "http://localhost:8080/api/v1/health" -TimeoutSec 5).status -eq 'healthy' } catch { $ok = $false }
  if (-not $ok) {
    Write-Host "=== starting dev backend for E2E (temporary, Release to avoid Debug file locks) ==="
    $backend = Start-Process -FilePath "dotnet" -ArgumentList "run --project src/UWatchTube.Api/UWatchTube.Api.csproj -c Release --no-launch-profile" -WorkingDirectory $root -PassThru -WindowStyle Hidden
    $startedBackend = $true
    $deadline = (Get-Date).AddSeconds(180)
    while ((Get-Date) -lt $deadline) {
      try { if ((Invoke-RestMethod "http://localhost:8080/api/v1/health" -TimeoutSec 5).status -eq 'healthy') { break } } catch { Start-Sleep -Seconds 5 }
    }
  }
  Write-Host "=== starting dedicated test Vite on :5199 ==="
  $vite = Start-Process -FilePath "cmd" -ArgumentList "/c npx vite --port 5199 --strictPort --force" -WorkingDirectory (Join-Path $root "src/UWatchTube.Web") -PassThru -WindowStyle Hidden
  $deadline = (Get-Date).AddSeconds(120)
  while ((Get-Date) -lt $deadline) {
    try { Invoke-WebRequest "http://localhost:5199/" -UseBasicParsing -TimeoutSec 5 | Out-Null; break } catch { Start-Sleep -Seconds 2 }
  }
  try { $testVitePid = (Get-NetTCPConnection -LocalPort 5199 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1).OwningProcess } catch { }
  Step "Playwright UI + proxy + mobile suites" {
    Push-Location (Join-Path $root "tests/UWatchTube.E2E")
    try {
      $env:E2E_NO_SERVER = "1"
      $env:E2E_BASE_URL = "http://localhost:5199"
      npx playwright test --reporter=list
    } finally { Pop-Location }
  }
}
finally {
  if ($testVitePid) { Stop-Process -Id $testVitePid -Force -ErrorAction SilentlyContinue }
  if ($vite -ne $null -and -not $vite.HasExited) { Stop-Process -Id $vite.Id -Force -ErrorAction SilentlyContinue }
  if ($startedBackend -and $backend -ne $null -and -not $backend.HasExited) { Stop-Process -Id $backend.Id -Force -ErrorAction SilentlyContinue }
}

Step "real E2E (test database, no mocks)" { & "$root/scripts/real-e2e.ps1" }
Step "production single-origin smoke" { & "$root/scripts/smoke-prod.ps1" }

Write-Host "All tests passed"
