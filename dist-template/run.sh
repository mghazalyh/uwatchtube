#!/bin/sh
# uWatchTube launcher (macOS/Linux). No Node.js or .NET SDK required (self-contained bundle).
# Configuration: config/uwatchtube.env (KEY=VALUE). SQL Server stays on the LAN.
set -e
root=$(dirname "$0")
cd "$root"
root=$(pwd)

load_env() {
  if [ -f "$1" ]; then
    set -a
    # shellcheck disable=SC1090
    . "$1"
    set +a
  fi
}

load_env "$root/config/uwatchtube.env"
load_env "$root/.env"

port="${UWatchTube__HttpPort:-8080}"
if [ -z "$ASPNETCORE_URLS" ]; then
  export ASPNETCORE_URLS="http://0.0.0.0:$port"
fi

conn="${SQLSERVER_CONNECTION_STRING:-$UWatchTube__SqlServerConnectionString}"
if [ -z "$conn" ]; then
  echo "ERROR: No SQL Server connection string configured."
  echo "Set SQLSERVER_CONNECTION_STRING in config/uwatchtube.env (see config/uwatchtube.env.example)."
  echo "uWatchTube will not start against a different database."
  exit 1
fi

# Reachability check by parsing Data Source host/port (no SQL client needed).
hostport=$(printf '%s' "$conn" | sed -n 's/.*[Ss]erver *= *\([^;,]*\).*/\1/p' | tr -d ' ')
host=$(printf '%s' "$hostport" | cut -d, -f1)
sqlport=$(printf '%s' "$hostport" | cut -s -d, -f2)
if [ -z "$host" ]; then host="192.0.2.20"; fi
if [ -z "$sqlport" ]; then sqlport="1433"; fi
echo "Checking SQL Server $host:$sqlport ..."
if (exec 3<>/dev/tcp/"$host"/"$sqlport") 2>/dev/null; then
  exec 3>&- 3<&-
  echo "SQL Server reachable."
else
  echo "ERROR: Cannot reach SQL Server at $host:$sqlport."
  echo "Start SQL Server or fix SQLSERVER_CONNECTION_STRING in config/uwatchtube.env."
  exit 1
fi

media="${UWATCHTUBE_MEDIA_ROOT:-$root/data/media}"
mkdir -p "$media"
if ! touch "$media/.writetest" 2>/dev/null || ! rm -f "$media/.writetest"; then
  echo "ERROR: Media root not writable: $media"
  exit 1
fi
echo "Media root writable: $media"

for tool in yt-dlp ffmpeg ffprobe; do
  if [ -x "$root/tools/$tool" ]; then
    echo "$tool : $root/tools/$tool"
  elif command -v "$tool" >/dev/null 2>&1; then
    echo "$tool : PATH ($("$tool" --version 2>/dev/null | head -n 1))"
  else
    echo "$tool : MISSING (run tools/bootstrap-tools.sh or drop binaries into ./tools)"
  fi
done

exe="$root/UWatchTube.Api"
if [ ! -x "$exe" ]; then
  echo "ERROR: $exe not found or not executable. This folder is not a published bundle."
  exit 1
fi

echo ""
echo "uWatchTube starting on port $port"
echo "  Local: http://localhost:$port"
for ip in $(hostname -I 2>/dev/null || ifconfig 2>/dev/null | grep -Eo 'inet (addr:)?([0-9]+\.){3}[0-9]+' | grep -Eo '([0-9]+\.){3}[0-9]+' | grep -v '^127\.'); do
  case "$ip" in 127.*|169.254.*) ;; *) echo "  LAN:   http://$ip:$port";; esac
done
echo ""
exec "$exe"
