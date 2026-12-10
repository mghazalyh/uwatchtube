#!/bin/bash
set -euo pipefail
APP_ROOT="${UWT_APP_ROOT:-$HOME/Applications/uWatchTube}"
export HOME="${HOME:-/Users/$(id -un)}"
export PATH="/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin"
export ASPNETCORE_URLS="http://0.0.0.0:8080"
cd "$APP_ROOT"
if [ -f "$APP_ROOT/config/uwatchtube.env" ]; then
  while IFS= read -r line || [ -n "$line" ]; do
    case "$line" in ''|'#'*) continue ;; esac
    key=${line%%=*}; value=${line#*=}; value=${value%$'\r'}
    export "$key=$value"
  done < "$APP_ROOT/config/uwatchtube.env"
fi
mkdir -p "$APP_ROOT/data/temp" "$APP_ROOT/data/logs"
# SQL Server is a hard dependency (production is SQL Server only; never fall
# back to SQLite). Wait for 1433 with bounded logging so a cold boot or a
# briefly-unavailable SQL host does not crash-loop the daemon. A local SQLite
# database has no network dependency, so skip the wait entirely.
if [ "${UWatchTube__DatabaseProvider:-SqlServer}" = "SqlServer" ]; then
wait=0
SQL_HOST="${UWT_SQL_HOST:-127.0.0.1}"
while ! nc -z -G 3 "$SQL_HOST" 1433 >/dev/null 2>&1; do
  wait=$((wait + 5))
  if [ $((wait % 60)) -eq 5 ] || [ "$wait" -le 5 ]; then
    echo "$(date -u +%FT%TZ) waiting for SQL Server ${SQL_HOST}:1433 (${wait}s)" >> "$APP_ROOT/data/logs/launchd-server.out.log"
  fi
  sleep 5
done
fi
# Self-contained osx-arm64 publish: the native apphost carries its own runtime.
test -x "$APP_ROOT/UWatchTube.Api"
exec "$APP_ROOT/UWatchTube.Api"
