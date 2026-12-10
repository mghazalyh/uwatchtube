# uWatchTube Storage Auto-Healing Hardening — Engineering Report

Date: 2026-11-12 (UTC) · Host: Mac mini (192.0.2.10) · NAS: DESKTOP-HB9OSHS (192.0.2.20)

## A. Confirmed root causes

1. **Local fallback on mount loss.** The old storage service called `Directory.CreateDirectory(MediaRoot)` unconditionally. When the SMB mount vanished, the mountpoint became a plain directory on the boot disk and downloads wrote there. Fixed earlier; verified again this run.
2. **Silent recovery failure due to log ownership.** Recovery ran as `zali`, but `media-recovery.log` was root-owned (644); the shell redirection failed, so the recovery command never executed after restore. The five stranded files were only recovered manually. Fixed: recovery owns its logging, falls back to a writable filename, and the supervisor no longer redirects into a shared root-owned file.
3. **Only the newest quarantine batch was recovered.** `.last` pointed at an empty `.temp`-only batch, masking the real media batch. Fixed: every quarantine batch is scanned; verified batches get a marker.
4. **Deployment permission bug (found this run).** `rsync -a` of a `mktemp -d` staging root set `~/Applications/uWatchTube` to `root:wheel 700`. launchd (user zali) could not `cd`/exec, producing `EX_CONFIG` and failed health checks. Fixed in `deploy-backend.sh` (chown/chmod after swap and rollback) and the live directory was repaired.
5. **Test-suite flakiness masked deploy failures.** Shared single `SqliteConnection` + background hosts caused `database is locked`; `OpencodeShellTests` raced state persistence. Fixed with file-backed SQLite for tests and a bounded persistence wait. 6 consecutive full-suite runs passed.
6. **Health smoke timed out too aggressively.** `curl -m 3` failed during warm-up while diagnostics succeeded (8 s). Relaxed to 15 s with more attempts.

## B. Current architecture

