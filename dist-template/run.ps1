#!/usr/bin/env pwsh
# uWatchTube launcher (Windows). No Node.js or .NET SDK required (self-contained bundle).
# Configuration: config/uwatchtube.env (KEY=VALUE). SQL Server stays on the LAN.
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($root)) { $root = (Get-Location).Path }
Set-Location $root

function Load-EnvFile($path) {
  if (-not (Test-Path $path)) { return }
  Get-Content $path | ForEach-Object {
    if ($_ -match '^\s*([^#=]+)=(.*)$') {
      [Environment]::SetEnvironmentVariable($Matches[1].Trim(), $Matches[2].Trim(), "Process")
    }
  }
}

Load-EnvFile (Join-Path $root "config/uwatchtube.env")
if (Test-Path (Join-Path $root ".env")) { Load-EnvFile (Join-Path $root ".env") }

$port = $env:UWatchTube__HttpPort
if ([string]::IsNullOrWhiteSpace($port)) { $port = "8080" }
if ([string]::IsNullOrWhiteSpace($env:ASPNETCORE_URLS)) { $env:ASPNETCORE_URLS = "http://0.0.0.0:$port" }

$conn = $env:SQLSERVER_CONNECTION_STRING
if ([string]::IsNullOrWhiteSpace($conn)) { $conn = $env:UWatchTube__SqlServerConnectionString }
if ([string]::IsNullOrWhiteSpace($conn)) {
  Write-Host "ERROR: No SQL Server connection string configured."
  Write-Host "Set SQLSERVER_CONNECTION_STRING in config/uwatchtube.env (see config/uwatchtube.env.example)."
  Write-Host "uWatchTube will not start against a different database."
  exit 1
}

# Parse Data Source host/port for a reachability check (no SQL client needed).
$host_ = "192.0.2.20"; $sqlPort = 1433
if ($conn -match '(?i)Server\s*=\s*([^;,]+)') {
  $src = $Matches[1].Trim()
  if ($src -match '^(.*),(\d+)$') { $host_ = $Matches[1]; $sqlPort = [int]$Matches[2] }
  else { $host_ = $src }
}
Write-Host "Checking SQL Server ${host_}:${sqlPort} ..."
try {
  $tcp = New-Object Net.Sockets.TcpClient
  $iar = $tcp.BeginConnect($host_, $sqlPort, $null, $null)
  if (-not $iar.AsyncWaitHandle.WaitOne(5000)) { throw "timed out" }
  $tcp.EndConnect($iar); $tcp.Close()
  Write-Host "SQL Server reachable."
} catch {
  Write-Host "ERROR: Cannot reach SQL Server at ${host_}:${sqlPort}: $_"
  Write-Host "Start SQL Server or fix SQLSERVER_CONNECTION_STRING in config/uwatchtube.env."
  exit 1
}

$media = $env:UWATCHTUBE_MEDIA_ROOT
if ([string]::IsNullOrWhiteSpace($media)) { $media = Join-Path $root "data/media" }
try {
  New-Item -ItemType Directory -Force -Path $media | Out-Null
  $probe = Join-Path $media ".writetest"
  Set-Content -Path $probe -Value "ok" -NoNewline
  Remove-Item $probe -Force
  Write-Host "Media root writable: $media"
} catch {
  Write-Host "ERROR: Media root not writable: $media : $_"
  exit 1
}

foreach ($tool in @("yt-dlp", "ffmpeg", "ffprobe")) {
  $found = $false
  foreach ($dir in @((Join-Path $root "tools"), $env:Path -split ';')) {
    if ([string]::IsNullOrWhiteSpace($dir)) { continue }
    $cand = Join-Path $dir ($tool + ".exe")
    if (Test-Path $cand) { Write-Host "$tool : $cand"; $found = $true; break }
    $cand2 = Join-Path $dir $tool
    if (Test-Path $cand2) { Write-Host "$tool : $cand2"; $found = $true; break }
  }
  if (-not $found) {
    try { $v = & $tool --version 2>$null | Select-Object -First 1; Write-Host "$tool : PATH ($v)" }
    catch { Write-Host "$tool : MISSING (run tools/bootstrap-tools.ps1 or drop binaries into ./tools)" }
  }
}

$exe = Join-Path $root "UWatchTube.Api.exe"
if (-not (Test-Path $exe)) { Write-Host "ERROR: $exe not found. This folder is not a published bundle."; exit 1 }

Write-Host ""
Write-Host "uWatchTube starting on port $port"
Write-Host "  Local: http://localhost:$port"
try {
  $ips = Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -ne '127.0.0.1' -and -not $_.IPAddress.StartsWith('169.254.') } | Select-Object -ExpandProperty IPAddress
  foreach ($ip in $ips) { Write-Host "  LAN:   http://${ip}:${port}" }
} catch { }
Write-Host ""
& $exe
