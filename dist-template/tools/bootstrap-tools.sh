#!/bin/sh
# Installs uWatchTube media tools (macOS/Linux). Order used by the app:
# explicit configured path -> ./tools -> system PATH.
set -e
tools=$(dirname "$0")
cd "$(dirname "$tools")"

have() { [ -x "$tools/$1" ] || command -v "$1" >/dev/null 2>&1; }

if ! have yt-dlp; then
  echo "Installing yt-dlp ..."
  if command -v brew >/dev/null 2>&1; then
    brew install yt-dlp
  else
    echo "No Homebrew. Install yt-dlp (https://github.com/yt-dlp/yt-dlp) and copy it into ./tools"
  fi
else
  echo "yt-dlp OK"
fi

if ! have ffmpeg; then
  echo "Installing ffmpeg (includes ffprobe) ..."
  if command -v brew >/dev/null 2>&1; then
    brew install ffmpeg
  else
    echo "No Homebrew. Install ffmpeg and copy ffmpeg + ffprobe into ./tools"
  fi
else
  echo "ffmpeg OK"
fi

yt-dlp --version
ffmpeg -version | head -n 1
ffprobe -version | head -n 1 || true
echo "Tools OK (explicit path -> ./tools -> PATH)."