Windows NAS (`LanmanServer`, shares `D` → `D:\`, `mac` → `D:\mac`) → SMB 3.1.1 → macOS mount `//nas.local/Share` at `/Volumes/192.0.2.20` → media root `/Volumes/192.0.2.20/mac/uwatchtube` (sentinel `.uwatchtube-root-id`).

Mac supervisors:
- `com.uwatchtube.nas-mount` → `mount-nas.sh` (SMB 445 probe, indefinite backoff, stale-mount quarantine, all-batch recovery, heartbeat).
- `com.uwatchtube.storage-monitor` (60 s) → alerts/digest + supervisor liveness/heartbeat (independent of the backend).
- `com.uwatchtube.watchdog` (5 min) → backend/zrok process supervision; now also restarts a stalled storage monitor.
- `com.uwatchtube.backup` (03:30) → metadata snapshot + sampled media hashes.
- Backend (`com.uwatchtube.server`): storage health state machine, fail-closed writes, `StorageRecoveryVerifier`, job deferral/wake, 503/404/206 semantics, diagnostics.

## C. Changed/created files

Backend: `StorageHealthAbstractions.cs` (states incl. `Degraded`, verification snapshot), `StorageHealthService.cs` (identity, sentinel, degraded overlay, recovery signal), `StorageRecoveryVerifier.cs` (post-restore synthetic Range test + VerifyLibrary enqueue + events), `StorageSettingsTools.cs`, `Workers.cs`, `EfJobQueue.cs`, `ServiceAbstractions.cs`, `VideosController.cs`, `MiscControllers.cs`, `Dtos.cs`, `Program.cs` (`--db-selftest`, verifier registration), `UWatchTubeOptions.cs`.

Scripts: `mount-nas.sh`, `recover-local-media.sh`, `watch-stack.sh`, `alert.sh`, `storage-monitor.sh`, `_diag_snapshot.py`, `backup-metadata.sh`, `deploy-backend.sh`, `scripts/windows/nas-watchdog.ps1`, `scripts/windows/install-nas-watchdog.ps1`.

Tests: `StorageHealthTests.cs` (10 storage tests incl. Degraded), file-backed test DB in `ApiTests.cs`, deterministic opencode state wait, fake queue `DeferAsync`.

Web: `types.ts`, `DiagnosticsPage.tsx` (storage verification/degraded fields).
iOS: `Models.swift`, `PlayerManager.swift`, `PlayerViews.swift`, `LibraryView.swift` (availability, 503/404 classification, foreground refresh), build 42.
LaunchAgents: `com.uwatchtube.nas-mount` (KeepAlive), `com.uwatchtube.storage-monitor`, `com.uwatchtube.backup`.

## D. State machine

`UNKNOWN → NAS_UNREACHABLE/SMB_REACHABLE/AUTHENTICATION_FAILED/SHARE_UNAVAILABLE/MOUNT_MISSING/MOUNT_INVALID → MOUNTED_UNVERIFIED → STORAGE_READY → RECOVERY_RUNNING → INTEGRITY_VERIFYING → HEALTHY`; failures → `DEGRADED`, `IDENTITY_MISMATCH`, `INSUFFICIENT_SPACE`, `RECOVERY_FAILED`. Only `Healthy` permits writes; `Healthy|Degraded` permits reads (streaming). A synthetic 206 is required for `storageVerified`; a failure moves to `Degraded` (writes blocked, reads allowed) until a later verification passes.

## E. Windows changes

**Deployed to the share (not installed):** `D:\mac\uwatchtube\windows\{nas-watchdog.ps1, install-nas-watchdog.ps1, README.txt}` (SHA-256 in the manifest below).

**Could not install remotely.** Evidence: SSH 22 accepts only `publickey,keyboard-interactive`; password auth for `gazza`/`DESKTOP-HB9OSHS\gazza` was rejected; WinRM 5985/5986 closed; only RDP 3389 is open, and RDP GUI cannot be driven from this shell.

**Required one-time action (elevated PowerShell via RDP):**
```
cd D:\mac\uwatchtube\windows
powershell -ExecutionPolicy Bypass -File .\install-nas-watchdog.ps1
```
Installs a SYSTEM task every 2 min + at startup: starts LanmanServer if stopped (10 min cooldown), restarts if it runs without a 445 listener (30 min cooldown), verifies shares `D`/`mac`, enables File and Printer Sharing only for Domain/Private, logs JSONL to `C:\ProgramData\uWatchTube\nas-watchdog.log` + event log. Until installed, Windows-side self-heal is **prepared but not active**.

## F. Alerting results

- Channel: ntfy (`config/alerts.env`, mode 600) + generic webhook slot + local macOS notification. Topic is in `config/alerts.env` (not printed here).
- Transport test: ntfy **HTTP 200**; local sink received content; outbox empty.
- Detection test (mock diagnostics, production monitor unloaded for 10 s): `storageState=Down` → **CRITICAL “Storage unavailable”** and **“Storage jobs parked”** delivered; switching the mock to `Healthy` produced **RESOLVED** messages. Dedupe works; no repeat spam; quiet when healthy.
- Monitor: 60 s interval, heartbeat `data/state/storage-monitor.heartbeat`; supervisor heartbeat checked >180 s; backend/zrok checks; 08:00 local digest.
- Limitation: provider acceptance (HTTP 200) is not proof of device display; no phone subscription was verified.

## G. Recovery validation (live)

- Mount: `//nas.local/Share`, `/Volumes/192.0.2.20`, sentinel `uwatchtube-media-root-v1|nas.local/Share|mac/uwatchtube` matches.
- Storage: `Healthy`, identity verified, free ~8.9 TiB; `storageVerified=true`; last synthetic stream 15:52:39Z.
- Verifier live: `StorageRecoveryVerified: synthetic 206 ok (71006201 bytes)`; VerifyLibrary: **620 videos, media missing 0**.
- Quarantine: all 7 accounted; manifest `media-recovery-20261112T145231Z.jsonl`; 5 recovered, 2 conflicts preserved (NAS versions kept; DB sizes reconciled to 86,083,622 / 53,046,003). Daily automatic re-check reports `already_present=26, conflicts=2, failed=0`; verified batch is marked.
- Jobs: 2 parked at outage, both resumed automatically (`StorageResumed`), both Succeeded; now 0 storage-parked, 0 active downloads.
- Streams: affected `vDvDdY7RF3E` GET 200 (44,917,297 B), Range 206 `bytes 0-1/44917297`, HEAD 200, public zrok 206; all 5 recovered files and the new post-recovery download stream 206.
- Library: 403/403 downloaded records present, 0 missing, 404 NAS MP4s = 403 referenced + 1 orphan (untouched), no duplicate/suspicious paths.
- Local fallback: 0 `video.mp4` outside quarantine.

## H. Deployment validation

`scripts/deploy-backend.sh` executed successfully: preflight → **123/123 tests** → clean publish → SqlClient **2,102,944 bytes** and byte-identical to the verified unix assembly, deps `Microsoft.Data.SqlClient/6.1.1` → staged `--db-selftest` **DB_OK** → backup → switch → health OK → diagnostics `Healthy` → authenticated Range **206, 2 bytes**. Rollback was exercised during earlier failures (including the permission bug) and restored the previous release to health. The pipeline now chowns/chmods the release to the launchd user before starting.

## I. Failure simulation

| Scenario | Result |
|---|---|
| A SMB unreachable | Simulated earlier on production; fail-closed + 503 + parked jobs verified. This run: mock monitor test delivered CRITICAL. **PASS (monitor/transport)** |
| B 445 reachable, share missing | Mocked in monitor test; alert text distinguishes it. **PASS (detection)** |
| C wrong filesystem at mountpoint | Unit tests: local dir rejected, sentinel not created, writes throw. **PASS** |
| D SMB lost mid-download | Code path defers and refunds attempt (validated with live job earlier). Not re-injected live. **PARTIAL** |
| E duplicate recovery | Marker + lock + unit/workflow; repeated runs report `already_present`. **PASS** |
| F quarantine restore | Live: 5 recovered + SHA-256 manifest; idempotent rerun. **PASS** |
| G conflict | Live: 2 conflicts preserved, not overwritten. **PASS** |
| H supervisor exit | launchd KeepAlive + independent heartbeat check; not kill-tested live. **NOT TESTED LIVE** |
| I supervisor hung | Heartbeat >180 s triggers restart + alert; not injected. **NOT TESTED LIVE** |
| J recovery log unwritable | Root cause fixed + writable fallback; startup assertion not automated. **PARTIAL** |
| K Windows service stopped | Watchdog prepared, not installed (no remote admin). **NOT TESTED** |
| L service running, 445 absent | Guarded restart logic in script; not executed. **NOT TESTED** |
| M mount ok, stream fails | Degraded state + unit test; verifier failure path not injected. **PARTIAL** |
| N missing file during outage | 503 semantics tested. **PASS** |
| O verified missing | 404 semantics tested. **PASS** |
| P wrong SqlClient | DB selftest + hash validation; deployed build validated. Rollback path exercised. **PASS** |
| Q alert provider down | Outbox retained (bounded); not failure-injected. **PARTIAL** |
| R reboot with NAS absent | Design + fail-closed unit tests; not reboot-tested. **NOT TESTED** |
| S iOS foreground after outage | Code refresh added (b42); build only. **NOT RUNTIME TESTED** |
| T disk full | InsufficientSpace state + write block; not filled. **NOT TESTED** |

## J. Persistence

- launchd: server/nas-mount/storage-monitor running now; backup scheduled 03:30; zrok/watchdog loaded.
- Login dependency: all are user LaunchAgents (keychain-dependent). No LaunchDaemon; pre-login recovery is not claimed.
- Reboot/sleep/wake: not tested on this host in this run.

## K. Residual risks

- One orphan NAS file (1,232,505,273 B, channel `UCT4Ll…`) intentionally left.
- Two quarantine conflicts preserved (valid files); DB sizes reconciled to NAS.
- Backup snapshots live on the **same NAS** (`mac/uwatchtube-backups`); not an independent backup. Add an external target.
- Windows watchdog not installed (needs elevated RDP action).
- No full decode of all 404 files; sizes + sampled ffprobe/streams only.
- Alert delivery acceptance ≠ device display; remote escalation channel not independent of this Mac.
- Test DBs are file-backed now; 6 consecutive runs passed, but no CI.
- iOS runtime playback not exercised on hardware.

## L. Rollback

- Backend: `scripts/deploy-backend.sh` automatically restores the last `~/Applications/uWatchTube-releases/previous-*` and restarts; manual: `launchctl bootout gui/501/com.uwatchtube.server`, rsync backup → app, `launchctl bootstrap gui/501 ~/Library/LaunchAgents/com.uwatchtube.server.plist`.
- Storage supervision: `launchctl bootout gui/501/com.uwatchtube.storage-monitor` disables alerting; `com.uwatchtube.nas-mount` can be booted out but then no automatic remount.
- Windows: `Unregister-ScheduledTask -TaskName uWatchTube-NAS-Watchdog -Confirm:$false`.
- No database/media rollback needed; snapshots are additive.

## Verification manifest

- 7 stranded sources preserved at `data/stray-media/20261112T134654Z/`.
- Recovery manifests: `data/logs/media-recovery-20261112T145231Z.jsonl`, `…T150124Z.jsonl`, `…T150440Z.jsonl`.
- Backup: `…/uwatchtube-backups/metadata/20261112/` (12 MB; Channels 11, Videos 620, PlaybackProgress 368, Captions 400, EventsRecent 137, JobsRecent 50 000; `manifest.sha256` verified).
- Windows artifacts: `D:\mac\uwatchtube\windows\` (script hashes in that directory).
