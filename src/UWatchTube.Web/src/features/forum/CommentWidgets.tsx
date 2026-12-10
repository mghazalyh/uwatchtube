import React, { useMemo } from 'react';
import { Link } from 'react-router-dom';
import { useAddFriendMutation, useAuthorRanksQuery, useBlockCommentAuthorMutation, useFriendAuthorsQuery, useRefreshCommentsMutation, useRemoveFriendMutation } from '../../api/api';

export function normAuthor(name?: string | null): string {
  return (name ?? '').trim().replace(/^@+/, '').toLowerCase();
}

/** Friend identity shared by every comment surface (red names link to activity). */
export function useFriendSet(): { names: Set<string>; ids: Set<string>; loading: boolean } {
  const q = useFriendAuthorsQuery();
  return useMemo(() => ({
    names: new Set((q.data ?? []).map((f) => normAuthor(f.authorName))),
    ids: new Set((q.data ?? []).map((f) => f.authorChannelId ?? '').filter(Boolean)),
    loading: q.isLoading,
  }), [q.data, q.isLoading]);
}

export function isFriendOf(
  set: { names: Set<string>; ids: Set<string> },
  author?: string | null, authorChannelId?: string | null,
): boolean {
  if (authorChannelId && set.ids.has(authorChannelId)) return true;
  return set.names.has(normAuthor(author));
}

export function CommentAuthor({ author, authorChannelId, tier, channelId }: {
  author: string; authorChannelId?: string | null; tier?: string | null; channelId?: string | null;
}) {
  const friends = useFriendSet();
  const friend = isFriendOf(friends, author, authorChannelId);
  const ranks = useAuthorRanksQuery(channelId ?? '', { skip: !channelId });
  const resolvedTier = tier !== undefined ? tier : tierForAuthor(ranks.data, author, authorChannelId);
  return (
    <>
      <Link
        to={`/forum/user/${encodeURIComponent(author)}`}
        title={friend ? 'Friend — view activity' : 'View activity'}
        className={friend ? 'comment-author comment-friend' : 'comment-author'}
      >
        {author}
      </Link>
      {resolvedTier && <TierBadge tier={resolvedTier} />}
    </>
  );
}

export function tierForAuthor(
  ranks: { author: string; authorChannelId?: string | null; tier?: string | null }[] | undefined,
  author?: string | null, authorChannelId?: string | null,
): string | null {
  if (!ranks) return null;
  const norm = normAuthor(author);
  const hit = ranks.find((r) =>
    (authorChannelId && r.authorChannelId === authorChannelId) || normAuthor(r.author) === norm);
  return hit?.tier ?? null;
}

export function TierBadge({ tier }: { tier: string }) {
  const label = tier === 'top1' ? 'TOP 1%' : tier === 'top5' ? 'TOP 5%' : tier === 'top10' ? 'TOP 10%' : tier;
  return <span className={`comment-tier comment-tier-${tier}`} title="Top commenter on this channel">{label}</span>;
}

export function CommentAction({ label, title, onClick, disabled, children }: {
  label: string; title?: string; onClick: () => void; disabled?: boolean; children: React.ReactNode;
}) {
  return (
    <button type="button" aria-label={label} title={title ?? label} disabled={disabled} onClick={onClick} className="comment-action-btn">
      {children}
    </button>
  );
}

export function BlockButton({ author, youtubeCommentId, videoId }: {
  author: string; youtubeCommentId?: string | null; videoId?: string;
}) {
  const [blockAuthor, state] = useBlockCommentAuthorMutation();
  const block = () => {
    blockAuthor({ authorName: author, youtubeCommentId: youtubeCommentId ?? undefined, videoId })
      .unwrap()
      .then((r: any) => {
        if (r?.youtubeReport && r.youtubeReport !== 'SkippedNoOAuth' && r.youtubeReport !== 'Applied') {
          alert(`Blocked locally. YouTube report: ${r.youtubeReport}`);
        }
      })
      .catch((e: any) => alert(e?.data?.message ?? 'Block failed'));
  };
  return (
    <CommentAction label={`Block ${author}`} title={`Block ${author} (hide their comments everywhere)`} disabled={state.isLoading} onClick={block}>
      Block
    </CommentAction>
  );
}

export function FriendToggle({ author, authorChannelId }: { author: string; authorChannelId?: string | null }) {
  const friends = useFriendAuthorsQuery();
  const [add, addState] = useAddFriendMutation();
  const [remove, removeState] = useRemoveFriendMutation();
  const rows = friends.data ?? [];
  const existing = rows.find((f) =>
    (authorChannelId && f.authorChannelId === authorChannelId) || normAuthor(f.authorName) === normAuthor(author));
  const busy = addState.isLoading || removeState.isLoading;
  if (existing) {
    return (
      <button
        aria-label={`Remove friend ${author}`}
        disabled={busy}
        onClick={() => remove(existing.id).unwrap().catch(() => alert('Remove failed'))}
      >
        ★ Friend — remove
      </button>
    );
  }
  return (
    <button
      aria-label={`Add friend ${author}`}
      disabled={busy}
      onClick={() => add({ authorName: author, authorChannelId: authorChannelId ?? undefined }).unwrap().catch(() => alert('Add failed'))}
    >
      ☆ Add friend
    </button>
  );
}

/** Pulls the latest YouTube comments for one video into the forum. */
export function RefreshVideoCommentsButton({ videoId, videoTitle }: { videoId: string; videoTitle?: string }) {
  const [refresh, state] = useRefreshCommentsMutation();
  return (
    <button
      type="button"
      aria-label={`Refresh comments for ${videoTitle ?? 'video'}`}
      title="Fetch the latest comments from YouTube"
      disabled={state.isLoading}
      onClick={() => refresh(videoId).unwrap().catch((e: any) => alert(e?.data?.message ?? 'Refresh failed'))}
      className="comment-action-btn"
    >
      {state.isLoading ? 'Refreshing…' : 'Refresh'}
    </button>
  );
}
