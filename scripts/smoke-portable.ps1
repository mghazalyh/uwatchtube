#!/usr/bin/env pwsh
# Portability smoke test: proves a copied bundle + copied media resolve
# correctly from a different filesystem path with zero absolute paths.
# Uses the dedicated TEST database only.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (Test-Path .env) { Get-Content .env | ForEach-Object { if ($_ -match '^\s*([^#=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1].Trim(), $Matches[2].Trim(), "Process") } } }

$testConn = $env:TEST_SQLSERVER_CONNECTION_STRING
if ([string]::IsNullOrWhiteSpace($testConn)) { Write-Host "ERROR: TEST_SQLSERVER_CONNECTION_STRING not set."; exit 1 }
if ($testConn -notmatch '(?i)Database\s*=\s*([^;]*test[^;]*)') {
  Write-Host "ERROR: refusing: TEST_SQLSERVER_CONNECTION_STRING must target a dedicated test database."
  exit 1
}

$bundle = Join-Path $root "dist/uwatchtube-win-x64"
if (-not (Test-Path (Join-Path $bundle "UWatchTube.Api.exe"))) {
  Write-Host "ERROR: bundle missing at $bundle. Run scripts/publish.ps1 -All first."
  exit 1
}

$chId = [Guid]::NewGuid(); $vidId = [Guid]::NewGuid()
$ytCh = "UC" + [Guid]::NewGuid().ToString("N").Substring(0, 22)
$ytVid = "port" + [Guid]::NewGuid().ToString("N").Substring(0, 6)
$port1 = Join-Path ([IO.Path]::GetTempPath()) ("uwt-port1-" + [Guid]::NewGuid().ToString("N"))
$port2 = Join-Path ([IO.Path]::GetTempPath()) ("uwt-port2-" + [Guid]::NewGuid().ToString("N"))
$app = $null
try {
  Copy-Item $bundle $port1 -Recurse -Force
  Copy-Item (Join-Path $bundle "config/uwatchtube.env.example") (Join-Path $port1 "config/uwatchtube.env") -Force
  $mediaDir = Join-Path $port1 "data/media/$ytCh/$ytVid"
  New-Item -ItemType Directory -Force -Path $mediaDir | Out-Null
  [IO.File]::WriteAllBytes((Join-Path $mediaDir "video.mp4"), (1..8192 | ForEach-Object { [byte]($_ % 256) }))
  [IO.File]::WriteAllBytes((Join-Path $mediaDir "thumbnail.jpg"), [byte[]](0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05))
  $con = New-Object System.Data.SqlClient.SqlConnection($testConn)
  $con.Open()
  try {
    $cmd = $con.CreateCommand()
    $cmd.CommandText = "INSERT INTO Channels (Id, YouTubeChannelId, Name, StorageKey, IsEnabled, MonitorUploads, MonitorLive, IsSubscribed, AddedAtUtc, UpdatedAtUtc) VALUES (@c, @yc, 'Portable', @yc, 1, 0, 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME())"
    $cmd.Parameters.AddWithValue("@c", $chId) | Out-Null
    $cmd.Parameters.AddWithValue("@yc", $ytCh) | Out-Null
    $cmd.ExecuteNonQuery() | Out-Null
    $cmd2 = $con.CreateCommand()
    $cmd2.CommandText = "INSERT INTO Videos (Id, YouTubeVideoId, ChannelId, Title, VideoType, HasCaptions, IsDownloaded, IsDuplicate, DuplicateState, DownloadState, ProcessingState, ThumbnailState, RelativeVideoPath, RelativeThumbnailPath, CreatedAtUtc, UpdatedAtUtc, DiscoveredAtUtc) VALUES (@v, @yv, @c, 'Portable video', 1, 0, 1, 0, 1, 'Downloaded', 'Ready', 2, @rv, @rt, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME())"
    $cmd2.Parameters.AddWithValue("@v", $vidId) | Out-Null
    $cmd2.Parameters.AddWithValue("@yv", $ytVid) | Out-Null
    $cmd2.Parameters.AddWithValue("@c", $chId) | Out-Null
    $cmd2.Parameters.AddWithValue("@rv", "$ytCh/$ytVid/video.mp4") | Out-Null
    $cmd2.Parameters.AddWithValue("@rt", "$ytCh/$ytVid/thumbnail.jpg") | Out-Null
    $cmd2.ExecuteNonQuery() | Out-Null
  } finally { $con.Close() }

  function Start-Bundle($dir, $port) {
    $cfg = Join-Path $dir "config/uwatchtube.env"
    (Get-Content $cfg) -replace '^SQLSERVER_CONNECTION_STRING=.*$', "SQLSERVER_CONNECTION_STRING=$testConn" | Set-Content $cfg
    (Get-Content $cfg) -replace '^UWatchTube__HttpPort=.*$', "UWatchTube__HttpPort=$port" | Set-Content $cfg
    # The executable reads process environment (same mechanism as run.ps1).
    # Clear any inherited ASPNETCORE_URLS so UWatchTube__HttpPort drives binding.
    Remove-Item Env:\ASPNETCORE_URLS -ErrorAction SilentlyContinue
    $env:SQLSERVER_CONNECTION_STRING = $testConn
    $env:UWatchTube__SqlServerConnectionString = $testConn
    $env:UWatchTube__DatabaseProvider = "SqlServer"
    $env:UWatchTube__HttpPort = "$port"
    return (Start-Process -FilePath (Join-Path $dir "UWatchTube.Api.exe") -WorkingDirectory $dir -PassThru -WindowStyle Hidden)
  }
  function Check-Origin($port) {
    $h = Invoke-RestMethod "http://localhost:$port/api/v1/health" -TimeoutSec 10
    if ($h.status -ne 'healthy') { throw "unhealthy" }
    $t = Invoke-WebRequest "http://localhost:$port/api/v1/videos/$vidId/thumbnail" -UseBasicParsing
    if ($t.StatusCode -ne 200) { throw "thumbnail $($t.StatusCode)" }
    $req = [Net.HttpWebRequest]::Create("http://localhost:$port/api/v1/videos/$vidId/stream")
    $req.AddRange(0, 1023)
    $resp = $req.GetResponse()
    if ([int]$resp.StatusCode -ne 206) { throw "range $([int]$resp.StatusCode)" }
    $resp.Close()
    Write-Host "Origin :$port OK (health + thumbnail + range 206)"
  }

  Write-Host "Starting copied bundle at $port1 ..."
  $app = Start-Bundle $port1 18084
  $deadline = (Get-Date).AddSeconds(90)
  while ((Get-Date) -lt $deadline) {
    try { $h = Invoke-RestMethod "http://localhost:18084/api/v1/health" -TimeoutSec 5; if ($h.status -eq 'healthy') { break } } catch { Start-Sleep -Seconds 3 }
  }
  Check-Origin 18084
  Stop-Process -Id $app.Id -Force; $app = $null

  Write-Host "Moving entire folder to a different path ..."
  Move-Item $port1 $port2 -Force
  $app = Start-Bundle $port2 18084
  $deadline = (Get-Date).AddSeconds(90)
  while ((Get-Date) -lt $deadline) {
    try { $h = Invoke-RestMethod "http://localhost:18084/api/v1/health" -TimeoutSec 5; if ($h.status -eq 'healthy') { break } } catch { Start-Sleep -Seconds 3 }
  }
  Check-Origin 18084
  Write-Host "Portability smoke passed"
}
finally {
  if ($app -ne $null -and -not $app.HasExited) { Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue }
  try {
    $con = New-Object System.Data.SqlClient.SqlConnection($testConn)
    $con.Open()
    $cmd = $con.CreateCommand()
    $cmd.CommandText = "DELETE FROM Videos WHERE Id = @v; DELETE FROM Channels WHERE Id = @c"
    $cmd.Parameters.AddWithValue("@v", $vidId) | Out-Null
    $cmd.Parameters.AddWithValue("@c", $chId) | Out-Null
    $cmd.ExecuteNonQuery() | Out-Null
    $con.Close()
  } catch { Write-Host "WARNING: seed cleanup failed: $_" }
  foreach ($d in @($port1, $port2)) { if (Test-Path $d) { Remove-Item $d -Recurse -Force -ErrorAction SilentlyContinue } }
}
