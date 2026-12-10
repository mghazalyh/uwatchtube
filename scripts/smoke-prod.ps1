#!/usr/bin/env pwsh
# Production single-origin smoke test: publishes the app, serves the compiled
# React build from ASP.NET Core (no Vite), and runs the prod Playwright suite.
# Uses the dedicated TEST database only. Cleans up all seeded rows afterwards.
param([int]$Port = 18083)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (Test-Path .env) { Get-Content .env | ForEach-Object { if ($_ -match '^\s*([^#=]+)=(.*)$') { [Environment]::SetEnvironmentVariable($Matches[1].Trim(), $Matches[2].Trim(), "Process") } } }

$testConn = $env:TEST_SQLSERVER_CONNECTION_STRING
if ([string]::IsNullOrWhiteSpace($testConn)) { Write-Host "ERROR: TEST_SQLSERVER_CONNECTION_STRING not set."; exit 1 }
if ($testConn -notmatch '(?i)Database\s*=\s*([^;]*test[^;]*)') {
  Write-Host "ERROR: refusing prod smoke: TEST_SQLSERVER_CONNECTION_STRING must target a dedicated test database."
  exit 1
}
Write-Host "Prod smoke against test database."

$work = Join-Path ([IO.Path]::GetTempPath()) ("uwt-prodsmoke-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $work | Out-Null
$app = $null
try {
  Write-Host "Publishing ..."
  Push-Location (Join-Path $root "src/UWatchTube.Web")
  & npm run build | Select-Object -Last 2
  if ($LASTEXITCODE -ne 0) { throw "frontend build failed" }
  Pop-Location
  $wwwroot = Join-Path $root "src/UWatchTube.Api/wwwroot"
  if (Test-Path $wwwroot) { Remove-Item $wwwroot -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
  Copy-Item (Join-Path $root "src/UWatchTube.Web/dist/*") $wwwroot -Recurse -Force
  & dotnet publish (Join-Path $root "src/UWatchTube.Api/UWatchTube.Api.csproj") -c Release -o $work --nologo -v q
  if ($LASTEXITCODE -ne 0) { throw "publish failed" }

  # Seed one channel + one downloaded video with real files (test DB only).
  $chId = [Guid]::NewGuid(); $vidId = [Guid]::NewGuid()
  $ytCh = "UC" + [Guid]::NewGuid().ToString("N").Substring(0, 22)
  $ytVid = "smoke" + [Guid]::NewGuid().ToString("N").Substring(0, 6)
  $mediaDir = Join-Path $work "data/media/$ytCh/$ytVid"
  New-Item -ItemType Directory -Force -Path $mediaDir | Out-Null
  [IO.File]::WriteAllBytes((Join-Path $mediaDir "video.mp4"), (1..4096 | ForEach-Object { [byte]($_ % 256) }))
  [IO.File]::WriteAllBytes((Join-Path $mediaDir "thumbnail.jpg"), [byte[]](0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05))
  $con = New-Object System.Data.SqlClient.SqlConnection($testConn)
  $con.Open()
  try {
    $cmd = $con.CreateCommand()
    $cmd.CommandText = "INSERT INTO Channels (Id, YouTubeChannelId, Name, StorageKey, IsEnabled, MonitorUploads, MonitorLive, IsSubscribed, AddedAtUtc, UpdatedAtUtc) VALUES (@c, @yc, 'Smoke', @yc, 1, 0, 0, 1, SYSUTCDATETIME(), SYSUTCDATETIME())"
    $cmd.Parameters.AddWithValue("@c", $chId) | Out-Null
    $cmd.Parameters.AddWithValue("@yc", $ytCh) | Out-Null
    $cmd.ExecuteNonQuery() | Out-Null
    $cmd2 = $con.CreateCommand()
    $cmd2.CommandText = "INSERT INTO Videos (Id, YouTubeVideoId, ChannelId, Title, VideoType, HasCaptions, IsDownloaded, IsDuplicate, DuplicateState, DownloadState, ProcessingState, ThumbnailState, RelativeVideoPath, RelativeThumbnailPath, CreatedAtUtc, UpdatedAtUtc, DiscoveredAtUtc) VALUES (@v, @yv, @c, 'Smoke video', 1, 0, 1, 0, 1, 'Downloaded', 'Ready', 2, @rv, @rt, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME())"
    $cmd2.Parameters.AddWithValue("@v", $vidId) | Out-Null
    $cmd2.Parameters.AddWithValue("@yv", $ytVid) | Out-Null
    $cmd2.Parameters.AddWithValue("@c", $chId) | Out-Null
    $cmd2.Parameters.AddWithValue("@rv", "$ytCh/$ytVid/video.mp4") | Out-Null
    $cmd2.Parameters.AddWithValue("@rt", "$ytCh/$ytVid/thumbnail.jpg") | Out-Null
    $cmd2.ExecuteNonQuery() | Out-Null
  } finally { $con.Close() }

  Write-Host "Starting published app on :$Port ..."
  $env:SQLSERVER_CONNECTION_STRING = $testConn
  $env:UWatchTube__SqlServerConnectionString = $testConn
  $env:UWatchTube__DatabaseProvider = "SqlServer"
  $env:ASPNETCORE_URLS = "http://localhost:$Port"
  $env:ASPNETCORE_ENVIRONMENT = "Production"
  $exe = Join-Path $work "UWatchTube.Api.exe"
  if (Test-Path $exe) {
    $app = Start-Process -FilePath $exe -WorkingDirectory $work -PassThru -WindowStyle Hidden
  } else {
    # Framework-dependent publish (dotnet SDK required on this machine only).
    $app = Start-Process -FilePath "dotnet" -ArgumentList (Join-Path $work "UWatchTube.Api.dll") -WorkingDirectory $work -PassThru -WindowStyle Hidden
  }
  $deadline = (Get-Date).AddSeconds(90)
  while ((Get-Date) -lt $deadline) {
    try { $h = Invoke-RestMethod "http://localhost:$Port/api/v1/health" -TimeoutSec 5; if ($h.status -eq 'healthy') { break } } catch { Start-Sleep -Seconds 3 }
  }

  Write-Host "Running Playwright prod suite ..."
  $env:E2E_PROD_URL = "http://localhost:$Port"
  Push-Location (Join-Path $root "tests/UWatchTube.E2E")
  & npx playwright test tests/prod.spec.ts --reporter=list
  if ($LASTEXITCODE -ne 0) { throw "Playwright prod suite failed" }
  Pop-Location
  Write-Host "Prod smoke passed"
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
  if (Test-Path $work) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
}
