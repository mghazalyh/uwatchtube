// Pure, testable helpers for media playback persistence and iOS integrations.

export const PROGRESS_THROTTLE_MS = 4000;

/** True when the video is effectively at its end. */
export function isEnded(positionSeconds: number, durationSeconds: number): boolean {
  if (!Number.isFinite(positionSeconds) || !Number.isFinite(durationSeconds) || durationSeconds <= 0) return false;
  return positionSeconds >= durationSeconds - 1;
}

/**
 * Throttle gate for progress saves. Returns true when the update should be
 * sent: first save, interval elapsed, or playback ended (ended always saves).
 */
export function shouldSendProgress(lastSentMs: number, nowMs: number, ended: boolean, intervalMs = PROGRESS_THROTTLE_MS): boolean {
  if (ended) return true;
  if (!Number.isFinite(lastSentMs) || lastSentMs <= 0) return true;
  return nowMs - lastSentMs >= intervalMs;
}

/** Builds the best-effort final-save request (fetch + keepalive; sendBeacon cannot PUT). */
export function buildProgressRequest(videoId: string, positionSeconds: number, durationSeconds: number): { url: string; init: RequestInit; payload: { positionSeconds: number; durationSeconds: number } } {
  const payload = { positionSeconds, durationSeconds };
  return {
    url: `/api/v1/videos/${videoId}/progress`,
    init: {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
      keepalive: true,
    } as RequestInit,
    payload,
  };
}

/** Feature-detected Audio Session: prefer playback category so iOS keeps audio alive. */
export function applyAudioSession(nav: any): boolean {
  try {
    if (nav && 'audioSession' in nav && nav.audioSession) {
      nav.audioSession.type = 'playback';
      return true;
    }
  } catch { /* unsupported */ }
  return false;
}

export interface MediaMeta {
  title: string;
  artist: string;
  album: string;
  artworkUrl?: string | null;
}

/** Feature-detected Media Session metadata (lock-screen title/channel/artwork). */
export function applyMediaSessionMetadata(nav: any, meta: MediaMeta): boolean {
  try {
    const ms = nav?.mediaSession;
    if (!ms) return false;
    ms.metadata = new (ms.Metadata ?? MediaMetadata)(resolveMetadata(meta));
    return true;
  } catch {
    try {
      const ms = nav?.mediaSession;
      if (!ms) return false;
      ms.metadata = resolveMetadata(meta) as any;
      return true;
    } catch { return false; }
  }
}

function resolveMetadata(meta: MediaMeta): MediaMetadataInit {
  const init: MediaMetadataInit = { title: meta.title, artist: meta.artist, album: meta.album };
  if (meta.artworkUrl) {
    init.artwork = [
      { src: meta.artworkUrl, sizes: '512x512', type: 'image/jpeg' },
    ];
  }
  return init;
}

export interface MediaControlHandlers {
  onPlay: () => void;
  onPause: () => void;
  onSeekBackward: (offset: number) => void;
  onSeekForward: (offset: number) => void;
  onSeekTo: (position: number) => void;
}

/** Registers lock-screen/remote actions against the real video element. Returns registered actions. */
export function registerMediaSessionActions(mediaSession: any, h: MediaControlHandlers): string[] {
  const registered: string[] = [];
  if (!mediaSession || typeof mediaSession.setActionHandler !== 'function') return registered;
  const wire = (action: string, fn: (...args: any[]) => void) => {
    try {
      mediaSession.setActionHandler(action, fn);
      registered.push(action);
    } catch { /* action not supported */ }
  };
  wire('play', h.onPlay);
  wire('pause', h.onPause);
  wire('seekbackward', (d: any) => h.onSeekBackward(Number(d?.seekOffset ?? 10)));
  wire('seekforward', (d: any) => h.onSeekForward(Number(d?.seekOffset ?? 10)));
  wire('seekto', (d: any) => {
    if (d && Number.isFinite(d.seekTime)) h.onSeekTo(d.seekTime);
  });
  return registered;
}

/** Updates Media Session playback state + position (call on play/pause/seek/throttled ticks). */
export function syncMediaSessionPosition(mediaSession: any, state: 'playing' | 'paused', durationSeconds: number, positionSeconds: number): boolean {
  if (!mediaSession) return false;
  try {
    mediaSession.playbackState = state === 'playing' ? 'playing' : 'paused';
  } catch { /* ignore */ }
  try {
    if (typeof mediaSession.setPositionState === 'function'
      && Number.isFinite(durationSeconds) && durationSeconds > 0
      && Number.isFinite(positionSeconds) && positionSeconds >= 0) {
      mediaSession.setPositionState({ duration: durationSeconds, position: Math.min(positionSeconds, durationSeconds) });
      return true;
    }
  } catch { /* ignore */ }
  return false;
}
