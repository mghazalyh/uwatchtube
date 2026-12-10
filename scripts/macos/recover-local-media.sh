#!/bin/bash
# Copy media stranded on the Mac boot disk (quarantined from a stale NAS
# mountpoint) back onto the verified NAS share.
#
# Usage: recover-local-media.sh <quarantine-dir> <nas-media-root>
#
# Properties:
#   * idempotent (safe to rerun after interruption)
#   * never overwrites a DIFFERENT existing NAS file (records a conflict)
#   * writes to a temporary file on the NAS, verifies size + sha256, then
#     atomically renames
#   * leaves the local copy in place (quarantine) after verification
#   * appends a JSONL manifest to data/logs/media-recovery-*.jsonl
set -uo pipefail

SRC_ROOT="${1:-}"
DST_ROOT="${2:-}"
APP_ROOT="$HOME/Applications/uWatchTube"
LOG_DIR="${APP_ROOT}/data/logs"
RUN_ID="$(date -u +%Y%m%dT%H%M%SZ)"
[ -n "$SRC_ROOT" ] && [ -d "$SRC_ROOT" ] || exit 0
[ -n "$DST_ROOT" ] && [ -d "$DST_ROOT" ] || exit 0
mkdir -p "$LOG_DIR" 2>/dev/null || true
SUMMARY="${LOG_DIR}/media-recovery.log"
MANIFEST="${LOG_DIR}/media-recovery-${RUN_ID}.jsonl"
if ! ( : >> "$SUMMARY" ) 2>/dev/null; then
  SUMMARY="${LOG_DIR}/media-recovery-$(id -u).log"
  MANIFEST="${LOG_DIR}/media-recovery-$(id -u)-${RUN_ID}.jsonl"
fi

# Single flight: a supervisor recovery and an operator run must never race.
LOCK="/tmp/uwatchtube-media-recovery.lock"
if ! mkdir "$LOCK" 2>/dev/null; then exit 0; fi
trap 'rmdir "$LOCK" 2>/dev/null' EXIT

sha() { shasum -a 256 "$1" 2>/dev/null | awk '{print $1}'; }

write_manifest() {
  # $1 relay  $2 src  $3 dst  $4 size  $5 sha  $6 status  $7 note
  printf '{"timestamp":"%s","videoId":"%s","sourcePath":"%s","targetPath":"%s","fileSize":%s,"sha256":"%s","recoveryStatus":"%s","note":"%s"}\n' \
    "$(date -u +%FT%TZ)" "$(basename "$(dirname "$2")")" "$2" "$3" "${4:-0}" "${5:-}" "$6" "${7:-}" >> "$MANIFEST"
}

recovered=0; duplicates=0; conflicts=0; failed=0

while IFS= read -r -d '' src; do
  rel="${src#$SRC_ROOT/}"
  case "$rel" in
    .temp/*|*/.temp/*|*.part|*.partial) write_manifest "skip" "$src" "" 0 "" "skipped_temp" "temporary artifact"; continue ;;
  esac
  # Only media-shaped paths (channel/video/...).
  case "$rel" in
    */*/*) ;;
    *) continue ;;
  esac
  dst="${DST_ROOT}/${rel}"
  size=$(stat -f %z "$src" 2>/dev/null || echo 0)
  [ "$size" -gt 0 ] || { write_manifest "skip" "$src" "$dst" 0 "" "skipped_empty" ""; continue; }

  if [ -f "$dst" ]; then
    dsize=$(stat -f %z "$dst" 2>/dev/null || echo 0)
    dsha=$(sha "$dst")
    ssha=$(sha "$src")
    if [ "$dsize" = "$size" ] && [ "$dsha" = "$ssha" ]; then
      write_manifest "ok" "$src" "$dst" "$size" "$ssha" "already_present" ""
      duplicates=$((duplicates + 1))
    else
      write_manifest "ok" "$src" "$dst" "$dsize" "$dsha" "conflict" "NAS file differs; not overwritten"
      conflicts=$((conflicts + 1))
    fi
    continue
  fi

  mkdir -p "$(dirname "$dst")" 2>/dev/null || { write_manifest "ok" "$src" "$dst" "$size" "" "failed" "mkdir failed"; failed=$((failed + 1)); continue; }
  tmp="${dst}.recovering"
  if ! cp -p "$src" "$tmp" 2>/dev/null; then
    rm -f "$tmp" 2>/dev/null
    write_manifest "ok" "$src" "$dst" "$size" "" "failed" "copy failed"; failed=$((failed + 1)); continue
  fi
  tsize=$(stat -f %z "$tmp" 2>/dev/null || echo 0)
  ssha=$(sha "$src"); tsha=$(sha "$tmp")
  if [ "$tsize" != "$size" ] || [ "$ssha" != "$tsha" ]; then
    rm -f "$tmp" 2>/dev/null
    write_manifest "ok" "$src" "$dst" "$tsize" "$tsha" "failed" "verification failed"
    failed=$((failed + 1)); continue
  fi
  if ! mv "$tmp" "$dst" 2>/dev/null; then
    rm -f "$tmp" 2>/dev/null
    write_manifest "ok" "$src" "$dst" "$tsize" "$tsha" "failed" "rename failed"
    failed=$((failed + 1)); continue
  fi
  write_manifest "ok" "$src" "$dst" "$size" "$tsha" "recovered" ""
  recovered=$((recovered + 1))
done < <(find "$SRC_ROOT" -type f -print0 2>/dev/null)

printf '%s recovered=%d already_present=%d conflicts=%d failed=%d manifest=%s\n' \
  "$(date -u +%FT%TZ)" "$recovered" "$duplicates" "$conflicts" "$failed" "$MANIFEST" \
  >> "$SUMMARY" 2>/dev/null || echo "$(date -u +%FT%TZ) recovered=$recovered already_present=$duplicates conflicts=$conflicts failed=$failed manifest=$MANIFEST"

# A verified batch is never re-hashed on every supervisor restart (which
# would block mount monitoring for minutes). Use UWATCHTUBE_FORCE_RECOVERY=1
# to force re-verification.
if [ "$failed" -eq 0 ]; then
  date -u +%FT%TZ > "$SRC_ROOT/.recovered" 2>/dev/null || true
fi
exit 0
