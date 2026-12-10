#!/bin/bash
# zrok reserved share for uWatchTube: stable URL across reboots.
# Uses the v1 reserved flow (share token == name, frontend stays bound).
set -euo pipefail
APP_ROOT="${UWT_APP_ROOT:-$HOME/Applications/uWatchTube}"
export PATH="/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin"
cd "$APP_ROOT"
mkdir -p "$APP_ROOT/data/logs"
while ! curl -fsS http://127.0.0.1:8080/api/v1/health >/dev/null 2>&1; do sleep 5; done
SHARE=$(tr -d "[:space:]" < "$APP_ROOT/config/zrok-share" 2>/dev/null || true)
SHARE="${SHARE:-uwatchtube}"
echo "https://${SHARE}.share.zrok.io" > "$APP_ROOT/data/zrok-url.txt"
exec "${ZROK_BIN:-$HOME/bin/zrok-old}" share reserved "$SHARE" --headless --override-endpoint http://127.0.0.1:8080
