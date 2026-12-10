# uWatchTube Runbook (macOS production)

Last verified: **2026-11-03**. Source repo: `~/uwatchtube/uwatchtube`.
Live install: `~/Applications/uWatchTube`.

Read `AGENTS.md` first. This file is the operational path for the live Mac mini.

## 1. Status in 60 seconds

```sh
cd ~/uwatchtube/uwatchtube
./scripts/macos/status.sh

curl -fsS http://127.0.0.1:8080/api/v1/health
curl -fsS https://your-share.share.zrok.io/api/v1/health

launchctl print gui/$(id -u)/com.uwatchtube.server | grep -E 'state = |pid = '
ls /Volumes/192.0.2.20/mac/uwatchtube >/dev/null && echo NAS-OK

# Real stream check (replace ID with any downloaded video)
curl -sSI https://your-share.share.zrok.io/api/v1/videos/<id>/stream | head -5
curl -sS  -r 0-1023 -o /dev/null -w '%{http_code}\n' \
  https://your-share.share.zrok.io/api/v1/videos/<id>/stream   # want 206
```

`nas-mount` and `watchdog` usually show `not running` between interval runs.
That is normal. The server must have exactly **one** process.

## 2. Services

Labels live in `~/Library/LaunchAgents/com.uwatchtube.*.plist`; the scripts
they run live in this repo under `scripts/macos/`.

Media storage moved off the SMB NAS on 2026-12-09. The library is now an APFS
sparsebundle (`/Volumes/macext/uwatchtube/UWatchTubeMedia.sparsebundle`) attached
at `/Volumes/UWatchTubeMedia` by `local.macext.uwatchtube-media-mount`
(`scripts/macos/mount-media-image.sh`, every 30 s). launchd cannot `open()`
files on `/Volumes/macext` directly (TCC EPERM), so never point `MediaRoot` at
the drive — always at the mounted image. `com.uwatchtube.nas-mount` and the
`.macext` duplicate stack are disabled.

```sh
U=$(id -u)
launchctl print gui/$U/com.uwatchtube.server
launchctl print gui/$U/com.uwatchtube.zrok
launchctl print gui/$U/local.macext.uwatchtube-media-mount
launchctl print gui/$U/com.uwatchtube.watchdog

# Restart (normal)
launchctl kickstart -k gui/$U/com.uwatchtube.server
launchctl kickstart -k gui/$U/com.uwatchtube.zrok

# Hard restart if kickstart is not enough
launchctl bootout gui/$U/com.uwatchtube.server
launchctl bootstrap gui/$U ~/Library/LaunchAgents/com.uwatchtube.server.plist
```

Logs:

```sh
L=~/Applications/uWatchTube/data/logs
tail -f "$L/uwatchtube-$(date +%Y%m%d).log"   # app/Serilog
tail -f "$L/launchd-server.err.log"           # startup failures
tail -f "$L/stack-watch.log"                  # watchdog actions
tail -f "$L/zrok-launchd.err.log"             # tunnel requests/errors
tail -f "$L/nas-mount.log"
```

NAS mount is managed by `scripts/macos/mount-nas.sh`; credentials come from the
login keychain. If it is down, kickstart `com.uwatchtube.nas-mount` or run the
script manually (it retries until healthy).

**Config notes**

- `run-uwatchtube-service.sh` sources `config/uwatchtube.env` and then starts
  the self-contained binary. Restart the service after config changes.
- `config/uwatchtube.env` currently sets both `SQLSERVER_CONNECTION_STRING`
  and `UWatchTube__SqlServerConnectionString`; keep them in sync. `Program.cs`
  prefers the former.
- `UWatchTube__MediaRoot` overrides `appsettings.json`. Media paths in the DB
  stay relative, so moving the NAS only requires updating this variable.
- The Settings UI only persists the allowlisted operational knobs (scan/live
  intervals, concurrencies, thresholds, retention, backfill, minimum duration).
  Secrets, media/temp/log roots, and `AdSegmentsEnabled` are not writable from
  the UI; the ad toggle is currently inert.

## 3. Deploy backend + web

**Preflight**

1. `git status --short` and note `git rev-parse HEAD`.
2. Take a database backup (see §6 — `sqlite3 .backup`, and the nightly job does
   this automatically). Migrations auto-apply on start and are
   forward-only.
3. Run the fast checks: `dotnet build UWatchTube.slnx -c Release`, API tests,
   `npm run typecheck`.

**Build and publish**

```sh
cd ~/uwatchtube/uwatchtube
./scripts/build.sh
dotnet publish src/UWatchTube.Api/UWatchTube.Api.csproj \
  -c Release -o /tmp/uwt-deploy -r osx-arm64 --self-contained true
```

`build.sh` rebuilds the SPA and copies it to `src/UWatchTube.Api/wwwroot`;
`wwwroot` is generated and gitignored.

**Deploy and verify**

