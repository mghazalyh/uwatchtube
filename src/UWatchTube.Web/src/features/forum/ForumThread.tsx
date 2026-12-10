import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import {
  useForumThreadQuery, useHideThreadMutation,
  useMarkThreadReadMutation, useMarkThreadUnreadMutation, useRefreshCommentsMutation, useUnblockAuthorByNameMutation, useUnhideThreadMutation,
} from '../../api/api';
import type { ForumReplyDto, ForumThreadDto } from '../../api/types';
import { formatDate } from '../../api/types';
import { Loading } from '../../components/Shell';
import { BlockButton, CommentAuthor } from './CommentWidgets';

export function ForumThread({ thread, hideVideo }: { thread: ForumThreadDto; hideVideo?: boolean }) {
  const [markRead] = useMarkThreadReadMutation();
  const [markUnread] = useMarkThreadUnreadMutation();
  const [hide, setHideLocal] = useState(false);
  const detail = useForumThreadQuery(thread.id);

  return (
    <article className="comment-thread" style={{ opacity: thread.isRead ? 0.65 : 1 }}>
      <div className="comment-meta">
        <CommentAuthor author={thread.author} channelId={thread.channelId} />{' '}
        <span className="comment-subtle">
          {thread.likeCount} {thread.likeCount === 1 ? 'like' : 'likes'} · {formatDate(thread.publishedAtUtc)}
        </span>
        {!hideVideo && (
          <> · <Link to={`/forum/video/${thread.videoId}`}>{thread.videoTitle}</Link> · {thread.channelName}</>
        )}
      </div>
      {thread.isHidden
        ? (
          <div className="comment-hidden-note">
            [comment hidden — author blocked]{' '}
            <UnblockAuthorButton author={thread.author} />
          </div>
        )
        : <div className="comment-body">{thread.text}</div>}
      <div className="comment-actions">
        {thread.isRead ? (
          <button type="button" aria-label={`Mark thread by ${thread.author} unread`} onClick={() => markUnread(thread.id).unwrap().catch(() => {})} className="comment-action-btn">
            Mark unread
          </button>
        ) : (
          <button type="button" aria-label={`Mark thread by ${thread.author} read`} onClick={() => markRead(thread.id).unwrap().catch(() => {})} className="comment-action-btn">
            Mark read
          </button>
        )}
        <HideThreadButton threadId={thread.id} author={thread.author} hidden={hide} onToggle={setHideLocal} />
        <RefreshThreadButton videoId={thread.videoId} videoTitle={thread.videoTitle} />
        <BlockButton author={thread.author} youtubeCommentId={thread.youtubeCommentId} videoId={thread.videoId} />
      </div>
      <div style={{ marginTop: 8 }}>
        {detail.isLoading && <Loading label="Loading replies…" />}
        {(detail.data?.replies ?? []).map((r) => (
          <ReplyNode key={r.id} reply={r} videoId={thread.videoId} channelId={thread.channelId} depth={1} />
        ))}
      </div>
    </article>
  );
}

function RefreshThreadButton({ videoId, videoTitle }: { videoId: string; videoTitle: string }) {
  const [refresh, state] = useRefreshCommentsMutation();
  return (
    <button
      type="button"
      aria-label={`Refresh comments for ${videoTitle}`}
      title="Fetch the latest comments from YouTube"
      disabled={state.isLoading}
      onClick={() => refresh(videoId).unwrap().catch((e: any) => alert(e?.data?.message ?? 'Refresh failed'))}
      className="comment-action-btn"
    >
      {state.isLoading ? 'Refreshing…' : 'Refresh'}
    </button>
  );
}

export function ReplyNode({ reply, videoId, channelId, depth }: {
  reply: ForumReplyDto; videoId: string; channelId?: string | null; depth: number;
}) {
  const d = Math.min(depth, 5);
  return (
    <div className={`comment-reply comment-depth-${d}`}>
      {reply.isHidden ? (
        <div className="comment-hidden-note">[comment hidden — author blocked]</div>
      ) : (
        <>
          <div className="comment-meta">
            <CommentAuthor author={reply.author} channelId={channelId} />{' '}
            <span className="comment-subtle">
              {reply.likeCount} {reply.likeCount === 1 ? 'like' : 'likes'} · {formatDate(reply.publishedAtUtc)}
            </span>{' '}
            <BlockButton author={reply.author} youtubeCommentId={reply.youtubeCommentId} videoId={videoId} />
          </div>
          <div className="comment-body">{reply.text}</div>
        </>
      )}
      {(reply.replies ?? []).map((child) => (
        <ReplyNode key={child.id} reply={child} videoId={videoId} channelId={channelId} depth={depth + 1} />
      ))}
    </div>
  );
}

function HideThreadButton({ threadId, author, hidden, onToggle }: {
  threadId: string; author: string; hidden: boolean; onToggle: (v: boolean) => void;
}) {
  const [hide] = useHideThreadMutation();
  const [unhide] = useUnhideThreadMutation();
  const toggle = () => {
    const req = hidden
      ? unhide(threadId).unwrap()
      : hide(threadId).unwrap();
    req.then(() => onToggle(!hidden)).catch(() => alert('Failed'));
  };
  return (
    <button
      type="button"
      aria-label={`${hidden ? 'Unhide' : 'Hide'} thread by ${author}`}
      onClick={toggle}
      className="comment-action-btn"
    >
      {hidden ? 'Unhide' : 'Hide'}
    </button>
  );
}

export function UnblockAuthorButton({ author }: { author: string }) {
  const [unblock, state] = useUnblockAuthorByNameMutation();
  return (
    <button
      type="button"
      aria-label={`Unblock ${author}`}
      disabled={state.isLoading}
      onClick={() => unblock(author).unwrap().catch(() => alert('Unblock failed'))}
      className="comment-action-btn"
    >
      Unblock
    </button>
  );
}
