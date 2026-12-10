# uWatchTube

> Operators: start with `AGENTS.md` and `docs/RUNBOOK.md`. This README is
> feature-oriented and partly Windows-centric; the live host is macOS/launchd
> behind a zrok tunnel.

Private self-hosted personal media app: monitors YouTube channels, auto-downloads new uploads, records livestreams, detects duplicates via captions, and serves a YouTube-style library over one HTTP port with a React frontend, a REST API, and a native SwiftUI iOS app.

## What it does

- Subscribe via channel ID / @handle / URL; resolves canonical ID + uploads playlist.
- Scans every 4h (configurable) with catch-up after downtime; idempotent; paginates if many videos appeared.
- Downloads MP4/H.264+AAC (transcodes only when ffprobe says needed) to `<MediaRoot>/<channelStorageKey>/<videoId>/video.mp4`; `MediaRoot`/`TempRoot` are configurable.
- Thumbnails stored locally; captions (manual > auto, English v1) stored as VTT + normalized text + SHA256 + MinHash (5-word shingles, 128 comps, 5% edge trim).
- Duplicate detection same-channel only: exact hash → Duplicate 1.0; else MinHash similarity ≥0.90 Duplicate, ≥0.80 PossibleDuplicate.
- Live monitor every 5m (configurable); `record-live:{youtubeId}` dedupe; recorder uses `--live-from-start`; heartbeat + restart recovery.
- Durable job queue (`EfJobQueue`: atomic claim, dedupe-safe enqueue); retries with exponential backoff; cancel/retry from UI.
- Streaming with HTTP Range (`Accept-Ranges`, 206, HEAD); server-side watch progress (90% threshold) shared by web + future iOS.
- Dashboard, Library (filters/search/pagination), Player (resume + throttled progress), Channels, Jobs (live refresh + logs), Settings, Diagnostics.
- Single origin: ASP.NET serves `wwwroot` React build on `0.0.0.0:8080` for LAN.
- Native SwiftUI iOS client (library, player with 1×/1.5×/2×/3× speed, resume, autoplay, OTA install).

## Architecture

Modular monolith (one process):

- `UWatchTube.Domain` — entities, enums, pure logic (resolver, storage paths, retry, schedule, transcript, MinHash, compatibility, options).
- `UWatchTube.Application` — `IYouTubeApiClient`, `IYtDlpService`, `IFfmpegService`, `ITranscriptProvider`, `IDuplicateDetector`, `IAiService` (stub), `IStorageService`, `ISettingsService`, `IJobQueue`, `IToolDiscovery`.
- `UWatchTube.Infrastructure` — EF Core (runtime database is a local SQLite file; SQL Server is supported via `DatabaseProvider=SqlServer`), `EfJobQueue` (atomic claim, dedupe-safe enqueue), `StorageService`, `SettingsService`, `ToolDiscovery`, `YtDlpService` (`ProcessStartInfo.ArgumentList`, `--dump-json`/`-J`/`--progress-template`/`--newline`), `FfmpegService`, `YouTubeApiClient` (uploads playlist, batched `videos.list`), `DuplicateDetector`, `CaptionProcessor`, `ChannelScanner`, `JobDispatcher`, hosted `ScanScheduler`/`LiveMonitor`/`JobWorker`/`Cleanup`/`Recovery`.
- `UWatchTube.Api` — `/api/v1` JSON camelCase UTC, OpenAPI at `/openapi/v1.json`, `ErrorMiddleware` (`{code,message,details,traceId}`), static hosting.
- `UWatchTube.Web` — React 19 + TS + Vite 8 + Redux Toolkit + RTK Query + Router + Vitest + Playwright.

Storage is relative (`UCx/vid/video.mp4`); `StorageService.ToAbsolute` resolves against current `MediaRoot`. Copy the folder + DB to another PC/Mac and it works — no absolute dev paths in code or DB.

## Requirements

- .NET 10 SDK, Node 20+, ffmpeg/ffprobe, yt-dlp, Microsoft SQL Server (LAN).
- Docker optional for app + SQL Server 2025 Developer (x64).

## SQL Server setup

Microsoft SQL Server is the runtime database for every deployment
(Windows, Mac, dev). There is no SQLite runtime mode.

```powershell
# Docker (x64)
$env:MSSQL_SA_PASSWORD="UWatchTube!Strong1"
docker compose up -d db
# Connection string:
# Server=localhost,1433;Database=UWatchTube;User Id=sa;Password=UWatchTube!Strong1;TrustServerCertificate=True
```

