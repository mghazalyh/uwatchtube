#!/bin/sh
# Ensures yt-dlp/ffmpeg/ffprobe are available via ./tools or PATH.
set -e
root=$(dirname "$0")/..
cd "$root"
mkdir -p tools

have() { [ -x "tools/$1" ] || command -v "$1" >/dev/null 2>&1; }

if ! have yt-dlp; then
  echo "yt-dlp missing; trying Homebrew ..."
  if command -v brew >/dev/null 2>&1; then brew install yt-dlp;
  else echo "Install yt-dlp manually: https://github.com/yt-dlp/yt-dlp -> ./tools"; fi
fi
if ! have ffmpeg; then
  echo "ffmpeg missing; trying Homebrew ..."
  if command -v brew >/dev/null 2>&1; then brew install ffmpeg;
  else echo "Install ffmpeg manually and copy ffmpeg + ffprobe into ./tools"; fi
fi
if ! have whisper-cli; then
  echo "whisper-cli missing; trying Homebrew (local transcription fallback) ..."
  if command -v brew >/dev/null 2>&1; then brew install whisper.cpp;
  else echo "Install whisper.cpp manually: https://github.com/ggml-org/whisper.cpp -> ./tools"; fi
fi

yt-dlp --version
ffmpeg -version | head -n 1
ffprobe -version | head -n 1 || true
whisper-cli --version 2>/dev/null | head -n 1 || echo "whisper-cli MISSING (local transcription disabled until installed)"
echo "Tools OK (explicit path -> ./tools -> PATH)."
