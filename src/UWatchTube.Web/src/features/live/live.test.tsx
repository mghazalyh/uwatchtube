import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import {
  deriveLiveState, isHeartbeatFresh, isLiveActive, liveDuration, liveInputFromJob,
  LiveCaptureStatus, parseRecordingBytes, recordingDuration,
} from './LiveCaptureStatus';

const NOW = Date.parse('2026-09-16T10:00:00Z');
const fresh = new Date(NOW - 30 * 1000).toISOString(); // 30s ago
const stale = new Date(NOW - 3 * 60 * 1000).toISOString(); // 3min ago -> outside 2min window

describe('deriveLiveState (single source of truth)', () => {
  it('recording requires a fresh heartbeat: healthy = LIVE · RECORDING FROM START', () => {
    const s = deriveLiveState({ isCurrentlyLive: true, captureState: 'Recording', captureMode: 'FromStart', recordingHeartbeatAtUtc: fresh, recordingStartedAtUtc: fresh, recordingBytes: 1048576 }, NOW);
    expect(s.kind).toBe('recording');
    expect(s.recording).toBe(true);
    expect(s.label).toBe('LIVE · RECORDING FROM START');
    expect(s.tone).toBe('live');
  });

  it('staleness degrades to a visible stall, never a lie', () => {
    const s = deriveLiveState({ isCurrentlyLive: true, captureState: 'Recording', captureMode: 'FromStart', recordingHeartbeatAtUtc: stale }, NOW);
    expect(s.kind).toBe('stalled');
    expect(s.recording).toBe(false);
    expect(s.label).toBe('⚠ LIVE · RECORDER STALLED');
  });

  it('maps every backend captureState to the agreed label', () => {
    expect(deriveLiveState({ isCurrentlyLive: true, captureState: 'RecordingCurrentPoint', captureMode: 'CurrentPoint', recordingHeartbeatAtUtc: fresh }, NOW).label).toBe('LIVE · RECORDING FROM CURRENT POINT');
    expect(deriveLiveState({ isCurrentlyLive: true, captureState: 'CaptureRetrying', nextCaptureRetryAtUtc: new Date(NOW + 60 * 1000).toISOString() }, NOW).label).toBe('● LIVE · RETRYING');
    expect(deriveLiveState({ isCurrentlyLive: true, captureState: 'CaptureQueued' }, NOW).label).toBe('● LIVE · CAPTURE QUEUED');
    expect(deriveLiveState({ isCurrentlyLive: true, captureState: 'CaptureBlocked' }, NOW).label).toBe('⚠ LIVE · NOT RECORDING');
    expect(deriveLiveState({ captureState: 'Finalizing' }, NOW).label).toBe('LIVE ENDED · FINALIZING');
    expect(deriveLiveState({ captureState: 'Captured' }, NOW).label).toBe('CAPTURED');
    expect(deriveLiveState({ isCurrentlyLive: true }, NOW).label).toBe('● LIVE · NOT RECORDING');
    expect(deriveLiveState({}, NOW).kind).toBe('none');
  });

  it('heartbeat freshness boundary is the 2-minute backend rule', () => {
    expect(isHeartbeatFresh(new Date(NOW - 119 * 1000).toISOString(), NOW)).toBe(true);
    expect(isHeartbeatFresh(new Date(NOW - 120 * 1000).toISOString(), NOW)).toBe(false);
    expect(isHeartbeatFresh(null, NOW)).toBe(false);
  });

  it('an ended video never renders LIVE · RETRYING from a stale retry timer', () => {
    const retryAt = new Date(NOW + 2 * 60 * 60 * 1000).toISOString();
    const s = deriveLiveState({ isCurrentlyLive: false, captureState: 'CaptureRetrying', nextCaptureRetryAtUtc: retryAt }, NOW);
    expect(s.kind).toBe('captureFailed');
    expect(s.label).toBe('NOT RECORDED');
    expect(s.detail).toBeNull();
    expect(s.recording).toBe(false);
    expect(isLiveActive({ isCurrentlyLive: false, captureState: 'CaptureRetrying', nextCaptureRetryAtUtc: retryAt }, NOW)).toBe(false);
    expect(deriveLiveState({ isCurrentlyLive: false, captureState: 'CaptureQueued' }, NOW).kind).toBe('captureFailed');
  });
});

