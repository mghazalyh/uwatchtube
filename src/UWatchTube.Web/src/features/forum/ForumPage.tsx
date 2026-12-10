import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { useChannelsQuery, useForumVideosQuery, useMarkVideoThreadsReadMutation, useRefreshCommentsMutation } from '../../api/api';
import { formatDate } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';
import type { ForumVideoDto } from '../../api/types';

const SORTS = [
  { value: 'active', label: 'Active' },
  { value: 'new', label: 'New' },
  { value: 'threads', label: 'Most threads' },
];

/**
 * Forum index: video titles only — one row per video with thread/reply
 * counts. No comment text here; full reading lives on the video thread page.
 */
export function ForumPage() {
  const [page, setPage] = useState(1);
  const [search, setSearch] = useState('');
  const [channelId, setChannelId] = useState('');
  const [sort, setSort] = useState('active');
  const [hideRead, setHideRead] = useState(true);
  const channels = useChannelsQuery();
  const feed = useForumVideosQuery({
    page, pageSize: 20,
    search: search || undefined,
    channelId: channelId || undefined,
    sort, hideRead,
  });
  const [markRead] = useMarkVideoThreadsReadMutation();
  const [refresh] = useRefreshCommentsMutation();

  const reset = (patch: Partial<{ search: string; channelId: string; sort: string }>) => {
    if (patch.search !== undefined) setSearch(patch.search);
    if (patch.channelId !== undefined) setChannelId(patch.channelId);
    if (patch.sort !== undefined) setSort(patch.sort);
    setPage(1);
  };

  return (
    <div className="forum-page">
      <h1>Forum</h1>
      <p style={{ fontSize: 13, color: '#aaa', marginTop: -8 }}>
        Videos with discussion. Open one for the full thread.
      </p>
      <div className="filters">
        <input aria-label="Search videos" placeholder="Search video, channel" value={search} enterKeyHint="search" onKeyDown={(e) => { if (e.key === 'Enter') (e.target as HTMLInputElement).blur(); }} onChange={(e) => reset({ search: e.target.value })} />
        <select aria-label="Channel filter" value={channelId} onChange={(e) => reset({ channelId: e.target.value })}>
          <option value="">All channels</option>
          {(channels.data ?? []).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select>
        <label style={{ display: 'inline-flex', gap: 4, alignItems: 'center', fontSize: 13 }}>
          <input type="checkbox" aria-label="Hide read videos" checked={hideRead} onChange={(e) => { setHideRead(e.target.checked); setPage(1); }} />
          Hide read
        </label>
      </div>
      <div className="filters" role="tablist" aria-label="Sort videos">
        {SORTS.map((s) => (
          <button key={s.value} role="tab" aria-selected={sort === s.value} onClick={() => reset({ sort: s.value })}>{s.label}</button>
        ))}
      </div>
      {feed.isLoading && <Loading label="Loading videos…" />}
      {(feed.error || !feed.data) && !feed.isLoading && <ApiError message="Failed to load forum." onRetry={feed.refetch} />}
      {feed.data && (
        <>
          <p style={{ fontSize: 13, color: '#aaa' }}>{feed.data.total} video(s) with discussion</p>
          {feed.data.items.length === 0 && <p>No videos. {hideRead ? 'Try unchecking “Hide read”.' : ''}</p>}
          <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
            {feed.data.items.map((v) => (
              <VideoRow
                key={v.videoId}
                video={v}
                onMarkRead={() => markRead(v.videoId).unwrap().catch(() => {})}
                onRefresh={() => refresh(v.videoId).unwrap().catch((e: any) => alert(e?.data?.message ?? 'Refresh failed'))}
              />
            ))}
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

function VideoRow({ video, onMarkRead, onRefresh }: {
  video: ForumVideoDto; onMarkRead: () => void; onRefresh: () => void;
}) {
  return (
    <article className="comment-thread">
      <h2 style={{ margin: 0, fontSize: 18 }}>
        <Link to={`/forum/video/${video.videoId}`}>{video.videoTitle}</Link>
      </h2>
      <div className="comment-meta">
        <span
          aria-label={video.isWatched ? 'Video watched' : 'Video unwatched'}
          title={video.isWatched ? 'You have watched this video' : 'You have not watched this video'}
          style={{
            display: 'inline-block', padding: '1px 8px', borderRadius: 10, fontSize: 12,
            fontWeight: 700, marginRight: 8,
            background: video.isWatched ? '#1f6f2e' : '#5a4a00', color: '#fff',
          }}
        >
          {video.isWatched ? 'Watched' : 'Unwatched'}
        </span>
        {video.channelName} · {video.threadCount} {video.threadCount === 1 ? 'thread' : 'threads'} ·{' '}
        {video.replyCount} {video.replyCount === 1 ? 'reply' : 'replies'}
        {video.unreadCount > 0 ? ` · ${video.unreadCount} unread` : ' · all read'} ·{' '}
        {video.lastActivityAtUtc ? formatDate(video.lastActivityAtUtc) : ''}
      </div>
      <div className="comment-actions">
        <Link to={`/forum/video/${video.videoId}`} className="comment-action-btn" aria-label={`Open threads for ${video.videoTitle}`}>
          Open threads →
        </Link>
        <button type="button" aria-label={`Refresh comments for ${video.videoTitle}`} title="Fetch the latest comments from YouTube" onClick={onRefresh} className="comment-action-btn">
          Refresh
        </button>
        <button type="button" aria-label={`Mark threads read for ${video.videoTitle}`} onClick={onMarkRead} className="comment-action-btn">
          Mark read
        </button>
      </div>
    </article>
  );
}
