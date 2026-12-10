#!/bin/bash
# uWatchTube NAS mount supervisor.
#
# Runs forever under launchd (com.uwatchtube.nas-mount). It keeps the SMB
# share mounted at the canonical mountpoint, recovers from sleep/wake,
# network loss, NAS reboots and expired SMB sessions, and never "gives up".
#
# With --once it performs a single attempt and exits (used by the backend as
# a recovery signal; the launchd supervisor remains authoritative).
#
# Safety rules:
#   * ICMP is never used as the health signal; SMB port 445 + a real mount
#     probe decide.
#   * If the mountpoint contains files (local-disk fallback from an earlier
#     outage), they are moved to a quarantine directory before mounting so
#     no media is hidden or deleted.
#   * Only one instance runs at a time (mkdir lock).
#   * Credentials come from the login keychain; nothing is ever printed.
set -uo pipefail

SERVER="${UWT_NAS_HOST:-192.0.2.20}"
SHARE="${UWT_NAS_SHARE:-Share}"
USER_NAME="${UWT_NAS_USER:-media}"
MNT="/Volumes/${SERVER}"
PROBE="${MNT}/mac/uwatchtube"
APP_ROOT="$HOME/Applications/uWatchTube"
LOG="${APP_ROOT}/data/logs/nas-mount.log"
QUARANTINE_ROOT="${APP_ROOT}/data/stray-media"
RECOVERY_SCRIPT="$HOME/uwatchtube/uwatchtube/scripts/macos/recover-local-media.sh"
LOCKDIR="/tmp/uwatchtube-nas-mount.lock"
FAILSTATE="${APP_ROOT}/data/.nas-fails"
ONCE=0
[ "${1:-}" = "--once" ] && ONCE=1

mkdir -p "$(dirname "$LOG")" "$QUARANTINE_ROOT" 2>/dev/null || true
log() { echo "$(date -u +%FT%TZ) $*" >> "$LOG"; }
log_throttled() {
  # Suppress identical consecutive failure lines; still records transitions.
  local msg="$1"
  local marker="/tmp/uwatchtube-nas-lastmsg"
  local last=""
  [ -f "$marker" ] && last=$(cat "$marker" 2>/dev/null || true)
  if [ "$msg" != "$last" ]; then
    echo "$msg" > "$marker" 2>/dev/null || true
    log "$msg"
  fi
}

run_bounded() {
  # Bounded external command: a wedged SMB server must never freeze the
  # supervisor loop (SIGALRM survives exec on macOS).
  local secs="$1"; shift
  perl -e 'alarm shift; exec @ARGV' "$secs" "$@"
}

