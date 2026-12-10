import React, { useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { useForumFeedQuery, useMarkVideoThreadsReadMutation, useVideoQuery } from '../../api/api';
import { ApiError, Loading } from '../../components/Shell';
import { RefreshVideoCommentsButton } from './CommentWidgets';
import { ForumThread } from './ForumThread';

const SORTS = [
  { value: 'top', label: 'Top' },
  { value: 'new', label: 'New' },
  { value: 'replies', label: 'Most replies' },
];

/**
 * A video's whole comment thread as its own page: always-visible player, small
 * thumbnail, every top-level comment with nested replies — nothing collapsed.
 */
export function VideoThreadPage() {
  const { videoId = '' } = useParams();
  const [page, setPage] = useState(1);
  const [sort, setSort] = useState('top');
  const [hideRead, setHideRead] = useState(true);
  const [showHidden, setShowHidden] = useState(false);
  const video = useVideoQuery(videoId);
  const feed = useForumFeedQuery({
    page, pageSize: 50, videoId: videoId || undefined, sort, hideRead, showHidden,
  });
  const v = video.data?.video;
  const [markAllRead] = useMarkVideoThreadsReadMutation();

  return (
    <div className="forum-page">
      <Link to="/forum">← Forum</Link>
      <h1 style={{ fontSize: 22 }}>{v?.title ?? 'Comments'}</h1>
      <div className="video-thread-header">
        {v?.thumbnailUrl && (
          <img src={v.thumbnailUrl} alt="" loading="lazy" className="video-thread-thumb" />
        )}
        <div style={{ fontSize: 13, color: '#aaa' }}>
          <div>{v?.channelName}</div>
          <div>
            {v && (
              <span
                aria-label={v.isCompleted ? 'Video watched' : 'Video unwatched'}
                title={v.isCompleted ? 'You have watched this video' : 'You have not watched this video'}
                style={{
                  display: 'inline-block', padding: '1px 8px', borderRadius: 10, fontSize: 12,
                  fontWeight: 700, marginRight: 8,
                  background: v.isCompleted ? '#1f6f2e' : '#5a4a00', color: '#fff',
                }}
              >
                {v.isCompleted ? 'Watched' : 'Unwatched'}
              </span>
            )}
            {feed.data
              ? `${feed.data.videoTotalComments ?? feed.data.total} comment(s) total · ${feed.data.total} thread(s)`
              : '…'}
            {v && <Link to={`/videos/${v.id}`} style={{ marginLeft: 8 }}>Open video →</Link>}
          </div>
          {videoId && (
            <div style={{ marginTop: 4, display: 'flex', gap: 8 }}>
              <RefreshVideoCommentsButton videoId={videoId} videoTitle={v?.title} />
              <button
                type="button"
                aria-label={`Mark threads read for ${v?.title ?? 'this video'}`}
                onClick={() => markAllRead(videoId).unwrap().then(() => feed.refetch()).catch(() => {})}
                className="comment-action-btn"
              >
                Mark read
              </button>
            </div>
          )}
          {v && (
            <video
              src={v.streamUrl}
              controls
              playsInline
              preload="none"
              style={{ width: '100%', maxWidth: 640, marginTop: 8 }}
            />
          )}
        </div>
      </div>
      <div className="filters" role="tablist" aria-label="Sort threads">
        {SORTS.map((s) => (
          <button key={s.value} role="tab" aria-selected={sort === s.value} onClick={() => { setSort(s.value); setPage(1); }}>{s.label}</button>
        ))}
        <label style={{ display: 'inline-flex', gap: 4, alignItems: 'center', fontSize: 13 }}>
          <input type="checkbox" aria-label="Hide read threads" checked={hideRead} onChange={(e) => { setHideRead(e.target.checked); setPage(1); }} />
          Hide read
        </label>
        <label style={{ display: 'inline-flex', gap: 4, alignItems: 'center', fontSize: 13 }}>
          <input type="checkbox" aria-label="Show hidden threads" checked={showHidden} onChange={(e) => { setShowHidden(e.target.checked); setPage(1); }} />
          Show hidden
        </label>
      </div>
      {feed.isLoading && <Loading label="Loading threads…" />}
      {(feed.error || !feed.data) && !feed.isLoading && <ApiError message="Failed to load threads." onRetry={feed.refetch} />}
      {feed.data && (
        <>
          {feed.data.items.length === 0 && <p>No threads yet.</p>}
          <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>
            {feed.data.items.map((t) => <ForumThread key={t.id} thread={t} hideVideo />)}
          </div>
          <div style={{ marginTop: 12, display: 'flex', gap: 8, alignItems: 'center' }}>
            <button disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>Prev</button>
            <span>Page {feed.data.page} · {feed.data.total} total</span>
            <button disabled={feed.data.items.length < feed.data.pageSize} onClick={() => setPage((p) => p + 1)}>Next</button>
          </div>
        </>
      )}
    </div>
  );
}
