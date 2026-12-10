#!/bin/bash
# Verified, reversible backend deployment.
#
#   scripts/deploy-backend.sh            # tests + publish + validate + swap + smoke + rollback
#   SKIP_TESTS=1 scripts/deploy-backend.sh
#
# Never publishes over the running deployment: a clean stage is validated
# first, the current release and the database are snapshotted, and the swap is
# rolled back automatically if health or the stream smoke fails.
#
# The database provider comes from $ENV_FILE (UWatchTube__DatabaseProvider):
#   Sqlite     - local file at $APP/data/uwatchtube.db (production since the
#                SQL Server host was decommissioned on 2026-12-10)
#   SqlServer  - remote SQL Server; the staged SqlClient is validated and a
#                --db-selftest must pass before the running service is touched.
set -euo pipefail

REPO="${UWT_REPO:-$HOME/uwatchtube/uwatchtube}"
APP="${UWT_APP_ROOT:-$HOME/Applications/uWatchTube}"
REL="$HOME/Applications/uWatchTube-releases"
ENV_FILE="${APP}/config/uwatchtube.env"
DB_FILE="${APP}/data/uwatchtube.db"
LOCK="/tmp/uwatchtube-deploy.lock"
UID_ZALI=$(id -u zali)
LABEL="com.uwatchtube.server"
PLIST="$HOME/Library/LaunchAgents/${LABEL}.plist"
TS=$(date -u +%Y%m%dT%H%M%SZ)
STAGE=$(mktemp -d "/tmp/uwatchtube-deploy.XXXXXX")
BACKUP="${REL}/previous-${TS}"
HEALTH="http://127.0.0.1:8080/api/v1/health"

cleanup() { rm -rf "$STAGE"; rmdir "$LOCK" 2>/dev/null || true; }
if ! mkdir "$LOCK" 2>/dev/null; then
  echo "deploy already running ($LOCK)" >&2
  exit 1
fi
trap cleanup EXIT

svc_bootout() { launchctl bootout "gui/${UID_ZALI}/${LABEL}" 2>/dev/null || true; }
wait_gone() {
  for _ in $(seq 1 20); do
    if ! pgrep -f "$APP/UWatchTube.Api" >/dev/null 2>&1; then return 0; fi
    sleep 1
  done
  return 1
}
svc_start() {
  # bootout is asynchronous; retry bootstrap instead of hiding errors.
  local out
  for i in 1 2 3 4 5; do
    out=$(launchctl bootstrap "gui/${UID_ZALI}" "$PLIST" 2>&1) && return 0
    echo "bootstrap attempt $i: $out" >&2
    launchctl kickstart -k "gui/${UID_ZALI}/${LABEL}" >/dev/null 2>&1 && sleep 1
    sleep 2
  done
  return 1
}

wait_health() {
  for _ in $(seq 1 40); do
    # DB connectivity checks can be slow while migrations/workers warm up.
    if curl -fsS -m 15 "$HEALTH" >/dev/null 2>&1; then return 0; fi
    sleep 3
  done
  return 1
}

load_env() {
  while IFS= read -r line || [ -n "$line" ]; do
    case "$line" in ''|'#'*) continue ;; esac
    key=${line%%=*}; value=${line#*=}; value=${value%$'\r'}
    export "$key=$value"
  done < "$ENV_FILE"
}

echo "== preflight =="
cd "$REPO"
git -C "$REPO" rev-parse --short HEAD 2>/dev/null | sed 's/^/commit: /' || true
test -f "$ENV_FILE" || { echo "missing $ENV_FILE" >&2; exit 1; }
load_env
PROVIDER="${UWatchTube__DatabaseProvider:-SqlServer}"
echo "database provider: $PROVIDER"
case "$PROVIDER" in
  Sqlite)    [ -f "$DB_FILE" ] || echo "warning: $DB_FILE does not exist yet (will be created by migrations)" ;;
  SqlServer) : ;;
  *)         echo "unknown UWatchTube__DatabaseProvider '$PROVIDER'" >&2; exit 1 ;;
esac
dotnet --version

if [ "${SKIP_TESTS:-0}" != "1" ]; then
  echo "== tests =="
  dotnet test tests/UWatchTube.ApiTests/UWatchTube.ApiTests.csproj --no-restore | tail -3
fi

echo "== clean publish -> $STAGE =="
dotnet publish src/UWatchTube.Api/UWatchTube.Api.csproj -c Release -r osx-arm64 --self-contained -o "$STAGE" >/tmp/uwatchtube-publish.log 2>&1

if [ "$PROVIDER" = "SqlServer" ]; then
  echo "== artifact validation (SqlServer) =="
  SQLC="$STAGE/Microsoft.Data.SqlClient.dll"
  [ -f "$SQLC" ] || { echo "SqlClient missing from publish" >&2; exit 1; }
  sz=$(stat -f %z "$SQLC")
  if [ "$sz" -lt 1500000 ]; then
    echo "SqlClient looks like the platform stub (${sz} bytes); aborting" >&2
    exit 1
  fi
  echo "SqlClient bytes: $sz"
  NUGC="$HOME/.nuget/packages/microsoft.data.sqlclient/6.1.1/runtimes/unix/lib/net9.0/Microsoft.Data.SqlClient.dll"
  if [ -f "$NUGC" ] && ! cmp -s "$SQLC" "$NUGC"; then
    echo "published SqlClient differs from verified unix assembly" >&2
    exit 1
  fi
  echo "== staged DB integration test (proves SqlClient loads) =="
  export UWatchTube__HttpPort=8099
  if ! "$STAGE/UWatchTube.Api" --db-selftest; then
    echo "staged DB selftest failed; not touching the running service" >&2
    exit 1
  fi
