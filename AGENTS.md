# AGENTS.md

Handover map for uWatchTube. Read this and `docs/RUNBOOK.md` before changing
the running system. Prefer the repo, the deployed files, and the live services
over prose; the README is feature-oriented and partly stale.

Last verified: **2026-11-03** on the live Mac mini.
Verified then: backend build 0 errors, API tests 99/99, web typecheck clean,
iOS build 34 signed, local + public health 200, 401/401 downloaded media
present (after the 2026-11-03 retention run).

## What this is

Single-user, self-hosted personal YouTube library:

- ASP.NET Core 10 API + background workers + React 19/Vite SPA served from the
  same process on `:8080`.
- Native SwiftUI iOS app in `ios/UWatchTubeiOS`.
- The runtime database is local SQLite (`data/uwatchtube.db`). The SQL Server host
  was decommissioned on 2026-12-10; SQL Server support remains in code only.
- Media lives in an APFS sparsebundle on the external `macext` drive; DB stores
  relative paths.
- Public access is a reserved zrok share; macOS `launchd` keeps the server,
  tunnel, NAS mount, and watchdog alive.

## Live topology

| Thing | Value |
| --- | --- |
| Source repo | `~/uwatchtube/uwatchtube` |
| Live install | `~/Applications/uWatchTube` (binaries, config, data, dist-ios) |
| Live config | `~/Applications/uWatchTube/config/uwatchtube.env` (mode 600) |
| Dev config | repo `.env` (gitignored) |
| Database | `~/Applications/uWatchTube/data/uwatchtube.db` (SQLite) |
| Media root | `/Volumes/UWatchTubeMedia/media` (APFS image `/Volumes/macext/uwatchtube/UWatchTubeMedia.sparsebundle`, 300 GiB sparse) |
| Local URL | `http://127.0.0.1:8080` / `http://192.0.2.10:8080` |
| Public URL | `https://your-share.share.zrok.io` |
| OTA IPA | `~/Applications/uWatchTube/dist-ios/UWatchTubeiOS-signed.ipa` |
| Logs | `~/Applications/uWatchTube/data/logs` |
| Services | `com.uwatchtube.{server,zrok,watchdog}` + `local.macext.uwatchtube-media-mount` in `~/Library/LaunchAgents` (`com.uwatchtube.nas-mount` is retired) |
| iOS project | `ios/UWatchTubeiOS/UWatchTubeiOS.xcodeproj` |

The Mac is the only app host. Media sits on the encrypted `macext` image and the
database is local, so there is no external dependency left besides YouTube.

## Runtime model

- `UWatchTube.Api` binds `0.0.0.0:8080`, applies EF migrations on startup, then
  starts hosted services in the same process:
  - `StartupRecoveryService` (interrupted jobs)
  - `ScanSchedulerService` (channel scans)
  - `LiveMonitorSchedulerService` (live probing)
  - `JobWorkerService` (download/live/general pools)
  - `CleanupSchedulerService` (temp/log cleanup + backfills)
- Video lifecycle: scheduled broadcasts are discovered before they air with a
  zero duration and are **not** short videos. `VideoLifecyclePolicy` (domain)
  classifies scheduled/live/completed-replay/replay-pending/published/unavailable
  with explicit download outcomes; `VideoLifecycleReconciler` (infrastructure)
  refreshes unresolved videos on every channel scan and every 5 minutes (batched,
  persisted `NextMetadataRefreshAtUtc` backoff, bounded attempts) and enqueues
  through the normal dedupe keys. `MonitorLive=false` still downloads completed
  replays; it only disables recording on air.
- Durable jobs live in the database (`EfJobQueue`, `UPDLOCK/READPAST` on SQL Server); job types
  are in `src/UWatchTube.Domain/Enums.cs`. The daily `CleanupMedia` job handles
  the channel-scoped 30-day media retention; it is separate from `Cleanup`.
- The React SPA is served from `wwwroot` with `MapFallbackToFile`; `wwwroot`
  is generated and gitignored.
