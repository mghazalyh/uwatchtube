#!/bin/bash
# uWatchTube stack watchdog: server, tunnel, NAS, single-instance.
# Runs every 5 min (LaunchAgent com.uwatchtube.watchdog). Repairs by
# re-bootstrapping user services; everything is idempotent. No sudo.
set -uo pipefail
APP_ROOT="${UWT_APP_ROOT:-$HOME/Applications/uWatchTube}"
export PATH="/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin"
LOG="$APP_ROOT/data/logs/stack-watch.log"
UID_ZALI=$(id -u zali)
mkdir -p "$APP_ROOT/data/logs"

log() { echo "$(date -u +%FT%TZ) $*" >> "$LOG"; }
gctl() { launchctl "$@" gui/$UID_ZALI 2>/dev/null; }
alive() { launchctl print gui/$UID_ZALI/"$1" 2>/dev/null | grep -q "state = running"; }

# 1. Single server instance: KeepAlive orphans must never accumulate.
SRV=$(pgrep -f "Applications/uWatchTube/UWatchTube.Api" 2>/dev/null | grep -v pgrep || true)
N=$(echo "$SRV" | grep -c . || true)
if [ -z "$SRV" ]; then
  log "server process missing; bootstrapping service"
  gctl bootstrap $HOME/Library/LaunchAgents/com.uwatchtube.server.plist
elif [ "$N" -gt 1 ]; then
  KEEP=$(ps -o pid,lstart -p $(echo "$SRV" | tr '\n' ' ') 2>/dev/null | tail -n +2 | sort -k3,4 | head -1 | awk '{print $1}')
  for p in $SRV; do
    if [ "$p" != "$KEEP" ]; then kill -9 "$p" 2>/dev/null && log "killed duplicate server pid $p (kept $KEEP)"; fi
  done
fi

# 2. Local health (server up but wedged still needs a restart).
if ! curl -fsS -m 10 http://127.0.0.1:8080/api/v1/health >/dev/null 2>&1; then
  log "local health failed; restarting server service"
  gctl bootout com.uwatchtube.server
  sleep 5
  for p in $(pgrep -x UWatchTube.Api 2>/dev/null); do kill -9 "$p" 2>/dev/null; done
  sleep 3
  gctl bootstrap $HOME/Library/LaunchAgents/com.uwatchtube.server.plist
  sleep 20
  if curl -fsS -m 10 http://127.0.0.1:8080/api/v1/health >/dev/null 2>&1; then
    log "server recovered"
  else
    log "server STILL unhealthy after restart (needs human)"
  fi
fi

# 2b. Media path: /health staying 200 proves nothing. A wedged SMB session
#     answers stat() from the attribute cache but blocks getdirentries, which
#     starves every media request while the API looks alive. Judge it by a
#     real directory read plus the library feed.
media_probe() {
  perl -e '
    my $alarm = shift;
    alarm $alarm;
    opendir(my $d, shift) or exit 1;
    my $n = 0;
    while (my $e = readdir($d)) { $n++ if $e ne "." && $e ne ".."; }
    closedir($d);
    exit 0;
  ' 10 /Volumes/UWatchTubeMedia/media >/dev/null 2>&1
}
feed=$(curl -s -o /dev/null -w "%{http_code}" -m 20 "http://127.0.0.1:8080/api/v1/videos?page=1&pageSize=1" 2>/dev/null)
if [ "${feed:-000}" != "200" ]; then
  if media_probe; then
    log "library feed failing (http ${feed:-000}) while storage serves reads; restarting server service"
    gctl bootout com.uwatchtube.server
    sleep 5
    for p in $(pgrep -x UWatchTube.Api 2>/dev/null); do kill -9 "$p" 2>/dev/null; done
    sleep 3
    gctl bootstrap $HOME/Library/LaunchAgents/com.uwatchtube.server.plist
  else
    log "library feed failing (http ${feed:-000}) and storage is not answering; leaving recovery to com.uwatchtube.nas-mount"
    gctl kickstart -k com.uwatchtube.nas-mount
  fi
fi

# 3. Tunnel: backend process + public URL must serve.
URL_FILE="$APP_ROOT/data/zrok-url.txt"
URL=$(cat "$URL_FILE" 2>/dev/null || true)
SHARE=$(tr -d "[:space:]" < "$APP_ROOT/config/zrok-share" 2>/dev/null || true); SHARE="${SHARE:-uwatchtube}"
if ! pgrep -f "share reserved $SHARE" >/dev/null 2>&1; then
  log "tunnel backend missing; restarting zrok service"
  gctl bootout com.uwatchtube.zrok
  sleep 3
  gctl bootstrap $HOME/Library/LaunchAgents/com.uwatchtube.zrok.plist
  sleep 25
  URL=$(cat "$URL_FILE" 2>/dev/null || true)
fi
if [ -n "$URL" ]; then
  if ! curl -fsS -m 20 "$URL/api/v1/health" >/dev/null 2>&1; then
    log "public URL unhealthy ($URL); restarting zrok service"
    gctl bootout com.uwatchtube.zrok
    sleep 3
    pkill -f "share reserved $SHARE" 2>/dev/null
    sleep 2
    gctl bootstrap $HOME/Library/LaunchAgents/com.uwatchtube.zrok.plist
  fi
else
  log "no tunnel URL on file (needs human if persists)"
fi

# 4. Media store: the library lives in a sparsebundle on the external macext
#    drive, attached by local.macext.uwatchtube-media-mount. launchd cannot
#    open files on that drive (TCC), so the image must stay mounted; keep the
#    agent loaded and nudge it when the volume is gone.
if ! launchctl print gui/$UID_ZALI/local.macext.uwatchtube-media-mount >/dev/null 2>&1; then
  log "media image mount agent missing; bootstrapping"
  gctl bootstrap $HOME/Library/LaunchAgents/local.macext.uwatchtube-media-mount.plist
fi
if ! mount | grep -q " on /Volumes/UWatchTubeMedia "; then
  log "media image not mounted; kicking the mount agent"
  gctl kickstart -k gui/$UID_ZALI/local.macext.uwatchtube-media-mount 2>/dev/null || true
fi
if ! launchctl print gui/$UID_ZALI/com.uwatchtube.storage-monitor >/dev/null 2>&1; then
  log "storage monitor missing; bootstrapping com.uwatchtube.storage-monitor"
  gctl bootstrap $HOME/Library/LaunchAgents/com.uwatchtube.storage-monitor.plist
fi
MON_HB="$APP_ROOT/data/state/storage-monitor.heartbeat"
if [ -f "$MON_HB" ] && [ $(( $(date +%s) - $(cat "$MON_HB" 2>/dev/null || echo 0) )) -gt 180 ]; then
  log "storage monitor heartbeat stale; kickstarting"
  gctl kickstart -k gui/$UID_ZALI/com.uwatchtube.storage-monitor 2>/dev/null || true
  bash $HOME/uwatchtube/uwatchtube/scripts/macos/alert.sh CRITICAL storage-monitor "Storage monitor stalled" "No monitor heartbeat for >180s; restarted it"
fi
if ! perl -e 'alarm 8; exec @ARGV' 8 /usr/bin/stat -f %m /Volumes/UWatchTubeMedia/media >/dev/null 2>&1; then
  ST=$(curl -fsS -m 10 http://127.0.0.1:8080/api/v1/diagnostics 2>/dev/null | sed -n 's/.*"storageState":"\([^"]*\)".*/\1/p')
  log "media storage unavailable (storageState=${ST:-unknown}); mount agent is retrying"
fi
