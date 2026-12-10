#!/bin/bash
# Nightly database + metadata backup with a sampled media checksum manifest.
# Runs as the logged-in user (LaunchAgent com.uwatchtube.backup).
#
# Source of truth is the local SQLite database ($APP/data/uwatchtube.db); media
# lives on the macext image. Everything is written under that image so the two
# stay together, and the SQLite snapshot uses the backup API so the running
# service never has to stop.
set -uo pipefail

APP="$HOME/Applications/uWatchTube"
DB="${APP}/data/uwatchtube.db"
MEDIA="/Volumes/UWatchTubeMedia/media"
DEST="/Volumes/UWatchTubeMedia/media-backups/metadata"
LOG="${APP}/data/logs/backup.log"
STAMP=$(date -u +%Y%m%dT%H%M%SZ)
DAY=$(date -u +%Y%m%d)
OUT="${DEST}/${DAY}"

mkdir -p "$(dirname "$LOG")"
log() { echo "$(date -u +%FT%TZ) $*" | tee -a "$LOG"; }
fail() { log "FAILED: $*"; exit 1; }

mount | grep -q " on /Volumes/UWatchTubeMedia " || fail "media image not mounted"
[ -f "$DB" ] || fail "database missing at $DB"
mkdir -p "$OUT" || fail "cannot create $OUT"

# Consistent snapshot first (SQLite backup API, safe while the service runs).
sqlite3 "$DB" ".backup '${OUT}/uwatchtube.db'" || fail "sqlite snapshot failed"
sqlite3 "$OUT/uwatchtube.db" "PRAGMA integrity_check;" | grep -qx ok || fail "snapshot integrity check failed"

export UWT_BACKUP_OUT="$OUT" UWT_BACKUP_STAMP="$STAMP" UWT_MEDIA_ROOT="$MEDIA" UWT_DB="$OUT/uwatchtube.db"
python3 - <<'PY' || fail "metadata export failed"
import csv, gzip, hashlib, json, os, random, sqlite3

out = os.environ["UWT_BACKUP_OUT"]
db = os.environ["UWT_DB"]
root = os.environ["UWT_MEDIA_ROOT"]
con = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
cur = con.cursor()

tables = {
    "Channels": "SELECT * FROM Channels",
    "Videos": "SELECT * FROM Videos",
    "PlaybackProgress": "SELECT * FROM PlaybackProgress",
    "Settings": "SELECT * FROM Settings",
    "Captions": "SELECT * FROM Captions",
    "AdSegments": "SELECT * FROM AdSegments",
    "Playlists": "SELECT * FROM Playlists",
    "PlaylistItems": "SELECT * FROM PlaylistItems",
    "JobsRecent": "SELECT * FROM Jobs WHERE CreatedAtUtc >= datetime('now','-30 days')",
    "EventsRecent": "SELECT * FROM SystemEvents WHERE CreatedAtUtc >= datetime('now','-30 days')",
}
summary = {}
for name, sql in tables.items():
    try:
        cur.execute(sql)
    except sqlite3.Error as e:
        summary[name] = f"skipped: {e}"
        continue
    cols = [c[0] for c in cur.description]
    path = os.path.join(out, f"{name}.csv.gz")
    n = 0
    with gzip.open(path, "wt", newline="", encoding="utf-8") as fh:
        w = csv.writer(fh)
        w.writerow(cols)
        for row in cur:
            w.writerow(["" if v is None else v for v in row])
            n += 1
    summary[name] = n

# Additive media checksum sample (never rescan the whole library).
random.seed(7)
cur.execute("SELECT RelativeVideoPath, FileSizeBytes FROM Videos "
            "WHERE IsDownloaded=1 AND RelativeVideoPath IS NOT NULL "
            "ORDER BY DownloadedAtUtc DESC LIMIT 400")
recent = cur.fetchall()
sample = recent[:20]
if len(recent) > 20:
    sample += random.sample(recent[20:], min(20, len(recent) - 20))
media = []
for rel, size in sample:
    p = os.path.join(root, rel)
    try:
        st = os.stat(p)
        h = hashlib.sha256()
        with open(p, "rb") as fh:
            for chunk in iter(lambda: fh.read(1024 * 1024), b""):
                h.update(chunk)
        media.append({"path": rel, "dbSize": size, "diskSize": st.st_size, "sha256": h.hexdigest()})
    except Exception as e:
        media.append({"path": rel, "error": str(e)})
with open(os.path.join(out, "media-sample.json"), "w", encoding="utf-8") as fh:
    json.dump(media, fh, indent=1)
summary["mediaSample"] = len(media)

with open(os.path.join(out, "meta.json"), "w", encoding="utf-8") as fh:
    json.dump({"stamp": os.environ["UWT_BACKUP_STAMP"], "provider": "sqlite",
               "mediaRoot": root, "rowCounts": summary}, fh, indent=1)
print("exported", summary)
PY

# Manifest + verify every artifact is readable.
( cd "$OUT" && shasum -a 256 uwatchtube.db *.csv.gz *.json > manifest.sha256 \
    && shasum -a 256 -c manifest.sha256 >/dev/null ) || fail "manifest verification failed"
log "backup ok: $OUT ($(du -sh "$OUT" | awk '{print $1}'))"

# Retain 30 daily snapshots under our own backup root only.
ls -1dt "$DEST"/2*/ 2>/dev/null | tail -n +31 | while read -r old; do
  case "$old" in "$DEST"/2*/) log "retention: removing $old"; rm -rf "$old" ;; esac
done
exit 0