Or use the existing LAN SQL Server. Set:

```powershell
$env:SQLSERVER_CONNECTION_STRING="Server=...;Database=UWatchTube;..."
# Or in appsettings.json UWatchTube:SqlServerConnectionString (DatabaseProvider=SqlServer)
```

If SQL Server is unreachable the app fails fast with a clear error instead of
silently using a different database. Integration/E2E tests require
`TEST_SQLSERVER_CONNECTION_STRING` pointing at a DEDICATED test database
(e.g. `uwatchtube_test`); they refuse any other catalog and otherwise skip
(no silent SQLite substitute for SQL Server behavior).

Migrations auto-apply on startup; failure logs and terminates rather than running on incompatible schema.

## YouTube API key

Set the key in `.env` (gitignored, not committed) for development, or in the deployed install's `config/uwatchtube.env`:

```
YOUTUBE_API_KEY=<your-key>
```

App reads `YOUTUBE_API_KEY` or `UWatchTube__YouTubeApiKey` or `UWatchTube:YouTubeApiKey`. Never returned by `/api/v1/settings` or `/diagnostics` (masked). See `.env.example`.

## yt-dlp / ffmpeg setup

```powershell
./scripts/bootstrap-tools.ps1
# or
yt-dlp --version; ffmpeg -version; ffprobe -version
```

Discovery: explicit `YtDlpPath/FfmpegPath/FfprobePath` → `./tools` → `PATH`. Missing tools: API/UI still start; downloads pause; Diagnostics shows MISSING.

## Development startup

```powershell
./scripts/dev.ps1        # backend on http://0.0.0.0:8080 (reads .env)
# Frontend dev (optional proxy to :8080):
cd src/UWatchTube.Web; npm install; npm run dev  # :5173
```

## Docker startup

```powershell
docker compose up --build
# App: http://localhost:8080  DB: localhost,1433
```

Apple Silicon: SQL images are x86-64. See `docker-compose.override.example.yml` (`platform: linux/amd64` emulation) or point `SQLSERVER_CONNECTION_STRING` to an external x64 SQL Server.

## Native startup

```powershell
./scripts/build.ps1
./scripts/publish.ps1 -OutDir publish
dotnet publish/src/UWatchTube.Api.dll  # serves API + wwwroot on :8080
# Self-contained:
./scripts/publish.ps1 -Runtime win-x64
./scripts/publish.ps1 -Runtime osx-arm64
./scripts/publish.ps1 -Runtime linux-x64
```

## Windows / macOS deployment

The database stays Microsoft SQL Server on the LAN for every deployment.
Portable bundles contain the app + media, never a replacement database.

```powershell
./scripts/publish.ps1 -All   # dist/uwatchtube-win-x64, -osx-arm64, -osx-x64
```

- Windows: copy `dist/uwatchtube-win-x64` to the new PC, copy `config/uwatchtube.env.example` to `config/uwatchtube.env` and set `SQLSERVER_CONNECTION_STRING` (same LAN SQL Server) + `YOUTUBE_API_KEY`, copy the media folder alongside if moving the server, run `tools/bootstrap-tools.ps1` if needed, then `run.ps1`. Open `http://localhost:8080`.
- macOS (Apple Silicon): same with `dist/uwatchtube-osx-arm64` (`chmod +x run.sh tools/bootstrap-tools.sh` first), then `./run.sh`.
- macOS (Intel): same with `dist/uwatchtube-osx-x64`.
- No Node.js, npm, or installed .NET needed on the destination machine.
- Keep `data/media`, `data/temp`, `data/logs` with the app folder. Media paths in SQL Server are relative, so the copied media resolves correctly.

## Moving the server to another machine

1. Stop uWatchTube on the original machine.
2. Copy the deployment folder (and the media folder if stored separately).
3. Start with `run.ps1` / `./run.sh` on the destination machine.
4. The destination connects to the SAME LAN SQL Server; no database export/import is needed.

Run only one server instance against the database at a time.

## Remote access (zrok / tunnels)

```powershell
./scripts/zrok-share.ps1          # serves http://localhost:8080 publicly via zrok
./scripts/tunnel-smoke.ps1 -PublicBaseUrl https://xyz.zrok.io
```

```sh
./scripts/zrok-share.sh 8080
./scripts/tunnel-smoke.sh https://xyz.zrok.io
```

