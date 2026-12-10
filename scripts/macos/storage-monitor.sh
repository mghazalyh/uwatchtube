#!/bin/bash
# uWatchTube independent storage monitor.
#
# Runs every 60s from launchd. Detects backend/storage/mount-supervisor
# failures without relying on the application UI, alerts (deduplicated),
# auto-resolves, and sends a daily digest at 08:00 local time.
set -uo pipefail

APP_ROOT="$HOME/Applications/uWatchTube"
CONF="${ALERTS_CONFIG:-${APP_ROOT}/config/alerts.env}"
[ -f "$CONF" ] && . "$CONF"
ALERT_AFTER_SECONDS="${ALERT_AFTER_SECONDS:-240}"
DIAG_URL="${DIAG_URL:-http://127.0.0.1:8080/api/v1/diagnostics}"
HEALTH_URL="${HEALTH_URL:-http://127.0.0.1:8080/api/v1/health}"
PUBLIC_URL="${PUBLIC_URL:-$(tr -d "[:space:]" < "${APP_ROOT}/data/zrok-url.txt" 2>/dev/null)}"
[ -n "$PUBLIC_URL" ] && PUBLIC_URL="${PUBLIC_URL}/api/v1/health"
STATE="${APP_ROOT}/data/alerts"
DATA="${APP_ROOT}/data/state"
ALERT="$HOME/uwatchtube/uwatchtube/scripts/macos/alert.sh"
LOG="${STATE}/monitor.log"
ALERT_LOG="${STATE}/alerts.log"
mkdir -p "$STATE" "$DATA"

LOCK="/tmp/uwatchtube-storage-monitor.lock"
if ! mkdir "$LOCK" 2>/dev/null; then exit 0; fi
trap 'rmdir "$LOCK" 2>/dev/null' EXIT

now=$(date +%s)
echo "$now" > "${DATA}/storage-monitor.heartbeat"
log() { echo "$(date -u +%FT%TZ) $*" >> "$LOG"; }

# --- pending/alert helpers -------------------------------------------------
pending_file() { echo "${STATE}/pending.$1"; }
first_seen() { cat "$(pending_file "$1")" 2>/dev/null || echo "$now"; }

cond_up() { # key severity title message
  local key="$1" sev="$2" title="$3" msg="$4" pf
  pf=$(pending_file "$key")
  [ -f "$pf" ] || echo "$now" > "$pf"
  local since; since=$(cat "$pf")
  if [ $((now - since)) -ge "$ALERT_AFTER_SECONDS" ]; then
    bash "$ALERT" "$sev" "$key" "$title" "$msg"
  fi
}
cond_down() { # key title message -> resolve only if an incident was active
  local key="$1" title="$2" msg="$3"
  rm -f "$(pending_file "$key")" 2>/dev/null || true
  if compgen -G "${STATE}/active.${key}.*" >/dev/null 2>&1; then
    bash "$ALERT" RESOLVED "$key" "$title" "$msg"
  fi
}

# --- backend availability --------------------------------------------------
backend=0
if curl -fsS -m 10 "$HEALTH_URL" >/dev/null 2>&1; then backend=1; fi
if [ "$backend" = "0" ]; then
  cond_up backend CRITICAL "Backend down" "uWatchTube API is not responding on :8080"
else
  cond_down backend "Backend up" "API responding again"
fi

