import React, { useEffect, useRef } from 'react';
import { Link, useParams } from 'react-router-dom';
import { useDownloadVideoMutation, useMarkUnwatchedMutation, useMarkWatchedMutation, useRefreshCommentsMutation, useUpdateProgressMutation, useVideoCommentsQuery, useVideoQuery } from '../../api/api';
import { formatBytes, formatDate, formatDuration } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';
import { isLiveActive, LiveCaptureStatus } from '../live/LiveCaptureStatus';
import { CommentsSection } from './CommentsSection';
import { DeleteVideoButton } from '../../components/DeleteVideoButton';
import { applyAudioSession, applyMediaSessionMetadata, buildProgressRequest, isEnded, registerMediaSessionActions, shouldSendProgress, syncMediaSessionPosition } from './playback';

// Throttled progress: every 5s while playing, on pause/seek/ended/unmount.
export function VideoPlayerPage() {
  const { id = '' } = useParams();
  const { data, error, isLoading, refetch } = useVideoQuery(id);
  const liveLike = !!data?.video && isLiveActive(data.video);
  // While the stream is live, keep heartbeat/bytes real on this page too.
  useVideoQuery(id, { pollingInterval: liveLike ? 3000 : 15000 });
  const [updateProgress] = useUpdateProgressMutation();
  const [download] = useDownloadVideoMutation();
  const [markWatched] = useMarkWatchedMutation();
  const [markUnwatched] = useMarkUnwatchedMutation();
  const comments = useVideoCommentsQuery(id);
  const [refreshComments, refreshState] = useRefreshCommentsMutation();
  const videoRef = useRef<HTMLVideoElement | null>(null);
  const lastSent = useRef<number>(0);
  const appliedInitial = useRef(false);

  useEffect(() => {
    appliedInitial.current = false;
    lastSent.current = 0;
  }, [id]);

  useEffect(() => {
    const el = videoRef.current;
    if (!el || !data) return;
    const saved = data.progress?.positionSeconds ?? data.video.watchPosition ?? 0;
    const onLoaded = () => {
      try {
        if (!appliedInitial.current && saved > 5 && Number.isFinite(el.duration) && saved < el.duration - 5) {
          el.currentTime = saved;
        }
        appliedInitial.current = true;
      } catch { /* ignore seek errors */ }
    };
    el.addEventListener('loadedmetadata', onLoaded);
    return () => el.removeEventListener('loadedmetadata', onLoaded);
  }, [data]);

  const send = (pos: number, dur: number) => {
    if (!id || !Number.isFinite(pos) || !Number.isFinite(dur) || dur <= 0) return;
    const now = Date.now();
    // Throttle: at most one save per interval while playing; ended always saves.
    if (!shouldSendProgress(lastSent.current, now, isEnded(pos, dur))) return;
    lastSent.current = now;
    updateProgress({ id, positionSeconds: pos, durationSeconds: dur }).catch(() => {});
  };

  // Best-effort final save that actually works: fetch + keepalive PUT
  // (navigator.sendBeacon only sends POST, so it cannot hit this endpoint).
  const sendFinal = (pos: number, dur: number) => {
    if (!id || !Number.isFinite(pos) || !Number.isFinite(dur) || dur <= 0) return;
    try {
      const { url, init } = buildProgressRequest(id, pos, dur);
      fetch(url, init).catch(() => {});
    } catch { /* ignore */ }
  };

  // Lock-screen / remote-control metadata. Handlers drive the real element.
  useEffect(() => {
    const el = videoRef.current;
    if (!el || !data) return;
    try {
      applyMediaSessionMetadata(navigator as any, {
        title: data.video.title,
        artist: data.video.channelName,
        album: 'uWatchTube',
        artworkUrl: data.video.thumbnailUrl,
      });
      const nav: any = navigator;
      if (nav?.mediaSession) {
        registerMediaSessionActions(nav.mediaSession, {
          onPlay: () => { el.play().catch(() => {}); },
          onPause: () => el.pause(),
          onSeekBackward: (off) => { try { el.currentTime = Math.max(0, el.currentTime - off); } catch { /* ignore */ } },
          onSeekForward: (off) => { try { el.currentTime = Math.min(el.duration || 0, el.currentTime + off); } catch { /* ignore */ } },
          onSeekTo: (pos) => { try { el.currentTime = pos; } catch { /* ignore */ } },
        });
      }
    } catch { /* unsupported browsers continue normally */ }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id, data]);

  useEffect(() => {
    const el = videoRef.current;
    if (!el) return;
    let interval: any = null;
    const syncPosition = (state: 'playing' | 'paused') => {
      try {
        const nav: any = navigator;
        if (nav?.mediaSession) syncMediaSessionPosition(nav.mediaSession, state, el.duration || 0, el.currentTime || 0);
      } catch { /* ignore */ }
    };
    const onPlay = () => {
      try { applyAudioSession(navigator as any); } catch { /* ignore */ }
      syncPosition('playing');
      interval = setInterval(() => {
        if (!el.paused && !el.ended) {
          send(el.currentTime, el.duration || 0);
          syncPosition('playing');
        }
      }, 5000);
    };
    const onPause = () => {
      if (interval) clearInterval(interval);
      send(el.currentTime, el.duration || 0);
      syncPosition('paused');
    };
    const onSeeked = () => {
      send(el.currentTime, el.duration || 0);
      syncPosition(el.paused ? 'paused' : 'playing');
    };
    const onEnded = () => {
      send(el.duration || 0, el.duration || 0);
      syncPosition('paused');
    };
    const onDuration = () => syncPosition(el.paused ? 'paused' : 'playing');
    el.addEventListener('play', onPlay);
    el.addEventListener('pause', onPause);
    el.addEventListener('seeked', onSeeked);
    el.addEventListener('ended', onEnded);
    el.addEventListener('durationchange', onDuration);
    // Lifecycle persistence only: hiding the page must never pause playback.
    const persistPosition = () => {
      try {
        const pos = el.currentTime;
        const dur = el.duration || 0;
        if (dur > 0) sendFinal(pos, dur);
      } catch { /* ignore */ }
    };
    const onVisibility = () => {
      if (document.visibilityState === 'hidden') persistPosition();
    };
    const onPageHide = () => persistPosition();
    document.addEventListener('visibilitychange', onVisibility);
    window.addEventListener('pagehide', onPageHide);
    return () => {
      if (interval) clearInterval(interval);
      el.removeEventListener('play', onPlay);
      el.removeEventListener('pause', onPause);
      el.removeEventListener('seeked', onSeeked);
      el.removeEventListener('ended', onEnded);
      el.removeEventListener('durationchange', onDuration);
      document.removeEventListener('visibilitychange', onVisibility);
      window.removeEventListener('pagehide', onPageHide);
      try {
        if (el.duration > 0) send(el.currentTime, el.duration);
      } catch { /* ignore */ }
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id, data]);

  if (isLoading) return <Loading />;
  if (error || !data) return <ApiError message="Failed to load video." onRetry={refetch} />;
  const v = data.video;
  const livePoster = liveLike && v.thumbnailState !== 'Available' && v.youtubeVideoId
    ? `https://i.ytimg.com/vi/${v.youtubeVideoId}/hqdefault_live.jpg`
    : v.thumbnailUrl ?? undefined;
  return (
    <div>
      <Link to="/library">← Library</Link>
      <h1>{v.title}</h1>
      <div style={{ marginBottom: 10 }}><LiveCaptureStatus input={v} /></div>
      {v.isPartialCapture && (
        <div className="banner-partial" data-testid="partial-banner" style={{ border: '1px solid #7a4d00', borderRadius: 6, padding: '6px 10px', marginBottom: 10, fontSize: 13 }}>
          <strong>PARTIAL CAPTURE</strong> — recording was interrupted before the stream ended.
          {v.captureNote ? <> Reason: {v.captureNote}</> : null}
        </div>
      )}
      <video ref={videoRef} controls playsInline preload="metadata" src={v.streamUrl} poster={livePoster} data-testid="video-element" />
      {(v.isDuplicate || v.duplicateState === 'PossibleDuplicate') && v.duplicateOf && (
        <div className="banner-dup" data-testid="duplicate-banner">
          {v.isDuplicate ? 'This video appears to duplicate an earlier video.' : 'Possible duplicate.'}{' '}
          {v.duplicateScore != null && <>{Math.round(v.duplicateScore * 100)}% similarity with </>}
          <Link to={`/videos/${v.duplicateOf.id}`}>“{v.duplicateOf.title}”</Link>
        </div>
      )}
      <p style={{ color: '#aaa' }}>
        {v.channelName} · {formatDate(v.publishedAtUtc)} · {formatDuration(v.durationSeconds)} · {v.viewCount ?? 0} views · {v.likeCount ?? 0} likes
      </p>
      <p>{v.description}</p>
      <p style={{ color: '#aaa', fontSize: 13 }}>
        {v.fileSizeBytes ? `${formatBytes(v.fileSizeBytes)} · ` : ''}{v.width && v.height ? `${v.width}x${v.height} · ` : ''}{v.mimeType ?? ''} · {v.downloadState}
        {v.hasCaptions ? ' · CC available' : ''}
        {v.processingState && !['Ready', 'Downloaded'].includes(v.processingState) && ` · processing: ${v.processingState}`}
        {v.captureState && ` · live capture: ${v.captureState}${v.captureMode ? ` (${v.captureMode})` : ''}${v.recordingBytes ? ` · ${formatBytes(v.recordingBytes)}` : ''}`}
        {v.captureError && ` · ${v.captureError}`}
      </p>
      <div style={{ display: 'flex', gap: 8, margin: '10px 0', flexWrap: 'wrap' }}>
        {v.downloadState !== 'Downloaded' && (
          <button onClick={() => download(v.id).unwrap().catch((e: any) => alert(e?.data?.message ?? 'Download failed'))}>
            Download
          </button>
        )}
        {v.isCompleted ? (
          <button onClick={() => markUnwatched(v.id).unwrap().catch(() => {})}>Mark as unwatched</button>
        ) : (
          <button onClick={() => markWatched(v.id).unwrap().catch(() => {})}>Mark as watched</button>
        )}
        <DeleteVideoButton videoId={v.id} videoTitle={v.title} />
      </div>
      {data.captions.length > 0 && (
        <div>
          <h3>Captions</h3>
          <ul>
            {data.captions.map((c) => <li key={c.id}><a href={c.url} target="_blank" rel="noreferrer">{c.language} ({c.kind})</a></li>)}
          </ul>
        </div>
      )}
      <div style={{ margin: '8px 0' }}>
        <Link to={`/forum/video/${id}`}>Browse this video&apos;s threads in the Forum →</Link>
      </div>
      <CommentsSection
        videoId={id}
        channelId={v.channelId ?? null}
        youtubeTotal={v.commentCount ?? null}
        comments={comments.data}
        isLoading={comments.isLoading}
        refreshing={refreshState.isLoading}
        onRefresh={() => refreshComments(id).unwrap().catch((e: any) => alert(e?.data?.message ?? 'Refresh failed'))}
      />
    </div>
  );
}