urlencode() {
  # mount_smbfs parses the credential out of a URL, so reserved characters in
  # the stored password MUST be percent-encoded or authentication fails before
  # any credential is sent to the server. Operate byte-wise (LC_ALL=C).
  local LC_ALL=C s="$1" out="" c i
  for ((i = 0; i < ${#s}; i++)); do
    c=${s:i:1}
    case "$c" in
      [a-zA-Z0-9.~_-]) out+=$c ;;
      *) out+=$(printf '%%%02X' "'$c") ;;
    esac
  done
  printf '%s' "$out"
}

ensure_mountpoint() {
  # /Volumes is root-owned; mount_smbfs refuses a mountpoint the user cannot
  # write to (EPERM). Creation uses the pre-existing narrow sudoers rule for
  # this exact path only -- no new elevated path is introduced.
  if [ ! -d "$MNT" ]; then
    if sudo -n /bin/mkdir -p "$MNT" 2>/dev/null; then
      log "created mountpoint ${MNT} via the existing sudo mkdir rule"
    else
      log_throttled "mountpoint ${MNT} is missing and cannot be created without admin rights"
      return 1
    fi
  fi
  if [ ! -w "$MNT" ]; then
    # Never chown a live remote share root: only repair the empty local
    # mountpoint that sudo mkdir just created after a volume release.
    if is_mounted; then
      log_throttled "mountpoint ${MNT} is mounted but not writable; refusing to change remote ownership"
      return 1
    fi
    if sudo -n /usr/sbin/chown "$(id -un):staff" "$MNT" 2>/dev/null && [ -w "$MNT" ]; then
      log "restored mountpoint ownership to $(id -un):staff"
    else
      log_throttled "mountpoint ${MNT} is not writable by $(id -un); fix with: sudo chown $(id -un):staff ${MNT}"
      return 1
    fi
  fi
  return 0
}

# Single-flight across launchd, the backend and manual runs.
if ! mkdir "$LOCKDIR" 2>/dev/null; then
  exit 0
fi
trap 'rmdir "$LOCKDIR" 2>/dev/null' EXIT

is_mounted() {
  mount | grep -q " on ${MNT} (smbfs"
}

probe_ok() {
  # Bounded, cache-proof probe. A dead SMB session still answers stat() from
  # the attribute cache, so stat alone reports a wedged mount as healthy.
  # getdirentries forces a QueryDirectory round trip on the session; if the
  # server stops answering, the alarm kills perl and this returns 1.
  is_mounted || return 1
  perl -e '
    my $alarm = shift;
    alarm $alarm;
    opendir(my $d, shift) or exit 1;
    my $n = 0;
    while (my $e = readdir($d)) { $n++ if $e ne "." && $e ne ".."; }
    closedir($d);
    exit($n > 0 ? 0 : 1);
  ' 8 "$PROBE" >/dev/null 2>&1
}

smb_service_up() {
  # TCP 445 is authoritative for "SMB service is listening"; ICMP is ignored.
  nc -z -G 3 "$SERVER" 445 >/dev/null 2>&1
}

find_alternate_mounts() {
  mount | grep " (smbfs" | grep "@${SERVER}/${SHARE} on " | grep -v " on ${MNT} " | \
    sed -n 's/^.* on \(.*\) (smbfs.*$/\1/p'
}

quarantine_stale_mountpoint() {
  is_mounted && return 0
  [ -d "$MNT" ] || return 0
  local entries
  entries=$(perl -e 'alarm shift; exec @ARGV' 10 /bin/ls -A "$MNT" 2>/dev/null | head -1)
  [ -z "$entries" ] && return 0
  local ts q
  ts=$(date -u +%Y%m%dT%H%M%SZ)
  q="${QUARANTINE_ROOT}/${ts}"
  mkdir -p "$q" || { log "cannot create quarantine $q"; return 1; }
  local moved=0
  while IFS= read -r -d '' p; do
    if mv "$p" "$q/" 2>>"$LOG"; then moved=$((moved + 1)); fi
  done < <(perl -e 'alarm shift; exec @ARGV' 60 /usr/bin/find "$MNT" -mindepth 1 -maxdepth 1 -print0 2>/dev/null)
  log "quarantined ${moved} local entries from stale mountpoint to ${q}"
  echo "$q" > "${QUARANTINE_ROOT}/.last"
  return 0
}

mount_share() {
  local acct pw enc
  acct=$(security find-internet-password -s "$SERVER" 2>/dev/null | sed -n 's/.*"acct"<blob>="\([^"]*\)".*/\1/p' | head -1)
  if [ -n "$acct" ] && run_bounded 45 mount_smbfs -o soft "//${acct}@${SERVER}/${SHARE}" "$MNT" 2>>"$LOG"; then
    log "mounted ${MNT} as ${acct} (cached)"
    return 0
  fi
  acct=${acct:-$USER_NAME}
  pw=$(security find-internet-password -s "$SERVER" -a "$acct" -w 2>/dev/null)
  if [ -z "$pw" ]; then
    log_throttled "no SMB credentials in keychain for ${SERVER}/${acct}"
    return 1
  fi
  enc=$(urlencode "$pw")
  unset pw
  if run_bounded 45 mount_smbfs -o soft "//${acct}:${enc}@${SERVER}/${SHARE}" "$MNT" 2>>"$LOG"; then
    log "mounted ${MNT} as ${acct}"
    unset enc
    return 0
  fi
  unset enc
  # Some NAS firmware rejects the soft option; retry without it (same encoding).
  pw=$(security find-internet-password -s "$SERVER" -a "$acct" -w 2>/dev/null)
  if [ -n "$pw" ]; then
    enc=$(urlencode "$pw")
    unset pw
    if run_bounded 45 mount_smbfs "//${acct}:${enc}@${SERVER}/${SHARE}" "$MNT" 2>>"$LOG"; then
      log "mounted ${MNT} as ${acct} (no-soft)"
      unset enc
      return 0
    fi
    unset enc
  fi
  return 1
}

recover_strays() {
  # Recover every quarantine batch, not just the newest: an empty .temp-only
  # batch must never mask media preserved in an earlier directory.
  [ -x "$RECOVERY_SCRIPT" ] || { log "recovery script missing/not executable: ${RECOVERY_SCRIPT}"; return 0; }
  local q count=0
  for q in "$QUARANTINE_ROOT"/2*; do
    [ -d "$q" ] || continue
    if [ -f "$q/.recovered" ] && [ "${UWATCHTUBE_FORCE_RECOVERY:-0}" != "1" ]; then
      log "recovery already verified; skipping ${q}"
      continue
    fi
    if find "$q" -type f -name 'video.mp4' -print -quit 2>/dev/null | grep -q .; then
      log "recovering quarantined media from ${q}"
      # No redirect here: the recovery script owns its manifest/summary files.
      # (A root-owned log file must never make recovery silently impossible.)
      # Bounded: a hung SMB read must never block mount supervision forever.
      perl -e 'alarm shift; exec @ARGV' 300 /bin/bash "$RECOVERY_SCRIPT" "$q" "$MNT"
      count=$((count + 1))
    fi
  done
  [ "$count" -eq 0 ] && log "no quarantined media batches to recover"
}

attempt=0
delay=2
healthy_logged=0
log "supervisor started (pid $$)"
HEARTBEAT="${APP_ROOT}/data/state/mount-supervisor.heartbeat"
mkdir -p "$(dirname "$HEARTBEAT")" 2>/dev/null || true
while true; do
  attempt=$((attempt + 1))
  date +%s > "$HEARTBEAT" 2>/dev/null || true

  if probe_ok; then
    if [ "$healthy_logged" = "0" ]; then
      log "NAS healthy at ${MNT}"
      healthy_logged=1
      rm -f "$FAILSTATE" "/tmp/uwatchtube-nas-lastmsg"
      recover_strays
      # Reconcile stale alternate mounts so /Volumes/<ip>-1 cannot linger.
    fi
    [ "$ONCE" = "1" ] && exit 0
    sleep 15
    continue
  fi
  healthy_logged=0

  # A listed smbfs mount whose probe fails is a dead session: unmount it.
  if is_mounted; then
    log_throttled "SMB mount at ${MNT} is unresponsive; forcing unmount"
    run_bounded 30 diskutil unmount force "$MNT" >/dev/null 2>&1 || run_bounded 30 umount -f "$MNT" >/dev/null 2>&1
    sleep 1
  fi

  # Recover alternate duplicate mounts (e.g. /Volumes/<nas-host>-1).
  while IFS= read -r alt; do
    [ -z "$alt" ] && continue
    log "unmounting alternate duplicate mount $alt"
    run_bounded 30 diskutil unmount force "$alt" >/dev/null 2>&1 || run_bounded 30 umount -f "$alt" >/dev/null 2>&1
  done < <(find_alternate_mounts)

  quarantine_stale_mountpoint || { sleep 5; continue; }

  if ! smb_service_up; then
    log_throttled "waiting for SMB service ${SERVER}:445 (attempt ${attempt}; ICMP ignored)"
    [ "$ONCE" = "1" ] && exit 1
    sleep "$delay"
    delay=$(( delay * 2 )); [ "$delay" -gt 60 ] && delay=60
    delay=$(( delay + RANDOM % 4 ))
    continue
  fi

  if ! ensure_mountpoint; then
    [ "$ONCE" = "1" ] && exit 1
    sleep "$delay"
    delay=$(( delay * 2 )); [ "$delay" -gt 60 ] && delay=60
    delay=$(( delay + RANDOM % 4 ))
    continue
  fi

  log "SMB service up; mounting ${MNT}"
  if mount_share; then
    if probe_ok; then
      log "NAS restored at ${MNT} (attempt ${attempt})"
      rm -f "$FAILSTATE" "/tmp/uwatchtube-nas-lastmsg"
      healthy_logged=1
      delay=2
      recover_strays
      [ "$ONCE" = "1" ] && exit 0
      sleep 15
      continue
    fi
    # Session setup succeeds but the share cannot be listed: the Windows SMB
    # service itself is wedged, so remounting will not help. Leave a clean
    # unmounted state and back off instead of churning mount/unmount.
    log_throttled "mounted ${MNT} but ${PROBE} is not listable (SMB server wedged on the NAS); unmounting and backing off"
    run_bounded 30 diskutil unmount force "$MNT" >/dev/null 2>&1 || run_bounded 30 umount -f "$MNT" >/dev/null 2>&1
    [ "$ONCE" = "1" ] && exit 1
    sleep $(( 120 + RANDOM % 60 ))
    continue
  fi

  fails=0
  [ -f "$FAILSTATE" ] && fails=$(cat "$FAILSTATE" 2>/dev/null || echo 0)
  fails=$((fails + 1))
  echo "$fails" > "$FAILSTATE" 2>/dev/null || true
  if [ "$fails" -ge 5 ]; then
    log "mount failed ${fails} consecutive times; backing off 10 min (check NAS credentials/lockout)"
    fails=0
    echo "$fails" > "$FAILSTATE" 2>/dev/null || true
    sleep 600
  fi

  [ "$ONCE" = "1" ] && exit 1
  sleep "$delay"
  delay=$(( delay * 2 )); [ "$delay" -gt 60 ] && delay=60
  delay=$(( delay + RANDOM % 4 ))
done
