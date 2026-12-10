import React from 'react';
import {
  formatBytes, formatClock, formatRelativeAgo, secondsSince,
} from '../../api/types';

/**
 * ONE derivation of live-capture state, shared by every view (Channels,
 * Library cards, Dashboard, global nav, Jobs, player). Every screen shows the
 * same label for the same underlying data, so they can never contradict each
 * other.
 */

/** Matches the backend freshness window (LiveCaptureProjector). */
export const HEARTBEAT_FRESH_MS = 2 * 60 * 1000;

export const RECORDING_STATES = ['RecordingFromStart', 'RecordingCurrentPoint', 'Recording'] as const;
export type RecordingState = (typeof RECORDING_STATES)[number];

/** Backend captureState values we recognise. */
export const CAPTURE_STATES = [
  'RecordingFromStart', 'RecordingCurrentPoint', 'Recording', 'RecordingStalled',
  'CaptureRetrying', 'CaptureQueued', 'CaptureBlocked', 'CaptureInterrupted',
  'CaptureFailed', 'Finalizing', 'Captured',
] as const;
export type CaptureState = (typeof CAPTURE_STATES)[number];

export type LiveTone = 'live' | 'warn' | 'danger' | 'ok' | 'muted';

export interface LiveInput {
  isCurrentlyLive?: boolean;
  captureState?: string | null;
  captureMode?: string | null;
  recordingBytes?: number | null;
  recordingHeartbeatAtUtc?: string | null;
  recordingStartedAtUtc?: string | null;
  isActuallyRecording?: boolean;
  captureError?: string | null;
  nextCaptureRetryAtUtc?: string | null;
  captureAttemptCount?: number | null;
  actualLiveStartAtUtc?: string | null;
}

export type LiveStateKind =
  | 'recording' | 'stalled' | 'retrying' | 'queued' | 'blocked'
  | 'finalizing' | 'captured' | 'liveNoCapture' | 'captureFailed' | 'none';

export interface DerivedLiveState {
  kind: LiveStateKind;
  /** True when a healthy, live recording is actually in progress right now. */
  recording: boolean;
  /** Primary label, e.g. "LIVE · RECORDING FROM START". */
  label: string;
  /** Short reason/next action, e.g. an error or retry countdown. */
  detail: string | null;
  tone: LiveTone;
  fresh: boolean;
  bytes: number | null;
  heartbeatAtUtc: string | null;
  startedAtUtc: string | null;
  error: string | null;
  nextRetryAtUtc: string | null;
}

export function isHeartbeatFresh(hb?: string | null, now = Date.now()): boolean {
  return secondsSince(hb, now) !== null && (now - Date.parse(hb!)) < HEARTBEAT_FRESH_MS;
}

export function recordingDuration(startedAtUtc?: string | null, now = Date.now()): string | null {
  const secs = secondsSince(startedAtUtc, now);
  if (secs === null || secs < 0) return null;
  return formatClock(secs);
}

export function liveDuration(actualLiveStartAtUtc?: string | null, startedAtUtc?: string | null, now = Date.now()): string | null {
  const secs = secondsSince(actualLiveStartAtUtc ?? startedAtUtc, now);
  if (secs === null || secs < 0) return null;
  return formatClock(secs);
}

function modeSuffix(mode?: string | null, state?: string | null): string {
  if (state === 'RecordingFromStart') return 'FROM START';
  if (state === 'RecordingCurrentPoint') return 'FROM CURRENT POINT';
  if (mode === 'FromStart') return 'FROM START';
  if (mode === 'CurrentPoint') return 'FROM CURRENT POINT';
  return '';
}

