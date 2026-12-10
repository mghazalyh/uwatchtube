import React from 'react';
import { formatDate } from '../../api/types';
import { BlockButton, CommentAuthor } from '../forum/CommentWidgets';

export interface CommentNode {
  id: string;
  author: string;
  text: string;
  likeCount: number;
  publishedAtUtc?: string | null;
  youtubeCommentId?: string | null;
  replies?: CommentNode[] | null;
}

interface Props {
  videoId: string;
  channelId?: string | null;
  /** YouTube's total comment count (threads + replies), when known. */
  youtubeTotal?: number | null;
  comments: CommentNode[] | undefined;
  isLoading: boolean;
  refreshing: boolean;
  onRefresh: () => void;
}

/**
 * Threaded comments with truthful counts. Threads arrive ordered by likes
 * (YouTube-style); replies inside each thread are chronological so the
 * conversation reads in context.
 */
export function CommentsSection({ videoId, channelId, youtubeTotal, comments, isLoading, refreshing, onRefresh }: Props) {
  const threads = comments ?? [];
  const replyCount = threads.reduce((n, c) => n + (c.replies?.length ?? 0), 0);
  const loaded = threads.length + replyCount;
  const heading = isLoading && loaded === 0
    ? 'Comments'
    : `Comments (${loaded} loaded · ${threads.length} ${threads.length === 1 ? 'thread' : 'threads'}${replyCount > 0 ? ` + ${replyCount} ${replyCount === 1 ? 'reply' : 'replies'}` : ''})`;
  const totalNote = youtubeTotal != null && youtubeTotal !== loaded ? ` · ${youtubeTotal} on YouTube` : '';

  return (
    <div>
      <h3>{heading}{totalNote}</h3>
      <button disabled={refreshing} onClick={onRefresh}>
        Refresh comments
      </button>
      {isLoading && <p>Loading comments…</p>}
      {!isLoading && loaded === 0 && <p>No comments yet.</p>}
      <ul aria-label="Comments" className="comment-list">
        {threads.map((c) => (
          <li key={c.id} className="comment-thread">
            <div className="comment-meta">
              <CommentAuthor author={c.author} channelId={channelId} />{' '}
              <span className="comment-subtle">
                {c.likeCount} {c.likeCount === 1 ? 'like' : 'likes'} · {formatDate(c.publishedAtUtc)}
              </span>{' '}
              <BlockButton author={c.author} youtubeCommentId={c.youtubeCommentId} videoId={videoId} />
            </div>
            <div className="comment-body">{c.text}</div>
            {(c.replies ?? []).length > 0 && (
              <ul aria-label={`Replies (${c.replies!.length})`} className="comment-replies">
                {c.replies!.map((r) => (
                  <li key={r.id} className="comment-reply">
                    <div className="comment-meta">
                      <CommentAuthor author={r.author} channelId={channelId} />{' '}
                      <span className="comment-subtle">
                        {r.likeCount} {r.likeCount === 1 ? 'like' : 'likes'} · {formatDate(r.publishedAtUtc)}
                      </span>{' '}
                      <BlockButton author={r.author} youtubeCommentId={r.youtubeCommentId} videoId={videoId} />
                    </div>
                    <div className="comment-body">{r.text}</div>
                  </li>
                ))}
              </ul>
            )}
          </li>
        ))}
      </ul>
    </div>
  );
}
