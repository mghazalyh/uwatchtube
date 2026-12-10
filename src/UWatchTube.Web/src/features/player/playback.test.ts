import { describe, expect, it, vi } from 'vitest';
import {
  applyAudioSession,
  applyMediaSessionMetadata,
  buildProgressRequest,
  isEnded,
  registerMediaSessionActions,
  shouldSendProgress,
  syncMediaSessionPosition,
} from './playback';

describe('progress throttle', () => {
  it('sends the first save', () => {
    expect(shouldSendProgress(0, 1000, false)).toBe(true);
  });
  it('suppresses redundant saves within the interval', () => {
    expect(shouldSendProgress(1000, 1000 + 3999, false)).toBe(false);
    expect(shouldSendProgress(1000, 1000 + 100, false)).toBe(false);
  });
  it('sends after the interval elapses', () => {
    expect(shouldSendProgress(1000, 1000 + 4000, false)).toBe(true);
    expect(shouldSendProgress(1000, 1000 + 9000, false)).toBe(true);
  });
  it('always sends when ended', () => {
    expect(shouldSendProgress(1000, 1000 + 10, true)).toBe(true);
  });
  it('detects ended positions', () => {
    expect(isEnded(2400, 2400)).toBe(true);
    expect(isEnded(2399.5, 2400)).toBe(true);
    expect(isEnded(100, 2400)).toBe(false);
    expect(isEnded(0, 0)).toBe(false);
    expect(isEnded(NaN, 100)).toBe(false);
  });
});

describe('final save request', () => {
  it('uses PUT with keepalive JSON (sendBeacon cannot PUT)', () => {
    const { url, init, payload } = buildProgressRequest('vid1', 42.5, 120);
    expect(url).toBe('/api/v1/videos/vid1/progress');
    expect(init.method).toBe('PUT');
    expect((init.headers as Record<string, string>)['Content-Type']).toBe('application/json');
    expect(init.keepalive).toBe(true);
    expect(payload).toEqual({ positionSeconds: 42.5, durationSeconds: 120 });
  });
});

describe('audio session', () => {
  it('sets playback type when supported', () => {
    const nav: any = { audioSession: {} };
    expect(applyAudioSession(nav)).toBe(true);
    expect(nav.audioSession.type).toBe('playback');
  });
  it('returns false when unsupported and never throws', () => {
    expect(applyAudioSession({})).toBe(false);
    expect(applyAudioSession(null)).toBe(false);
    expect(applyAudioSession(undefined)).toBe(false);
  });
});

describe('media session', () => {
  it('sets title/artist/album/artwork metadata', () => {
    const setMeta = vi.fn();
    const nav: any = { mediaSession: { set metadata(v: any) { setMeta(v); } } };
    // jsdom has no MediaMetadata constructor; helper falls back to plain object.
    expect(applyMediaSessionMetadata(nav, {
      title: 'Hello', artist: 'Chan', album: 'uWatchTube', artworkUrl: '/api/v1/videos/x/thumbnail',
    })).toBe(true);
    const meta = setMeta.mock.calls[0][0];
    expect(meta.title).toBe('Hello');
    expect(meta.artist).toBe('Chan');
    expect(meta.album).toBe('uWatchTube');
    expect(meta.artwork[0].src).toBe('/api/v1/videos/x/thumbnail');
  });
  it('omits artwork when no thumbnail', () => {
    let stored: any = null;
    const nav: any = { mediaSession: { set metadata(v: any) { stored = v; } } };
    applyMediaSessionMetadata(nav, { title: 'T', artist: 'A', album: 'uWatchTube', artworkUrl: null });
    expect(stored.artwork).toBeUndefined();
  });
  it('registers play/pause/seek handlers against the element', () => {
    const handlers: Record<string, any> = {};
    const ms: any = { setActionHandler: (a: string, fn: any) => { handlers[a] = fn; } };
    let pos = 50;
    const registered = registerMediaSessionActions(ms, {
      onPlay: () => {},
      onPause: () => {},
      onSeekBackward: (off) => { pos -= off; },
      onSeekForward: (off) => { pos += off; },
      onSeekTo: (p) => { pos = p; },
    });
    expect(registered).toEqual(expect.arrayContaining(['play', 'pause', 'seekbackward', 'seekforward', 'seekto']));
    handlers.seekforward({ seekOffset: 10 });
    expect(pos).toBe(60);
    handlers.seekto({ seekTime: 5 });
    expect(pos).toBe(5);
  });
  it('syncs playback state and position', () => {
    const calls: any[] = [];
    const ms: any = {
      set playbackState(v: string) { calls.push(['state', v]); },
      setPositionState: (s: any) => { calls.push(['pos', s]); },
    };
    expect(syncMediaSessionPosition(ms, 'playing', 120, 42)).toBe(true);
    expect(calls).toContainEqual(['state', 'playing']);
    expect(calls).toContainEqual(['pos', { duration: 120, position: 42 }]);
  });
  it('does nothing without media session support', () => {
    expect(applyMediaSessionMetadata({}, { title: 'T', artist: 'A', album: 'B' })).toBe(false);
    expect(registerMediaSessionActions(null, {} as any)).toEqual([]);
    expect(syncMediaSessionPosition(null, 'playing', 1, 0)).toBe(false);
  });
});