The tunnel smoke test checks `/`, health, channels, videos, thumbnail MIME, and `Range: bytes=0-65535` → `206 Partial Content` with valid `Content-Range`.

## LAN access

Binds `0.0.0.0:8080` by default (`UWatchTube:HttpPort` / `ASPNETCORE_URLS`). Frontend uses relative `/api/v1`, so `http://192.168.1.50:8080` works from phones/tablets. No auth yet (single user); middleware boundaries kept for future auth.

## Changing media folder

Set `UWatchTube:MediaRoot` or `UWATCHTUBE_MEDIA_ROOT` to absolute or content-root-relative path. DB stores relative paths; moving the folder + updating config preserves library. `TempRoot` and `LogsRoot` similarly.

## Adding channels

Channels → input ID/handle/URL → Add. The Channels page lists active subscriptions. Baseline established; if `InitialBackfillCount=0` history is baseline only (no auto-download). Use “Download latest now” (add checkbox) to persist + download the newest upload immediately, or “Backfill N”. Scan now / Enable / Disable / toggles / Unsubscribe (stops monitoring, hides the subscription, preserves videos and metadata; `deleteMedia=true` fully removes).

## Changing scan interval

Settings → `ScanIntervalHours` → Save. Scheduler re-reads every minute, no reinstall. Same for live interval, concurrencies, thresholds, retention, backfill.

## Live recording

Channels with MonitorLive are probed every 5m via yt-dlp live endpoint. On live: single `RecordLiveStream` (`--live-from-start`, priority 100) runs until stream ends, heartbeats, then finalizes to standard `video.mp4` + thumbnail/captions/duplicate. Restart while recording: probe still-live → resume; else final download attempt.

## Duplicate detection

Same-channel only, length ratio ≥0.60 prefilter, exact SHA256 then MinHash. Thresholds configurable. UI shows `DUPLICATE 94% match with "Original"` + link; duplicates hidden from default unwatched but browsable via filter.

## API documentation

- OpenAPI: `/openapi/v1.json` (Scalar/Swagger in Development).
- Base `/api/v1`: `/channels`, `/videos` (filters: `page,pageSize,channelId,search,publishedFrom/To,downloadedFrom/To,watched,duplicateState,videoType,hasCaptions,minimumViews/Likes,sort,direction`), `/videos/{id}/stream` (Range), `/thumbnail`, `/captions`, `/progress` (PUT `{positionSeconds,durationSeconds}`), `/jobs` (`/cancel`, `/retry`, `/logs`), `/dashboard`, `/settings`, `/health`, `/diagnostics`.
- Errors: `{code,message,details,traceId}` with correct status; never absolute paths or keys.

## Running tests

```powershell
./scripts/test.ps1   # restore, build, unit, SQL Server integration, API, frontend, Playwright, real E2E, prod smoke
```

`TEST_SQLSERVER_CONNECTION_STRING` must point at a DEDICATED test database
(e.g. `uwatchtube_test`); tests refuse to run against anything else and never
touch the real `uwatchtube` database. Backend uses deterministic fakes for
yt-dlp/YouTube; no real YouTube calls in automated tests. Real E2E
(`scripts/real-e2e.ps1`) starts ASP.NET Core + Vite against the test database
with zero API mocks. iPhone background-playback manual steps:
`docs/IOS_PLAYBACK_TEST.md` (not physically tested yet).

## Backup / Restore

Backup the SQL Server database (SQL backup) + `data/media/` + the live `config/uwatchtube.env` (or dev `.env`) + the signing assets under `~/Desktop/certs`. The app server itself is disposable: redeploy from `dist/` and point at the same LAN SQL Server. Relative paths keep DB portable.

## Troubleshooting

- `DatabaseMigration` failure on startup: check connection string, SQL reachable, see `data/logs/`.
- `ToolMissing`: install yt-dlp/ffmpeg or set paths; Diagnostics shows versions.
- `video_file_missing`: file moved manually; VerifyLibrary job logs it; re-download or retry job.
- `DiskLow`: free space; Diagnostics shows free bytes.
- Jobs stuck Running after crash: auto-marked Interrupted on startup and requeued (live gets special recovery).
- Port in use: change `HttpPort` or `ASPNETCORE_URLS`.

## Startup command

```powershell
dotnet src/UWatchTube.Api/bin/Release/net10.0/UWatchTube.Api.dll
# or
./scripts/dev.ps1
# Docker:
docker compose up --build
```

README location: `uwatchtube/README.md`.