else
  echo "== staged DB test (sqlite) =="
  # No remote dependency to prove; migrations apply on start and health is the
  # real gate. Never run a second process against the live SQLite file.
  echo "sqlite provider: staged run skipped (health gate below)"
fi

echo "== backup current release + database =="
mkdir -p "$REL"
rsync -a --exclude=data/ --exclude=config/ --exclude=dist-ios/ "$APP/" "$BACKUP/"
if [ "$PROVIDER" = "Sqlite" ] && [ -f "$DB_FILE" ]; then
  mkdir -p "$BACKUP/db"
  sqlite3 "$DB_FILE" ".backup '$BACKUP/db/uwatchtube.db'" && echo "db snapshot: $BACKUP/db/uwatchtube.db"
fi
chown -R zali:staff "$REL" "$BACKUP" 2>/dev/null || true
echo "backup: $BACKUP"

rollback() {
  echo "!! rolling back to $BACKUP" >&2
  svc_bootout
  wait_gone || true
  sleep 3
  rsync -a --delete --exclude=data/ --exclude=config/ --exclude=dist-ios/ "$BACKUP/" "$APP/"
  chown -R zali:staff "$APP" 2>/dev/null || true
  chmod 755 "$APP" "$APP/UWatchTube.Api" 2>/dev/null || true
  svc_start || true
  if wait_health; then
    echo "rollback healthy" >&2
  else
    echo "ROLLBACK ALSO UNHEALTHY — manual intervention required" >&2
  fi
}

echo "== switch =="
svc_bootout
wait_gone || { echo "old process did not exit" >&2; rollback; exit 1; }
sleep 3
rsync -a --delete --exclude=data/ --exclude=config/ --exclude=dist-ios/ "$STAGE/" "$APP/"
# rsync preserves the staging root's mode; the launchd user must be able to
# traverse and exec the release (this was the silent EX_CONFIG failure).
chown -R zali:staff "$APP" 2>/dev/null || true
chmod 755 "$APP" "$APP/UWatchTube.Api" 2>/dev/null || true
if ! svc_start; then
  echo "launchctl bootstrap failed" >&2
  launchctl print "gui/${UID_ZALI}/${LABEL}" 2>&1 | head -20 >&2 || true
  tail -20 "$APP/data/logs/launchd-server.err.log" >&2 || true
  rollback
  exit 1
fi

if ! wait_health; then
  echo "health check failed after switch" >&2
  launchctl print "gui/${UID_ZALI}/${LABEL}" 2>&1 | head -25 >&2 || true
  pgrep -fl "UWatchTube.Api" >&2 || true
  tail -30 "$APP/data/logs/uwatchtube-$(date +%Y%m%d).log" >&2 || true
  if [ "${KEEP_FAILED:-0}" = "1" ]; then
    echo "KEEP_FAILED=1: leaving new release in place for diagnosis" >&2
    exit 1
  fi
  rollback
  exit 1
fi
echo "health: OK"

echo "== smoke: diagnostics =="
diag=$(curl -fsS -m 20 http://127.0.0.1:8080/api/v1/diagnostics)
state=$(printf '%s' "$diag" | python3 -c 'import json,sys;print(json.load(sys.stdin).get("storageState","?"))')
echo "storageState=$state"

echo "== smoke: authenticated HTTP Range =="
vid=""
if [ "$PROVIDER" = "Sqlite" ] && [ -f "$DB_FILE" ]; then
  vid=$(sqlite3 "$DB_FILE" "SELECT Id FROM Videos WHERE IsDownloaded=1 AND RelativeVideoPath IS NOT NULL ORDER BY DownloadedAtUtc DESC LIMIT 1;" 2>/dev/null || true)
fi
if [ -n "$vid" ]; then
  code=$(curl -s -o /tmp/uwt-range.bin -w '%{http_code}' -r 0-1 "http://127.0.0.1:8080/api/v1/videos/${vid}/stream")
  bytes=$(stat -f %z /tmp/uwt-range.bin 2>/dev/null || echo 0)
  echo "range status=$code bytes=$bytes"
  if [ "$code" = "206" ] && [ "$bytes" = "2" ]; then
    echo "synthetic stream: OK"
  elif [ "$code" = "503" ] && [ "$state" != "Healthy" ]; then
    echo "synthetic stream: storage unavailable (deploy accepted; streaming gated)"
  else
    echo "synthetic stream FAILED" >&2
    rollback
    exit 1
  fi
else
  echo "no downloaded fixture; stream smoke skipped"
fi

echo "== success: release ${TS} =="
