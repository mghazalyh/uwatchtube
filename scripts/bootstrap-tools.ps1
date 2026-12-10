#!/usr/bin/env pwsh
# Ensures yt-dlp/ffmpeg/ffprobe are available via ./tools or PATH.
# Discovery order used by the app: explicit configured path -> ./tools -> PATH.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$tools = Join-Path $root "tools"
New-Item -ItemType Directory -Force -Path $tools | Out-Null

function Have($name) {
  return (Test-Path (Join-Path $tools "$name.exe")) -or ($null -ne (Get-Command $name -ErrorAction SilentlyContinue))
}

if (-not (Have "yt-dlp")) {
  Write-Host "yt-dlp missing; trying winget ..."
  try { winget install -e --id yt-dlp.yt-dlp --accept-package-agreements --accept-source-agreements }
  catch { Write-Host "Install yt-dlp manually: https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe -> ./tools" }
}
if (-not (Have "ffmpeg")) {
  Write-Host "ffmpeg missing; trying winget ..."
  try { winget install -e --id Gyan.FFmpeg --accept-package-agreements --accept-source-agreements }
  catch { Write-Host "Install ffmpeg manually (https://www.gyan.dev/ffmpeg/builds/): ffmpeg.exe + ffprobe.exe -> ./tools" }
}

Write-Host "yt-dlp: $(yt-dlp --version)"
Write-Host "ffmpeg: $((ffmpeg -version | Select-Object -First 1))"
Write-Host "ffprobe: $((ffprobe -version | Select-Object -First 1))"
Write-Host "Tools OK (explicit path -> ./tools -> PATH)."