- iOS server strategy: zrok primary, home LAN fallback. Playback now tries the
  tunnel URL first and switches base on item failure before marking a video
  unplayable (build 34).
- **There is no app authentication.** The zrok URL exposes the library,
  mutations, diagnostics, storage actions, and the opencode shell. The
  opencode token is the only gate on that one feature, and it is
  shell-equivalent access.

## Build / test

```sh
# Backend build
dotnet build UWatchTube.slnx -c Release

# Fast backend tests (safe, SQLite-backed API tests)
dotnet test tests/UWatchTube.ApiTests/UWatchTube.ApiTests.csproj -c Release --no-build

# Web
cd src/UWatchTube.Web
npm ci
npm run typecheck
npm run build

# iOS (unsigned device build)
xcodebuild -project ios/UWatchTubeiOS/UWatchTubeiOS.xcodeproj \
  -target UWatchTubeiOS -configuration Release -sdk iphoneos \
  CODE_SIGNING_ALLOWED=NO build
```

`./scripts/test.sh` is the full gate, but it is **not safe to run as-is while
the production server is on `:8080`**. Its first Playwright suite starts Vite
on `:5199` with the default proxy to `localhost:8080`; if the live server is
up, those tests hit production. `scripts/publish.sh` also runs `test.sh` unless
you pass `--skip-tests`. Use the fast subset above, or run the full gate with
the live server stopped / a test backend on a separate port. `real-e2e.sh` and
`smoke-prod.sh` are safe: they require a dedicated `TEST_SQLSERVER_CONNECTION_STRING`
and use their own ports/processes.

Integration tests self-skip without `TEST_SQLSERVER_CONNECTION_STRING`; never
point that variable at the real `uwatchtube` database.

## Deploy

Never hand-edit binaries in `~/Applications/uWatchTube`. Build from
the repo and redeploy. Full commands are in `docs/RUNBOOK.md`.

- Backend/web: build web -> copy `dist/*` to `src/UWatchTube.Api/wwwroot` ->
  `dotnet publish` self-contained `osx-arm64` -> `rsync --delete` into the live
  install excluding `data/`, `config/`, `dist-ios/` -> restart
  `com.uwatchtube.server`.
- Migrations auto-apply on startup and are forward-only. Take a SQL backup
  before schema-affecting work. Do not roll code back across a migration
  without restoring the database.
- iOS: bump `CURRENT_PROJECT_VERSION` in **both** build configurations in
  `project.pbxproj`, build Release, sign with the local distribution identity
  and provisioning profile, zip, copy to live `dist-ios/`, then verify
  `/api/v1/ios/status` shows the new build. The certs/profile live under
  `~/Desktop/certs` and are **not** in git.
- Do not commit `.env`, `config/uwatchtube.env`, certs/P12/mobileprovision,
  IPAs, `wwwroot`, or build output.

## Hard rules

1. Never print or commit secrets (YouTube key, SQL password, opencode token,
   cert passwords, signing keys). Use masked values.
2. Back up SQL Server and know the rollback path before destructive data work
   (`POST /api/v1/diagnostics/storage/delete`, `deleteMedia=true`, manual SQL).
3. Never run a second app instance against the same database.
4. Keep changes small; build and test before deploy; verify health, a real
   stream range, and OTA after deploy.
5. Do not run `scripts/test.sh` or `scripts/publish.sh` against the live
   `:8080` server unless you intentionally accept production E2E traffic.
6. Treat the zrok URL as public. Do not add endpoints that assume privacy.
7. Do not trust old docs: `README.md` still contains Windows/PowerShell
   deployment paths; the runbook is authoritative for the Mac.

## Key files

- API: `src/UWatchTube.Api/Program.cs`, `VideosController.cs`,
  `ChannelsController.cs`, `MiscControllers.cs`, `IosDistController.cs`,
  `OpencodeController.cs`, `Dtos.cs`, `ErrorMiddleware.cs`.
- Domain: `UWatchTubeOptions.cs`, `Enums.cs` (`JobType`), `Entities.cs`,
  `AdSegmentMath.cs`.