export function deriveLiveState(input: LiveInput, now = Date.now()): DerivedLiveState {
  let state = input.captureState ?? null;
  const isLive = input.isCurrentlyLive === true;
  // A retry/queue timer belongs only to a stream that is still live. An ended
  // video (backend already projects CaptureFailed) must never render retrying.
  if (!isLive && (state === 'CaptureRetrying' || state === 'CaptureQueued')) state = 'CaptureFailed';
  const fresh = isHeartbeatFresh(input.recordingHeartbeatAtUtc, now);
  const bytes = input.recordingBytes ?? null;
  const error = input.captureError ?? null;
  const nextRetryAtUtc = input.nextCaptureRetryAtUtc ?? null;
  let kind: LiveStateKind;
  let label: string;
  let detail: string | null = null;
  let tone: LiveTone = 'muted';

  const isRecordingState = RECORDING_STATES.includes(state as RecordingState);

  if (isRecordingState) {
    // A healthy "recording" badge REQUIRES a fresh heartbeat (same rule as the
    // backend). Stale heartbeats degrade into a visible stall, never a lie.
    if (fresh) {
      kind = 'recording';
      const suffix = modeSuffix(input.captureMode, state) || 'LIVE';
      label = isLive ? `LIVE · RECORDING ${suffix}` : `RECORDING ${suffix}`;
      tone = 'live';
    } else {
      kind = 'stalled';
      label = isLive ? '⚠ LIVE · RECORDER STALLED' : 'RECORDER STALLED';
      detail = error ?? `Last data ${formatRelativeAgo(input.recordingHeartbeatAtUtc, now)}`;
      tone = 'danger';
    }
  } else {
    switch (state) {
      case 'RecordingStalled':
        kind = 'stalled';
        label = isLive ? '⚠ LIVE · RECORDER STALLED' : 'RECORDER STALLED';
        detail = error ?? `Last data ${formatRelativeAgo(input.recordingHeartbeatAtUtc, now)}`;
        tone = 'danger';
        break;
      case 'CaptureRetrying':
        kind = 'retrying';
        label = '● LIVE · RETRYING';
        if (input.nextCaptureRetryAtUtc) {
          const waitSecs = secondsSince(input.nextCaptureRetryAtUtc, now);
          if (waitSecs !== null) detail = `Next retry in ${Math.max(1, waitSecs)} sec`;
        }
        if (!detail && error) detail = error;
        tone = 'warn';
        break;
      case 'CaptureQueued':
        kind = 'queued';
        label = '● LIVE · CAPTURE QUEUED';
        tone = 'warn';
        break;
      case 'CaptureBlocked':
        kind = 'blocked';
        label = '⚠ LIVE · NOT RECORDING';
        detail = error && !/canceled/i.test(error) ? error : 'No playable formats found';
        tone = 'danger';
        break;
      case 'CaptureInterrupted':
        kind = isLive ? 'blocked' : 'captureFailed';
        label = isLive ? '⚠ LIVE · NOT RECORDING' : 'CAPTURE INTERRUPTED';
        detail = error ?? null;
        tone = 'danger';
        break;
      case 'CaptureFailed':
        kind = 'captureFailed';
        label = 'NOT RECORDED';
        detail = error ?? null;
        tone = 'danger';
        break;
      case 'Finalizing':
        kind = 'finalizing';
        label = 'LIVE ENDED · FINALIZING';
        tone = 'warn';
        break;
      case 'Captured':
        kind = 'captured';
        label = 'CAPTURED';
        tone = 'ok';
        break;
      default:
        if (isLive) {
          kind = 'liveNoCapture';
          label = '● LIVE · NOT RECORDING';
          detail = 'Capture not yet started';
          tone = 'danger';
        } else {
          kind = 'none';
          label = '';
          tone = 'muted';
        }
    }
  }

  const backendHealthy = input.isActuallyRecording !== false;
  const recording = kind === 'recording' && fresh && isLive && backendHealthy;

  return {
    kind, recording, label, detail, tone, fresh,
    bytes, heartbeatAtUtc: input.recordingHeartbeatAtUtc ?? null,
    startedAtUtc: input.recordingStartedAtUtc ?? null,
    error, nextRetryAtUtc,
  };
}

export function isLiveActive(input: LiveInput, now = Date.now()): boolean {
  const d = deriveLiveState(input, now);
  return !!input.isCurrentlyLive || ['recording', 'stalled', 'retrying', 'queued', 'blocked'].includes(d.kind);
}

/** Same byte rule as the backend LiveCaptureProjector.ParseRecordingBytes. */
export function parseRecordingBytes(progressText?: string | null): number | null {
  if (!progressText) return null;
  const re = /([0-9]+(?:\.[0-9]+)?)\s*([KMGT]i?B)(?:\s*\/\s*[0-9.]+)?/gi;
  const multOf = (u: string) => ({ B: 1, KB: 1024, KIB: 1024, MB: 1024 ** 2, MIB: 1024 ** 2, GB: 1024 ** 3, GIB: 1024 ** 3, TB: 1024 ** 4, TIB: 1024 ** 4 })[u] ?? 1;
  let best: number | null = null;
  let m: RegExpExecArray | null;
  while ((m = re.exec(progressText))) {
    // A speed such as "7.0 MiB/s" looks like a byte count but is a rate; skip
    // tokens immediately followed by "/".
    const rest = progressText.slice(m.index + m[0].length);
    if (/^\/[a-z]/i.test(rest)) continue;
    const n = Number(m[1]);
    if (!Number.isFinite(n)) continue;
    const v = Math.round(n * multOf(m[2].trim().toUpperCase()));
    // A "X / Y" pair carries the downloaded figure in X; yt-dlp writes the
    // downloaded figure first, so it wins immediately.
    if (m[0].includes(' / ')) return v;
    // Live DASH heartbeats alternate video/audio stream counters; the recorded
    // file is the dominant one, so report the max rather than bouncing.
    if (best === null || v > best) best = v;
  }
  return best;
}

