#!/bin/bash
# uWatchTube media store on the external `macext` drive.
#
# launchd jobs cannot open() files on /Volumes/macext (TCC returns EPERM), but
# `hdiutil attach` works because diskimages-helper performs the backing-store
# IO. So the library lives inside a sparsebundle and the app only ever touches
# the mounted volume at /Volumes/UWatchTubeMedia.
#
# Runs from launchd (local.macext.uwatchtube-media-mount): RunAtLoad + every
# 30 s. Idempotent, bounded, and never destroys anything.
set -uo pipefail

IMG="/Volumes/macext/uwatchtube/UWatchTubeMedia.sparsebundle"
DRIVE="/Volumes/macext"
MNT="/Volumes/UWatchTubeMedia"
APP_ROOT="$HOME/Applications/uWatchTube"
LOG="${APP_ROOT}/data/logs/media-image-mount.log"
LOCKDIR="/tmp/uwatchtube-media-image.lock"

mkdir -p "$(dirname "$LOG")" 2>/dev/null || true
log() { echo "$(date -u +%FT%TZ) $*" >> "$LOG"; }

# Already serving.
if [ -d "${MNT}/media" ] && [ -w "${MNT}" ]; then exit 0; fi

# Single flight.
mkdir "$LOCKDIR" 2>/dev/null || exit 0
trap 'rmdir "$LOCKDIR" 2>/dev/null' EXIT

if ! [ -d "$DRIVE" ]; then
  log "waiting for ${DRIVE} (drive not mounted)"
  exit 1
fi

# -d works on the drive even when open() is denied by TCC.
if ! [ -d "$IMG" ]; then
  log "image missing: ${IMG}"
  exit 1
fi

if mount | grep -q " on ${MNT} "; then
  # Mounted but without the media directory: finish initialising it.
  mkdir -p "${MNT}/media" "${MNT}/temp" 2>/dev/null || true
  [ -d "${MNT}/media" ] && exit 0
  log "mounted at ${MNT} but ${MNT}/media is not usable"
  exit 1
fi

out=$(hdiutil attach "$IMG" -mountpoint "$MNT" 2>&1)
rc=$?
if [ $rc -ne 0 ]; then
  log "attach failed (rc=${rc}): $(echo "$out" | tail -2 | tr '\n' ' ')"
  exit 1
fi

mkdir -p "${MNT}/media" "${MNT}/temp" 2>/dev/null || true
if [ -d "${MNT}/media" ]; then
  log "media image ready at ${MNT} ($(df -h "$MNT" | tail -1 | awk '{print $4}') free)"
  exit 0
fi

log "attached ${IMG} but ${MNT}/media could not be created"
exit 1