# --- diagnostics snapshot --------------------------------------------------
snap="${DATA}/diagnostics.snapshot"
if [ "$backend" = "1" ] && curl -fsS -m 20 "$DIAG_URL" -o "$snap" 2>/dev/null; then
  eval "$(python3 $HOME/uwatchtube/uwatchtube/scripts/macos/_diag_snapshot.py "$snap")"

  if [ "$st" != "Healthy" ]; then
    if [ "$smb" = "1" ] && [ "$nasmount" = "0" ]; then
      cond_up storage CRITICAL "NAS online but share not mounted" "state=$st reason=$reason SMB=reachable mount=missing; supervisor should remount"
    else
      cond_up storage CRITICAL "Storage unavailable" "state=$st reason=$reason mount_ok=$mount_ok smb=$smb"
    fi
  else
    cond_down storage "Storage healthy" "state=Healthy available=$avail/$downloaded free=$free"
  fi

  if [ "$paused" -gt 0 ]; then
    cond_up paused CRITICAL "Storage jobs parked" "$paused job(s) waiting for storage"
  else
    cond_down paused "Storage jobs resumed" "no parked storage jobs"
  fi

  if [ "$st" = "Healthy" ] && [ "$missing" -gt 0 ]; then
    cond_up integrity WARNING "Media missing after recovery" "$missing file(s) not present on verified NAS"
  else
    cond_down integrity "Media integrity normal" "0 missing on verified NAS"
  fi
  if [ "$stray" -gt 0 ]; then
    cond_up stray WARNING "Local stray media detected" "$stray file(s) on the boot disk/quarantine"
  else
    cond_down stray "No stray media" "boot-disk media clean"
  fi
else
  log "diagnostics fetch failed"
fi

# --- mount supervisor lifecycle + heartbeat --------------------------------
if [ "$(launchctl print gui/$(id -u zali)/com.uwatchtube.nas-mount 2>/dev/null | grep -c 'state = running')" = "1" ]; then
  cond_down supervisor "Mount supervisor running" "launchd job is running"
else
  cond_up supervisor CRITICAL "Mount supervisor missing" "launchd job com.uwatchtube.nas-mount is not running"
fi
HB="${DATA}/mount-supervisor.heartbeat"
hb_ts="$(cat "$HB" 2>/dev/null || true)"
[[ "$hb_ts" =~ ^[0-9]{1,12}$ ]] || hb_ts=0
if [ -f "$HB" ] && [ "$hb_ts" -gt 0 ] && [ $((now - hb_ts)) -lt 180 ]; then
  cond_down supervisor_heartbeat "Mount supervisor progressing" "heartbeat fresh"
else
  cond_up supervisor_heartbeat CRITICAL "Mount supervisor stalled" "no mount-supervisor heartbeat in >180s"
fi

# --- public tunnel (best effort, every ~5 min) -----------------------------
public_check_ts="$(cat "${DATA}/last-public-check" 2>/dev/null || true)"
[[ "$public_check_ts" =~ ^[0-9]{1,12}$ ]] || public_check_ts=0
if [ $((now - public_check_ts)) -ge 300 ]; then
  echo "$now" > "${DATA}/last-public-check"
  if curl -fsS -m 15 "$PUBLIC_URL" >/dev/null 2>&1; then echo ok > "${DATA}/public.ok"; else echo fail > "${DATA}/public.ok"; fi
fi
if [ "$(cat "${DATA}/public.ok" 2>/dev/null || echo ok)" = "fail" ]; then
  cond_up public CRITICAL "Public tunnel unhealthy" "zrok public endpoint is not serving"
else
  cond_down public "Public tunnel healthy" "zrok endpoint serving"
fi

# --- daily digest at 08:00 local -------------------------------------------
today=$(date +%Y%m%d)
if [ "$(date +%H)" = "08" ] && [ ! -f "${STATE}/digest.${today}" ]; then
  touch "${STATE}/digest.${today}"
  dfree=$(df -h / | awk 'NR==2{print $4}')
  msg="state=${st:-?} available=${avail:-?}/${downloaded:-?} missing=${missing:-?} paused=${paused:-?} freeNAS=${free:-?} bootFree=${dfree} lastMount=${lastmount:-?} supervisor=$(launchctl print gui/$(id -u zali)/com.uwatchtube.nas-mount >/dev/null 2>&1 && echo running || echo missing) public=$(cat ${DATA}/public.ok 2>/dev/null || echo ?) incidents24h=$(grep -c "$(date -u +%Y-%m-%d)" "$ALERT_LOG" 2>/dev/null || echo 0)"
  bash "$ALERT" INFO "digest-${today}" "uWatchTube daily digest" "$msg"
fi

log "checked st=${st:-?} backend=$backend paused=${paused:-?} missing=${missing:-?}"
