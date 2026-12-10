#!/usr/bin/env pwsh
# Installs uWatchTube media tools into ./tools (next to this script's parent).
# Order used by the app: explicit configured path -> ./tools -> system PATH.
$ErrorActionPreference = "Stop"
$tools = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($PSScriptRoot)) { $tools = Join-Path (Get-Location).Path "tools" }
Set-Location (Split-Path -Parent $tools)
New-Item -ItemType Directory -Force -Path $tools | Out-Null

function Have($name) {
  return (Test-Path (Join-Path $tools "$name.exe")) -or (Test-Path (Join-Path $tools $name)) -or ($null -ne (Get-Command $name -ErrorAction SilentlyContinue))
}

if (-not (Have "yt-dlp")) {
  Write-Host "Installing yt-dlp ..."
  try {
    winget install -e --id yt-dlp.yt-dlp --accept-package-agreements --accept-source-agreements
  } catch {
    Write-Host "winget failed ($_). Download https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe into ./tools"
  }
} else { Write-Host "yt-dlp OK" }

if (-not (Have "ffmpeg")) {
  Write-Host "Installing ffmpeg ..."
  try {
    winget install -e --id Gyan.FFmpeg --accept-package-agreements --accept-source-agreements
  } catch {
    Write-Host "winget failed. Install ffmpeg (https://www.gyan.dev/ffmpeg/builds/) and copy ffmpeg.exe + ffprobe.exe into ./tools"
  }
} else { Write-Host "ffmpeg OK" }

Write-Host "yt-dlp: $(yt-dlp --version)"
Write-Host "ffmpeg: $((ffmpeg -version | Select-Object -First 1))"
Write-Host "ffprobe: $((ffprobe -version | Select-Object -First 1))"
Write-Host "Tools OK (explicit path -> ./tools -> PATH)."