```sh
rsync -a --delete \
  --exclude='data/' --exclude='config/' --exclude='dist-ios/' \
  /tmp/uwt-deploy/ ~/Applications/uWatchTube/
launchctl kickstart -k gui/$(id -u)/com.uwatchtube.server
sleep 15
curl -fsS http://127.0.0.1:8080/api/v1/health
curl -fsS https://your-share.share.zrok.io/api/v1/health
```

Verify a real range request (206) and the OTA status. If the deploy touched
schema, do not roll back the code without restoring the database.

**Rollback**

Keep the previous commit. Rebuild that commit, publish, rsync, restart. If a
migration ran, restore the SQL backup (or add a forward fix); there is no
automatic schema rollback.

Do **not** run `scripts/test.sh` or `scripts/publish.sh` while the live server
is on `:8080`; the first Playwright suite can hit production. Use the fast
subset, or stop the live server / use the dedicated test ports.

## 4. Deploy iOS OTA (build N -> N+1)

1. Bump `CURRENT_PROJECT_VERSION` in **both** build configurations in
   `ios/UWatchTubeiOS/UWatchTubeiOS.xcodeproj/project.pbxproj`.
2. Build unsigned:
   ```sh
   cd ~/uwatchtube/uwatchtube/ios/UWatchTubeiOS
   xcodebuild -project UWatchTubeiOS.xcodeproj -target UWatchTubeiOS \
     -configuration Release -sdk iphoneos CODE_SIGNING_ALLOWED=NO build
   ```
3. Sign with the local distribution profile/identity. Certs/profile are under
   `~/Desktop/certs` and are **not** in git. Confirm the identity:
   ```sh
   security find-identity -v -p codesigning
   ```
   Then:
   ```sh
   TMP=$(mktemp -d)
   mkdir -p "$TMP/Payload"
   cp -R build/Release-iphoneos/UWatchTubeiOS.app "$TMP/Payload/"
   xattr -cr "$TMP/Payload"
   cp ~/Desktop/certs/00008150-0001653A3443401C.mobileprovision \
      "$TMP/Payload/UWatchTubeiOS.app/embedded.mobileprovision"
   security cms -D -i "$TMP/Payload/UWatchTubeiOS.app/embedded.mobileprovision" \
     | plutil -extract Entitlements xml1 -o "$TMP/entitlements.plist" -
   codesign -f -s "iPhone Distribution: Jeremy Wayne Gossett (T6W6ATKSRZ)" \
     --entitlements "$TMP/entitlements.plist" "$TMP/Payload/UWatchTubeiOS.app"
   codesign --verify --deep --strict "$TMP/Payload/UWatchTubeiOS.app"
   (cd "$TMP" && zip -qr ~/uwatchtube/uwatchtube/ios/UWatchTubeiOS/UWatchTubeiOS-signed.ipa Payload)
   ```
4. Copy the IPA to the live OTA directory and verify:
   ```sh
   cd ~/uwatchtube/uwatchtube
   cp ios/UWatchTubeiOS/UWatchTubeiOS-signed.ipa \
      ~/Applications/uWatchTube/dist-ios/
   curl -s https://your-share.share.zrok.io/api/v1/ios/status
   ```
   The status must show the new build. Install from the app's Install page
   (or the `itms-services` manifest). Keep the previous IPA for rollback.

## 5. Data and media repair

**Detect**

```sh
curl -fsS -X POST https://your-share.share.zrok.io/api/v1/diagnostics/verify-library
```

This logs missing media to `uwatchtube-*.log`; it does **not** re-download.

**Repair one video**

```sh
curl -fsS -X POST https://your-share.share.zrok.io/api/v1/videos/<id>/download
```

Or repair manually (used on 2026-10-31):

```sh
MEDIA=/Volumes/192.0.2.20/mac/uwatchtube
yt-dlp --no-playlist \
  -f 'bv*[ext=mp4][vcodec^=avc1]+ba[ext=m4a]/b[ext=mp4]/bv*+ba/b' \
  --merge-output-format mp4 -o '/tmp/video.%(ext)s' \
  'https://www.youtube.com/watch?v=<youtubeId>'
ffmpeg -y -i /tmp/video.mp4 -c copy -movflags +faststart /tmp/video.fs.mp4
mkdir -p "$MEDIA/<storageKey>/<youtubeId>"
cp /tmp/video.fs.mp4 "$MEDIA/<storageKey>/<youtubeId>/video.mp4"
```

Then verify the stream returns 206. The `DownloadState` in the DB may still say
`Downloaded`; that is fine for playback, but consider queuing the normal
download job so metadata/size are refreshed.

Other data endpoints:

- `GET  /api/v1/diagnostics/storage-audit` — read-only orphan/temp report.
- `POST /api/v1/diagnostics/storage/faststart` — remux job.
- `POST /api/v1/videos/{id}/thumbnail/repair` — thumbnail.
- `POST /api/v1/diagnostics/storage/delete` — **destructive**, requires backup.