describe('duration helpers never fake a zero-length live', () => {
  it('computes real clock durations from actual start', () => {
    expect(recordingDuration(new Date(NOW - 3723 * 1000).toISOString(), NOW)).toBe('01:02:03');
    expect(liveDuration(new Date(NOW - 123 * 1000).toISOString(), null, NOW)).toBe('00:02:03');
    expect(recordingDuration(null, NOW)).toBeNull();
  });
});

describe('parseRecordingBytes matches the backend regex', () => {
  it('parses iB/B suffixes and ignores a very slow optional total', () => {
    expect(parseRecordingBytes('Recording live: 4.9 MiB / 128.2 MiB · from start')).toBe(5138022);
    expect(parseRecordingBytes('2.5 GB done')).toBe(2684354560);
    expect(parseRecordingBytes('nothing yet')).toBeNull();
  });

  it('never leaks the download speed as recorded bytes', () => {
    expect(parseRecordingBytes('Recording live (from start) 99.6% · 7.0MiB/s · ETA 00:12 · 110.5 MB')).toBe(115867648);
    expect(parseRecordingBytes('Downloading 62.5% · 8.2MiB/s · ETA 00:31 · 421.0 MB / 680.0 MB')).toBe(441450496);
    expect(parseRecordingBytes('Recording live (current point) 0.0% · 1.2MiB/s')).toBeNull();
  });

  it('reports the dominant stream when concurrent DASH counters bounce', () => {
    expect(parseRecordingBytes('Recording live (from start) 99.6% · 7.0MiB/s · ETA 00:12 · 193.5 MiB · 140: 11.4 MiB')).toBe(202899456);
    expect(parseRecordingBytes('Recording live (from start) 0.0% · 220.7 MiB')).toBe(231420723);
  });
});

describe('liveInputFromJob (jobs page agrees with everywhere else)', () => {
  it('Running + fresh heartbeat + mode says RECORDING', () => {
    const d = deriveLiveState(liveInputFromJob({ status: 'Running', progressText: '4.9 MiB / 128.2 MiB · from start', heartbeatAtUtc: fresh }, NOW), NOW);
    expect(d.recording).toBe(true);
    expect(d.label).toBe('LIVE · RECORDING FROM START');
  });
  it('Running + stale heartbeat says RECORDER STALLED', () => {
    const d = deriveLiveState(liveInputFromJob({ status: 'Running', progressText: 'from start', heartbeatAtUtc: stale }, NOW), NOW);
    expect(d.label).toBe('⚠ LIVE · RECORDER STALLED');
    expect(d.recording).toBe(false);
  });
  it('RetryWaiting / Succeeded map to retry / captured', () => {
    expect(deriveLiveState(liveInputFromJob({ status: 'RetryWaiting', nextAttemptAtUtc: new Date(NOW + 5 * 1000).toISOString(), lastError: 'boom' }), NOW).kind).toBe('retrying');
    expect(deriveLiveState(liveInputFromJob({ status: 'Succeeded' }), NOW).label).toBe('CAPTURED');
  });
});

describe('isLiveActive drives polling + badges', () => {
  it('true only for live-relevant states', () => {
    expect(isLiveActive({ isCurrentlyLive: true, captureState: 'Recording', recordingHeartbeatAtUtc: fresh }, NOW)).toBe(true);
    expect(isLiveActive({ isCurrentlyLive: true, captureState: 'CaptureBlocked' }, NOW)).toBe(true);
    expect(isLiveActive({ captureState: 'Captured' }, NOW)).toBe(false);
    expect(isLiveActive({}, NOW)).toBe(false);
  });
});

describe('LiveCaptureStatus renders labelled text (a11y) + proof', () => {
  it('healthy recording shows label, proof and no colour-only indicator', () => {
    render(
      <MemoryRouter>
        <LiveCaptureStatus input={{ isCurrentlyLive: true, captureState: 'Recording', captureMode: 'FromStart', recordingBytes: 1048576, recordingHeartbeatAtUtc: fresh, recordingStartedAtUtc: fresh }} now={NOW} />
      </MemoryRouter>,
    );
    const status = screen.getByRole('status');
    expect(status).toHaveTextContent('LIVE · RECORDING FROM START');
    expect(status).toHaveTextContent('Recorded: 1.0 MB');
    expect(status).toHaveTextContent('Recording time:');
    expect(status).toHaveTextContent('Last data: 30 sec ago');
  });
});