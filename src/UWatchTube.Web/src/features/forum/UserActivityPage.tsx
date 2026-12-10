import React, { useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { useAuthorActivityQuery } from '../../api/api';
import { formatDate } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';
import { FriendToggle } from './CommentWidgets';

/**
 * Everything one author said across all videos, newest first — with a
 * friend toggle. Friend names render red everywhere.
 */
export function UserActivityPage() {
  const { author = '' } = useParams();
  const name = decodeURIComponent(author);
  const [page, setPage] = useState(1);
  const activity = useAuthorActivityQuery({ author: name, page, pageSize: 30 });
  const initial = name ? name.trim().replace(/^@+/, '').slice(0, 1).toUpperCase() : '?';

  return (
    <div className="forum-page">
      <Link to="/forum">← Forum</Link>
      <div style={{ display: 'flex', gap: 12, alignItems: 'center', margin: '8px 0' }}>
        <div
          aria-hidden="true"
          style={{
            width: 48, height: 48, borderRadius: '50%', background: '#3d3d3d',
            display: 'flex', alignItems: 'center', justifyContent: 'center',
            fontSize: 22, fontWeight: 700,
          }}
        >
          {initial}
        </div>
        <div>
          <h1 style={{ margin: 0, fontSize: 22 }}>{name}</h1>
          <div style={{ fontSize: 13, color: '#aaa' }}>
            {activity.data ? (
              <>
                {activity.data.threadCount} threads · {activity.data.replyCount} replies · {activity.data.totalLikes} likes
                {activity.data.isFriend && <> · <span className="comment-friend">★ friend</span></>}
              </>
            ) : '…'}
          </div>
        </div>
        <div style={{ marginLeft: 'auto' }}>
          <FriendToggle author={name} />
        </div>
      </div>
      {activity.isLoading && <Loading label="Loading activity…" />}
      {(activity.error || !activity.data) && !activity.isLoading && (
        <ApiError message="Failed to load activity." onRetry={activity.refetch} />
      )}
      {activity.data && (
        <>
          {activity.data.items.length === 0 && <p>No comments found for {name}.</p>}
          <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>
            {activity.data.items.map((c) => (
              <article key={c.commentId} className="comment-thread">
                <div className="comment-meta">
                  <span className={activity.data!.isFriend ? 'comment-author comment-friend' : 'comment-author'}>
                    {c.author}
                  </span>{' '}
                  <span className="comment-subtle">
                    {c.likeCount} {c.likeCount === 1 ? 'like' : 'likes'} · {formatDate(c.publishedAtUtc)} ·{' '}
                    {c.isThread ? 'thread' : 'reply'} · <Link to={`/videos/${c.videoId}`}>{c.videoTitle}</Link> · {c.channelName}
                  </span>
                </div>
                <div className="comment-body">{c.text}</div>
              </article>
            ))}
          </div>
          <div style={{ marginTop: 12, display: 'flex', gap: 8, alignItems: 'center' }}>
            <button disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>Prev</button>
            <span>Page {activity.data.page} · {activity.data.total} total</span>
            <button disabled={activity.data.items.length < activity.data.pageSize} onClick={() => setPage((p) => p + 1)}>Next</button>
          </div>
        </>
      )}
    </div>
  );
}