## 5b. Media retention (`CleanupMedia`)

Daily job, priority `-20`, dedupe `media-retention:yyyyMMdd`. It is separate
from `Cleanup` and visible in the Jobs page.

Defaults:

- `MediaRetentionDays = 30` (age is `DownloadedAtUtc`; 0 disables)
- `MediaRetentionChannelIds`:
  - `UCM-rVUVha1koyiqgUwm505A` (Rathbone)
  - `UCT4LlKacuIJd0sB-9OtuFDA` (Rathbone, trailing-space channel)
  - `UCWdkdpfxKpfi6aGT8hwFXtA` (The Muslim Skeptic)
- `MediaRetentionDryRun = true`

What it does when armed:

- Selects downloaded videos in the allowlisted channels older than 30 days.
- Skips currently-live videos and videos with any active job.
- Includes partial live captures (explicitly requested).
- Deletes `video.mp4`, thumbnail, and caption files, then deletes the `Video`
  row. Cascades remove playback progress, comments, ad segments, and playlist
  items.
- Nulls `DuplicateOfVideoId` on any dependent rows before deletion.

Preview / run:

```sh
# Dry-run (default): logs what would be removed, deletes nothing.
curl -fsS -X POST https://your-share.share.zrok.io/api/v1/diagnostics/media-retention

# Inspect the job in the UI or logs:
# data/logs/uwatchtube-YYYYMMDD.log  and Jobs -> CleanupMedia -> Logs
```

To arm real deletion, set `MediaRetentionDryRun=false` in Settings (or the
live config/DB), then trigger it or wait for the daily scheduler. Take a SQL
backup first.

Executed on 2026-11-03: **42 rows/files deleted, 23.21 GiB**, 0 skipped,
0 failed; 401 downloaded rows remain. The recent top-13 huge files were not
old enough and remain. A metadata snapshot of the deleted rows is at
`data/media-retention-preview-20261103.json` in the live install.

## 6. Backup / restore

- **Database:** local SQLite at `$APP/data/uwatchtube.db`. `com.uwatchtube.backup`
  (03:30 daily) takes a consistent `sqlite3 .backup` snapshot plus CSV exports and a
  sampled media checksum manifest under `/Volumes/UWatchTubeMedia/media-backups/metadata`
  (30 daily snapshots retained). `scripts/deploy-backend.sh` also snapshots the DB
  into every `uWatchTube-releases/previous-*` before swapping.
- **Media:** NAS `/Volumes/192.0.2.20/mac/uwatchtube` (currently 8.6 TB free).
- **Config/secrets:** live `config/uwatchtube.env`, repo `.env` (dev), and
  `~/Desktop/certs` (signing). Keep them out of git and back them up securely.
- **Restore:** stop `com.uwatchtube.server`, restore the DB, ensure media and
  config are present, start the service, verify health and a 206 stream.

## 7. Incidents

| Symptom | First checks / action |
| --- | --- |
| Local health fails | `launchd-server.err.log`; SQL `nc -z 192.0.2.20 1433`; NAS mount; restart server. |
| Public URL fails | `zrok-launchd.err.log`; `data/zrok-url.txt`; restart `com.uwatchtube.zrok`; verify public health. Do not use the dead cloudflared URL. |
| Video 404 / won't play | Check `HEAD /stream` (404 = media missing) and DB `DownloadState`; queue `/download` or repair manually; confirm iOS primary/active and build 34+. |
| OTA install fails | Check `security find-identity`, profile/identity match, build number bump, IPA in live `dist-ios`, `/api/v1/ios/status`, public manifest URL. |
| Disk low | Truncate/rotate `launchd-server.out.log` (was ~4.1 GB); check root `df -h`; media is on NAS. |
| Jobs stuck | Restart server: `StartupRecoveryService` marks Running as Interrupted and requeues; use Jobs UI retry; check dedupe keys. |
| SQL/NAS outage | Server waits for SQL at start; downloads/playback need the NAS. Health may still return 200 if SQL is reachable. |
| Tunnel flapping | Watchdog restarts zrok; consider a more stable tunnel/VPN. |

## 8. Security notes

- **No authentication.** The zrok URL is public to anyone who has it. Do not
  share it; prefer VPN/Tailscale or an auth proxy if exposing beyond yourself.
- **Opencode is shell-equivalent.** `/api/v1/opencode` runs `opencode run` in
  this repo as the Mac user. The token is the only boundary; it can be sent in
  a query string for SSE (log-leak risk). Disable/rotate it when not in use.
- **Rotate the YouTube API key.** The README contained a live-looking key and
  was redacted on 2026-11-01; the value remains in git history. Rotate it and
  update the live config.
- Never paste `.env`, `config/uwatchtube.env`, certs, or tokens into chat,
  tickets, or logs.