export function parseCaptureMode(progressText?: string | null): 'FromStart' | 'CurrentPoint' | null {
  if (!progressText) return null;
  if (progressText.toLowerCase().includes('current point')) return 'CurrentPoint';
  if (progressText.toLowerCase().includes('from start')) return 'FromStart';
  return null;
}

/**
 * Project a RecordLiveStream JobDto into the same live-capture model used by
 * videos/channels, so the Jobs page renders the identical label/heartbeat
 * freshness rule as everywhere else (mirrors LiveCaptureProjector.Compute).
 */
export function liveInputFromJob(j: {
  status: string;
  progressText?: string | null;
  heartbeatAtUtc?: string | null;
  startedAtUtc?: string | null;
  lastError?: string | null;
  nextAttemptAtUtc?: string | null;
  attemptCount?: number | null;
}, now = Date.now()): LiveInput {
  const mode = parseCaptureMode(j.progressText);
  const fresh = isHeartbeatFresh(j.heartbeatAtUtc, now);
  let state: string | null = null;
  switch (j.status) {
    case 'Running':
      state = fresh
        ? (mode === 'FromStart' ? 'RecordingFromStart' : mode === 'CurrentPoint' ? 'RecordingCurrentPoint' : 'Recording')
        : 'RecordingStalled';
      break;
    case 'RetryWaiting': state = 'CaptureRetrying'; break;
    case 'Queued': state = 'CaptureQueued'; break;
    case 'Failed': state = 'CaptureFailed'; break;
    case 'Canceled': state = 'CaptureInterrupted'; break;
    case 'Interrupted': state = 'CaptureInterrupted'; break;
    case 'Succeeded': state = 'Captured'; break;
    default: state = null;
  }
  const isLive = state !== null && state !== 'Captured' && state !== 'CaptureInterrupted' && state !== 'CaptureFailed';
  return {
    isCurrentlyLive: isLive,
    captureState: state ?? undefined,
    captureMode: mode ?? undefined,
    recordingBytes: parseRecordingBytes(j.progressText),
    recordingHeartbeatAtUtc: j.heartbeatAtUtc ?? undefined,
    recordingStartedAtUtc: j.startedAtUtc ?? undefined,
    captureError: j.lastError ?? undefined,
    nextCaptureRetryAtUtc: j.nextAttemptAtUtc ?? undefined,
    captureAttemptCount: j.attemptCount ?? undefined,
    isActuallyRecording: isLive && fresh && (state === 'RecordingFromStart' || state === 'RecordingCurrentPoint' || state === 'Recording'),
  };
}

/**
 * High-visibility live/recording indicator with visible text (never colour
 * alone) plus real proof values once a capture is in flight.
 */
export function LiveCaptureStatus({ input, now, compact }: { input: LiveInput; now?: number; compact?: boolean }) {
  const t = now ?? Date.now();
  const st = deriveLiveState(input, t);
  if (st.kind === 'none') return null;
  const dur = recordingDuration(st.startedAtUtc, t);
  const lastData = st.heartbeatAtUtc ? formatRelativeAgo(st.heartbeatAtUtc, t) : null;

  return (
    <div className={`live-status live-${st.tone}`} data-testid="live-status" role="status" aria-live="polite">
      <div className="live-status-label">
        <span className="live-status-dot" aria-hidden="true" />
        <span>{st.label}</span>
      </div>
      {st.detail && <div className="live-status-detail">{st.detail}</div>}
      {st.kind === 'recording' && (
        <div className="live-status-proof">
          {st.bytes != null && <span>Recorded: {formatBytes(st.bytes)}</span>}
          {dur && <span>Recording time: {dur}</span>}
          {lastData && <span>Last data: {lastData}</span>}
        </div>
      )}
      {(st.kind === 'stalled' || st.kind === 'retrying') && !st.detail && lastData && (
        <div className="live-status-detail">Last data: {lastData}</div>
      )}
      {compact && (st.kind === 'recording' || st.kind === 'stalled') ? st.bytes != null && (
        <div className="live-status-proof">{formatBytes(st.bytes)}</div>
      ) : null}
    </div>
  );
}