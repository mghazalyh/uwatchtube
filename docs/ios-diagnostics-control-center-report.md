# iOS Diagnostics Control Center — Implementation Report

Date: 2026-11-12 UTC · Backend release `20261112T181316Z` · iOS 1.1 (43)

## A. Files changed

Backend
- `src/UWatchTube.Infrastructure/StorageSettingsTools.cs` — tool discovery is now cached (`LastRefreshedAt/Attempt/Error`, single-flight, last-known-good preserved); `EnsureFreshAsync`.
- `src/UWatchTube.Infrastructure/ToolWarmupService.cs` (new) — refresh at startup + every 30 min, off the request path.
- `src/UWatchTube.Infrastructure/MediaAvailabilityCache.cs` (new) — background media/thumbnail counts (10 min) so GETs never stat the NAS.
- `src/UWatchTube.Infrastructure/StorageRecoveryVerifier.cs` — `ProbeNowAsync` for on-demand verification; returns results.
- `src/UWatchTube.Infrastructure/Workers.cs` — `StorageAudit` job handler (bounded, read-only, progress every 200 files, JSON summary + SystemEvent).
- `src/UWatchTube.Domain/Enums.cs` — `JobType.StorageAudit = 16`.
- `src/UWatchTube.Api/MiscControllers.cs` — fast endpoints, actions, audit endpoints, cached legacy diagnostics, portable ordering (SQLite), verify-library returns active job id, INFO test alert.
- `src/UWatchTube.Api/Program.cs` — warmup/cache/verifier registration; `--db-selftest` (deployment gate).
- `src/UWatchTube.Api/Dtos.cs`, `VideosController.cs`, storage health abstractions/service — prior self-heal work reused.

iOS
- `ManageViews.swift` — new Diagnostics control center (view + `@MainActor` model), old blocking view removed.
- `Models2.swift` — typed DTOs: fast/storage/alerts/recovery/jobs/audit/probe/actions.
- `APIClient.swift` — typed diagnostics methods, 10–20 s timeouts for light requests, `sendDecode`.
- `PlayerViews.swift` — “View storage status” link from the NAS-outage state.

Ops/tests/web
- `scripts/macos/alert.sh` — INFO/test alerts no longer create an active incident marker.
- `tests/UWatchTube.ApiTests/DiagnosticsApiTests.cs` (new, 7 tests); test DB switched to file-backed SQLite; opencode persistence test made deterministic.
- `src/UWatchTube.Web/src/api/types.ts`, `DiagnosticsPage.tsx` — verification/degraded fields.

## B. Diagnostics performance (measured, localhost)

| Endpoint | Before | After |
|---|---|---|
| `GET /api/v1/diagnostics` (legacy) | ~8 s (tool spawns), 20 s under SMB stat load | **0.15–0.23 s** |
| `GET /diagnostics/fast` | n/a | **0.046–0.12 s** |
| `GET /diagnostics/storage` | n/a | **0.016–0.04 s** |
| `GET /diagnostics/alerts` | n/a | **0.001–0.014 s** |
| `GET /diagnostics/recovery` | n/a | **0.02–0.06 s** |
| `GET /diagnostics/jobs/summary` | n/a | **0.09–0.17 s** |
| Tool discovery on GET | yes | **none** (log count unchanged across requests) |
| Full audit | synchronous, minutes | **background job**, 105 s, progress every 200 files |

## C. Self-heal integration

- Storage state source: `IStorageHealth` (mount + sentinel + TCP 445 + verifier), same state machine used by streaming/downloads/monitor.
- Recovery action: `POST /diagnostics/storage/recover` → `RequestRecovery`, 15 s debounce, no-op when Healthy+Verified.
- Verification action: `POST /diagnostics/storage/probe` → real synthetic Range test. Live result: **206, 2 bytes of 71,006,201, 523 ms, verified=true**.
- Alerts: `GET /diagnostics/alerts` reads the real alert state/log; `POST .../alerts/test` runs the real transport (ntfy HTTP 200, delivered=true), INFO test creates no incident; second call within 30 s → **429**.
- Recovery history: `GET /diagnostics/recovery` from `SystemEvents` pages of 20; current total 82.
- Jobs: `GET /diagnostics/jobs/summary`, latest VerifyLibrary (Succeeded, 22.7 s) and StorageAudit (Succeeded, 105.7 s).
- Storage audit: 1,851 files / 647 dirs, 1 orphan, 0 missing, 1 zero-byte/invalid artifact; storage never modified.

## D. iOS implementation

- Independent per-section loading (`fast`, `storage`, `alerts`, `recovery`, `jobs`) with per-section errors and retry; partial data preserved.
- 10 s timeouts for light calls, 20 s for probe/test-alert; cancellation on disappear/background via `scenePhase`.
- Stale handling: `isStale`/`snapshotAgeSeconds` shown; cached data labelled with last-update time.
- Polling: 5 s only while recovering/degraded/job running, otherwise 20 s idle checks; stops on disappear/background; generation counter prevents out-of-order overwrites.
- Actions: recovery, verification, verify library, audit, test alert; job polling with terminal-state detection; results shown in cards.
- Navigation: player outage card → “View storage status” → Diagnostics (storage section). Existing Settings→Diagnostics kept.
- Offline/backend-down: “Backend unreachable”; last known data retained; no false Healthy claim.

## E. End-to-end actions (live)

| Action | Result |
|---|---|
| Attempt recovery | `requested=false, alreadyHealthy=true` (correct no-op) |
| Run verification | 206, verified=true, 523 ms |
| Verify library | job id returned (including when already active); Succeeded in 22.7 s; media missing 0 |
| Full audit | Succeeded in 105.7 s; progress visible; summary persisted and served |
| Send test alert | delivered=true (ntfy 200); no active incident; rate limit verified (429) |

## F. Tests and builds

- Backend tests: **130/130** (was 123; +7 diagnostics tests).
- Backend Release publish/deploy: success; SqlClient hash verified; staged DB selftest `DB_OK`; smoke Range 206.
- Web `tsc --noEmit`: pass.
- iOS Debug simulator: pass. iOS Release simulator: pass. iOS device Release: pass; signed IPA **1.1 (43)** deployed to OTA.
- iOS automated tests: none exist in the project; no simulator UI automation run.
- Physical device: **not tested** (no device attached).

## G. Remaining issues / limitations

1. Diagnostics endpoints inherit the app's existing (unauthenticated) API surface; no new auth scheme was invented. Actions are rate-limited/debounced but are reachable by anyone who can reach the API.
2. iOS UI behavior was compiled and reasoned over, but not exercised in a simulator/device session; server/SDK integration is verified.
3. `failedJobs=117` in the summary are historical (pre-existing 403/private-video failures), not current.
4. Audit reports 1 zero-byte/invalid artifact; not identified/deleted (read-only audit).
5. Full audit still takes ~105 s on this NAS; it is fully asynchronous and non-blocking, but its `directoriesScanned` walk is sequential.
6. The legacy `/diagnostics` file counts come from a 10-minute background cache; immediately after a restart they can briefly report the previous/zero state until the first refresh completes.
