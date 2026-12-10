#!/bin/sh
# Exposes the local uWatchTube backend through zrok (or any similar tunnel).
# Usage: ./scripts/zrok-share.sh [port]
set -e
PORT="${1:-${UWatchTube__HttpPort:-8080}}"

echo "Checking http://localhost:$PORT/api/v1/health ..."
if ! curl -fsS -m 10 "http://localhost:$PORT/api/v1/health" >/dev/null; then
  echo "ERROR: backend not reachable at http://localhost:$PORT. Start uWatchTube first (scripts/dev.sh or ./run.sh)."
  exit 1
fi
echo "Backend healthy."

if ! command -v zrok >/dev/null 2>&1; then
  echo "ERROR: zrok executable not found in PATH. Install from https://zrok.io."
  exit 1
fi

echo "Starting: zrok share public localhost:$PORT"
exec zrok share public "localhost:$PORT"
