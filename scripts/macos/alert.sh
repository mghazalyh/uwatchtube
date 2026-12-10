#!/bin/bash
# uWatchTube alert transport.
#
# Usage: alert.sh <INFO|WARNING|CRITICAL|RESOLVED> <incident-key> <title> <message>
#
# - Deduplicates: one active incident per key+severity until RESOLVED.
# - Retries failed deliveries through a bounded outbox.
# - Never prints or logs credentials.
set -uo pipefail

APP_ROOT="$HOME/Applications/uWatchTube"
CONF="${ALERTS_CONFIG:-${APP_ROOT}/config/alerts.env}"
STATE="${APP_ROOT}/data/alerts"
OUTBOX="${STATE}/outbox.jsonl"
LOG="${STATE}/alerts.log"
mkdir -p "$STATE"
[ -f "$CONF" ] && . "$CONF"
ALERT_ENABLED="${ALERT_ENABLED:-1}"
LOCAL_NOTIFY="${LOCAL_NOTIFY:-1}"
NTFY_URL="${NTFY_URL:-}"
NTFY_TOPIC="${NTFY_TOPIC:-}"
WEBHOOK_URL="${WEBHOOK_URL:-}"

sev="${1:-INFO}"; key="${2:-unknown}"; title="${3:-uWatchTube}"; msg="${4:-}"
ts="$(date -u +%FT%TZ)"
safe_key="$(printf '%s' "$key" | tr -c 'A-Za-z0-9._-' '_' | cut -c1-80)"
state_file="${STATE}/active.${safe_key}.${sev}"

log_line() { printf '%s sev=%s key=%s %s\n' "$ts" "$sev" "$key" "$1" >> "$LOG"; }

if [ "$ALERT_ENABLED" != "1" ] && [ "$sev" != "INFO" ]; then
  log_line "suppressed (ALERT_ENABLED=0)"
  exit 0
fi

if [ "$sev" = "RESOLVED" ]; then
  # Only emit a resolved message when an incident was actually active.
  if ! compgen -G "${STATE}/active.${safe_key}.*" >/dev/null 2>&1; then
    exit 0
  fi
  rm -f "${STATE}"/active."${safe_key}".* 2>/dev/null || true
else
  # INFO (digest/test) is not an incident: never create an active marker.
  if [ "$sev" = "INFO" ]; then
    :
  elif [ -f "$state_file" ]; then
    log_line "deduplicated (already active)"
    exit 0
  else
    date -u +%FT%TZ > "$state_file"
  fi
fi

body="${title}: ${msg}"

deliver() {
  local ok=0
  if [ -n "$NTFY_TOPIC" ] && [ -n "$NTFY_URL" ]; then
    local prio="default"; [ "$sev" = "CRITICAL" ] && prio="high"; [ "$sev" = "RESOLVED" ] && prio="low"
    local http
    http=$(curl -sS -m 10 -o /dev/null -w '%{http_code}' \
      -H "Title: ${title}" \
      -H "Priority: ${prio}" \
      -H "Tags: rotating_light" \
      -d "$body" \
      "${NTFY_URL%/}/${NTFY_TOPIC}" 2>/dev/null || echo 000)
    case "$http" in 2*) ok=1 ;; esac
    log_line "ntfy http=${http}"
  fi
  if [ -n "$WEBHOOK_URL" ]; then
    local payload http
    payload=$(python3 - "$sev" "$key" "$title" "$msg" <<'PY'
import json,sys
print(json.dumps({"severity":sys.argv[1],"incident":sys.argv[2],"title":sys.argv[3],"message":sys.argv[4]}))
PY
)
    http=$(curl -sS -m 10 -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' -d "$payload" "$WEBHOOK_URL" 2>/dev/null || echo 000)
    case "$http" in 2*) ok=1 ;; esac
    log_line "webhook http=${http}"
  fi
  if [ "$LOCAL_NOTIFY" = "1" ]; then
    osascript -e "display notification \"${msg//\"/\\\"}\" with title \"uWatchTube: ${title}\"" >/dev/null 2>&1 || true
  fi
  return $((1 - ok))
}

# Retry queued messages first (bounded).
if [ -f "$OUTBOX" ]; then
  tmp="${OUTBOX}.tmp.$$"; : > "$tmp"; n=0
  while IFS= read -r line; do
    [ -z "$line" ] && continue
    n=$((n+1))
    [ "$n" -gt 50 ] && { printf '%s\n' "$line" >> "$tmp"; continue; }
    printf '%s\n' "$line" >> "$tmp" # keep until we know it delivered
  done < "$OUTBOX"
  mv "$tmp" "$OUTBOX"
fi

if deliver; then
  log_line "delivered"
else
  log_line "delivery failed; queued"
  python3 - "$sev" "$key" "$title" "$msg" >> "$OUTBOX" <<'PY'
import json,sys,datetime
print(json.dumps({"t":datetime.datetime.now(datetime.timezone.utc).isoformat(),"severity":sys.argv[1],"incident":sys.argv[2],"title":sys.argv[3],"message":sys.argv[4]}))
PY
  # Bound outbox growth.
  tail -n 200 "$OUTBOX" > "${OUTBOX}.tmp" 2>/dev/null && mv "${OUTBOX}.tmp" "$OUTBOX"
fi

if [ "$sev" = "RESOLVED" ]; then
  local_notify_msg="uWatchTube recovered: $msg"
  osascript -e "display notification \"${local_notify_msg//\"/\\\"}\" with title \"uWatchTube\"" >/dev/null 2>&1 || true
fi
exit 0
