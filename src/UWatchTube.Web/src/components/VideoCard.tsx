import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { useAddPlaylistVideoMutation, useDownloadVideoMutation, useMarkUnwatchedMutation, useMarkWatchedMutation, usePlaylistsQuery, useRemovePlaylistVideoMutation } from '../api/api';
import type { VideoDto } from '../api/types';
import { formatBytes, formatDate, formatDuration } from '../api/types';
import { DeleteVideoButton } from './DeleteVideoButton';
import { deriveLiveState, liveDuration, LiveCaptureStatus } from '../features/live/LiveCaptureStatus';

export function VideoCard({ video, playlistId, onRemoved }: { video: VideoDto; playlistId?: string; onRemoved?: () => void }) {
  const pct = Math.round((video.watchPercentage ?? 0) * 100);
  const watchedSecs = Math.floor(video.watchPosition ?? 0);
  const isDownloaded = video.downloadState === 'Downloaded';
  const [download, downloadState] = useDownloadVideoMutation();
  const [markWatched] = useMarkWatchedMutation();
  const [markUnwatched] = useMarkUnwatchedMutation();
  const playlists = usePlaylistsQuery();
  const [addToPlaylist] = useAddPlaylistVideoMutation();
  const [removeFromPlaylist] = useRemovePlaylistVideoMutationShim();
  const [selectedPlaylist, setSelectedPlaylist] = useState('');
  const [imgFailed, setImgFailed] = useState(false);

  // Single source of truth (shared with jobs/dashboard/channels/player).
  const live = deriveLiveState(video);
  const liveLike = live.kind !== 'none' || video.isCurrentlyLive === true;

  // While a stream is live / being recorded, never let it look like 0:00:
  // show "LIVE" or an actual "Live for HH:MM:SS" derived from real start time.
  const durationLabel = liveLike
    ? (liveDuration(video.actualLiveStartAtUtc, video.recordingStartedAtUtc) ?? 'LIVE')
    : formatDuration(video.durationSeconds);

  // Live thumbnail: prefer the local asset once it exists; while the stream is
  // live (no local file yet) fall back to YouTube's live CDN image.
  const ytLiveThumb = video.youtubeVideoId ? `https://i.ytimg.com/vi/${video.youtubeVideoId}/hqdefault_live.jpg` : null;
  const useYtLive = liveLike && video.thumbnailState !== 'Available' && ytLiveThumb !== null && !imgFailed;
  const thumbUrl = useYtLive ? ytLiveThumb! : video.thumbnailUrl;

  return (
    <div className="card" data-testid="video-card">
      <Link to={`/videos/${video.id}`} aria-label={video.title}>
        {!imgFailed && thumbUrl ? (
          <img src={thumbUrl} alt="" loading="lazy" onError={() => setImgFailed(true)} />
        ) : (
          <div aria-label="No thumbnail" style={{ width: '100%', aspectRatio: '16 / 9', background: '#3a3a3a', display: 'flex', alignItems: 'center', justifyContent: 'center', color: '#888', fontSize: 13 }}>
            {liveLike ? 'LIVE' : `No thumbnail${video.thumbnailState === 'Failed' || video.thumbnailState === 'Missing' ? ` (${video.thumbnailState})` : ''}`}
          </div>
        )}
      </Link>
      <div className="card-body">
        <div>
          <Link to={`/videos/${video.id}`} style={{ color: '#fff', fontWeight: 600 }}>{video.title}</Link>
        </div>
        <div style={{ fontSize: 13, color: '#aaa' }}>
          {video.channelName} · {formatDate(video.publishedAtUtc)} · {liveLike ? <span className="live-duration-label">{durationLabel}</span> : durationLabel}
          {video.fileSizeBytes ? ` · ${formatBytes(video.fileSizeBytes)}` : ''}
        </div>
        <div style={{ marginTop: 6 }}>
          {video.videoType === 'Live' && <span className="badge badge-live">LIVE</span>}
          {live.kind !== 'none' && <LiveCaptureStatus input={video} />}
          {video.isPartialCapture && (
            <span className="badge badge-partial" title={video.captureNote ?? 'Partial capture: recording was interrupted'}>
              PARTIAL CAPTURE
            </span>
          )}
          {video.isDuplicate && <span className="badge badge-dup">DUPLICATE{video.duplicateScore ? ` ${Math.round(video.duplicateScore * 100)}%` : ''}</span>}
          {!video.isDuplicate && video.duplicateState === 'PossibleDuplicate' && <span className="badge badge-possible">POSSIBLE DUPLICATE</span>}
          {video.isCompleted ? <span className="badge badge-watched">Watched</span> : <span className="badge">Unwatched</span>}
          {video.hasCaptions && <span className="badge">CC</span>}
          {/* While a capture is live, its truth wins: never show a stale
              "Not downloaded (Failed)" / "Processing failed" for the same video. */}
          {!isDownloaded && !liveLike && <span className="badge">Not downloaded ({video.downloadState})</span>}
          {!liveLike && ['Discovered', 'QueuedForDownload', 'Downloading', 'ProcessingAssets', 'Failed'].includes(video.processingState ?? '') && (
            <span className="badge">{video.processingState === 'Failed' ? 'Processing failed' : `Processing: ${video.processingState}`}</span>
          )}
        </div>
        {pct > 0 && (
          <>
            <div style={{ fontSize: 12, color: '#aaa' }}>
              Watched {formatDuration(watchedSecs)}{video.durationSeconds ? ` / ${formatDuration(video.durationSeconds)}` : ''}
            </div>
            <div className="progress-bar" aria-label={`Watched ${pct}%`}>
              <div className="progress-fill" style={{ width: `${pct}%` }} />
            </div>
          </>
        )}
        <div style={{ display: 'flex', gap: 6, marginTop: 8, flexWrap: 'wrap' }}>
          {!isDownloaded && (
            <button
              aria-label={`Download ${video.title}`}
              disabled={downloadState.isLoading}
              onClick={() => download(video.id).unwrap().catch((e: any) => alert(e?.data?.message ?? 'Download failed'))}
            >
              Download
            </button>
          )}
          {video.isCompleted ? (
            <button aria-label={`Mark as unwatched ${video.title}`} onClick={() => markUnwatched(video.id).unwrap().catch(() => {})}>
              Mark as unwatched
            </button>
          ) : (
            <button aria-label={`Mark as watched ${video.title}`} onClick={() => markWatched(video.id).unwrap().catch(() => {})}>
              Mark as watched
            </button>
          )}
          <DeleteVideoButton videoId={video.id} videoTitle={video.title} />
          {playlistId ? (
            <button aria-label={`Remove ${video.title} from playlist`} onClick={() => removeFromPlaylist(playlistId, video.id, onRemoved)}>
              Remove
            </button>
          ) : (
            <span>
              <select
                aria-label={`Add ${video.title} to playlist`}
                value={selectedPlaylist}
                onChange={(e) => setSelectedPlaylist(e.target.value)}
                style={{ maxWidth: 140 }}
              >
                <option value="">Add to playlist…</option>
                {(playlists.data ?? []).map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
              </select>
              <button
                aria-label={`Confirm add ${video.title} to playlist`}
                disabled={!selectedPlaylist}
                onClick={() => {
                  if (!selectedPlaylist) return;
                  addToPlaylist({ playlistId: selectedPlaylist, videoId: video.id }).unwrap()
                    .then((r) => { setSelectedPlaylist(''); if (!r.added) alert('Already in that playlist'); })
                    .catch((e: any) => alert(e?.data?.message ?? 'Add failed'));
                }}
              >
                Add
              </button>
            </span>
          )}
        </div>
      </div>
    </div>
  );
}

function useRemovePlaylistVideoMutationShim(): [(playlistId: string, videoId: string, done?: () => void) => void] {
  const [remove] = useRemovePlaylistVideoMutation();
  return [
    (playlistId: string, videoId: string, done?: () => void) => {
      remove({ playlistId, videoId }).unwrap().then(() => done?.()).catch((e: any) => alert(e?.data?.message ?? 'Remove failed'));
    },
  ];
}