- Infrastructure: `Workers.cs` (job dispatch), `HostedServices.cs`
  (schedulers), `EfJobQueue.cs`, `MediaServices.cs` (yt-dlp/ffmpeg/Whisper),
  `UWatchTubeDbContext.cs`, `Migrations/`.
- Web: `src/UWatchTube.Web/src/routes.tsx`, `src/api`, `src/features/*`.
- iOS: `APIClient.swift` (base/fallback), `PlayerManager.swift` (playback),
  `ChannelsSettingsView.swift` (server settings), `UWatchTubeApp.swift`,
  `Info.plist` (ATS arbitrary loads, background audio).
- Ops: `scripts/macos/*.sh`, `scripts/macos/*.plist`, `scripts/publish.sh`,
  `scripts/test.sh`, `docs/RUNBOOK.md`.

## Known risks and open issues

- **Public, unauthenticated surface.** zrok exposes all API mutations and
  diagnostics. `/api/v1/opencode` is token-gated but runs
  `opencode run` in this repo as the Mac user; the token can also be passed in
  a query string for SSE, which can leak into logs. Prefer VPN/Tailscale,
  reverse-proxy auth, or disabling opencode when not needed.
- **README secret leak (fixed in tree, still in git history).** A live-looking
  YouTube API key was committed in `README.md`; it was redacted on 2026-11-01.
  Rotate the key in Google Cloud and update the live config. Do not rely on
  the redaction alone.
- **Media/DB drift.** `DownloadState=Downloaded` can outlive the file on the
  NAS. Two videos were missing on 2026-10-31 and were re-downloaded; a full
  scan of 443 downloaded rows on 2026-11-03 found 0 missing. `VerifyLibrary` only logs
  missing media and queues thumbnail repairs; it does **not** re-download
  video. Repair with `POST /api/v1/videos/{id}/download` or a manual yt-dlp +
  faststart copy. `CleanupMedia` implements the 30-day, channel-allowlisted
  row+media deletion; on 2026-11-03 it deleted 42 rows/files (23.21 GiB), leaving
  401 downloaded rows. It defaults to **dry-run**, but the live setting is now
  `false`. See `docs/RUNBOOK.md` §5b.
- **Log growth.** `data/logs/launchd-server.out.log` was ~4.1 GB on a 228 GB
  root with ~13 GB free. It duplicates Serilog output; rotate/truncate it and
  consider sending stdout to `/dev/null`.
- **Tunnel flakiness.** The zrok public URL has periodic health failures; the
  watchdog restarts it. Keep the iOS primary/fallback settings correct and
  check the public health endpoint after restarts.
- **Single host / single NAS.** NAS mount credentials come from the login
  keychain; a sudoers rule allows the one `/Volumes` mkdir. A NAS or SQL
  outage stops downloads/playback even though the API health may stay up.
- **Ad-segment feature caveats (verified in code, not re-tested).**
  `AdSegmentsEnabled` is not in the settings allowlist and is not merged from
  the DB, so the UI toggle is inert. In `PlayerManager.checkSkip`, a segment
  starting at 0 never triggers, a manual forward seek into a segment is
  treated as a natural crossing, and `defer` overwrites the post-seek
  `lastSkipPos`. Do not assume the commit message describes current behavior.
- **OTA signing is local.** The provisioning profile and P12 live under
  `~/Desktop/certs`; the identity must be in the login keychain. If signing
  fails, check `security find-identity -v -p codesigning` before changing code.
- **Unit suite has 4 known live-finalization failures.** At HEAD,
  `PipelineOrderingTests` fails 4/5 (RecordLiveStream finalization) independently
  of the retention work. API tests (99/99) and web tests (76/76) pass; do not
  treat the full unit suite as green until that is investigated.
- **Generated assets.** `src/UWatchTube.Api/wwwroot` is gitignored and rebuilt;
  a backend-only deploy without rebuilding web can serve stale UI.
- **Interval agents look stopped.** `launchctl print` normally shows
  `nas-mount` and `watchdog` as `not running` between their 30-minute and
  5-minute runs. That is not a failure by itself.
