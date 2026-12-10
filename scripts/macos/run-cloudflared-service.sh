#!/bin/bash
# Cloudflare quick tunnel for uWatchTube (replaces zrok).
# URL is random per start (https://<name>.trycloudflare.com); the current URL
# is written to data/cloudflared-url.txt and the full log on every start.
set -euo pipefail
APP_ROOT="${UWT_APP_ROOT:-$HOME/Applications/uWatchTube}"
export PATH="/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin"
cd "$APP_ROOT"
mkdir -p "$APP_ROOT/data/logs"
while ! curl -fsS http://127.0.0.1:8080/api/v1/health >/dev/null 2>&1; do sleep 5; done
URL_FILE="$APP_ROOT/data/cloudflared-url.txt"
: > "$URL_FILE"
exec /opt/homebrew/bin/cloudflared tunnel --no-autoupdate --url http://127.0.0.1:8080 2>&1 | while IFS= read -r line; do
  echo "$line"
  url=$(echo "$line" | grep -oE "https://[a-z0-9-]+\.trycloudflare\.com" | head -1 || true)
  if [ -n "$url" ]; then echo "$url" > "$URL_FILE"; fi
done
