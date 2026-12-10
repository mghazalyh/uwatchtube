import { describe, expect, it, vi } from 'vitest';
import { render, screen, cleanup, fireEvent } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { VideoThreadPage } from './VideoThreadPage';
import { UserActivityPage } from './UserActivityPage';

const thread = {
  id: 't1', author: 'Hot', text: 'hot take', likeCount: 50,
  publishedAtUtc: '2026-09-14T00:00:00Z', youtubeCommentId: 'yt1',
  videoId: 'v1', videoTitle: 'Vid One', channelName: 'Chan', channelId: 'c1',
  replyCount: 1, lastReplyAtUtc: null, isRead: false, isHidden: false,
};

vi.mock('../../api/api', () => ({
  useVideoQuery: () => ({
    data: {
      video: {
        id: 'v1', title: 'Vid One', channelName: 'Chan', thumbnailUrl: '/thumb.jpg',
        streamUrl: '/stream.mp4', downloadState: 'Downloaded', isCompleted: true,
      },
    }, isLoading: false, error: null, refetch: () => {},
  }),
  useForumFeedQuery: () => ({
    data: { items: [thread], page: 1, pageSize: 50, total: 1, blockedHidden: 0, readHidden: 0, hiddenHidden: 0, videoTotalComments: 3 },
    isLoading: false, error: null, refetch: () => {},
  }),
  useForumThreadQuery: () => ({ data: { thread, replies: [] }, isLoading: false }),
  useAuthorActivityQuery: () => ({
    data: {
      author: 'Hot', threadCount: 1, replyCount: 2, totalLikes: 53,
      items: [
        {
          commentId: 'c1', author: 'Hot', text: 'hot take', likeCount: 50,
          publishedAtUtc: '2026-09-14T00:00:00Z', youtubeCommentId: 'yt1',
          videoId: 'v1', videoTitle: 'Vid One', channelName: 'Chan', isThread: true,
        },
      ],
      page: 1, pageSize: 30, total: 1, isFriend: true,
    },
    isLoading: false, error: null, refetch: () => {},
  }),
  useChannelsQuery: () => ({ data: [], isLoading: false, error: null, refetch: () => {} }),
  useMarkThreadReadMutation: () => [() => ({ unwrap: () => Promise.resolve({}) })],
  useMarkThreadUnreadMutation: () => [() => ({ unwrap: () => Promise.resolve({}) })],
  useMarkVideoThreadsReadMutation: () => [() => ({ unwrap: () => Promise.resolve({ marked: 1 }) })],
  useRefreshCommentsMutation: () => [() => ({ unwrap: () => Promise.resolve([]) }), { isLoading: false }],
  useHideThreadMutation: () => [() => ({ unwrap: () => Promise.resolve({}) })],
  useUnhideThreadMutation: () => [() => ({ unwrap: () => Promise.resolve({}) })],
  useBlockCommentAuthorMutation: () => [() => ({ unwrap: () => Promise.resolve({}) }), { isLoading: false }],
  useFriendAuthorsQuery: () => ({
    data: [{ id: 'f1', authorChannelId: null, authorName: 'Hot', createdAtUtc: '2026-09-20T00:00:00Z' }],
    isLoading: false,
  }),
  useAuthorRanksQuery: () => ({ data: [], isLoading: false }),
  useAddFriendMutation: () => [() => ({ unwrap: () => Promise.resolve({}) }), { isLoading: false }],
  useRemoveFriendMutation: () => [() => ({ unwrap: () => Promise.resolve({}) }), { isLoading: false }],
}));

describe('VideoThreadPage', () => {
  it('shows always-visible player, small thumb, and all threads with hide toggle', () => {
    render(
      <MemoryRouter initialEntries={['/forum/video/v1']}>
        <Routes><Route path="/forum/video/:videoId" element={<VideoThreadPage />} /></Routes>
      </MemoryRouter>,
    );
    expect(screen.getByText('hot take')).toBeInTheDocument();
    expect(screen.getByLabelText('Hide read threads')).toBeInTheDocument();
    expect(screen.getByLabelText('Show hidden threads')).toBeInTheDocument();
    // Player is always rendered; no collapsed <details> anywhere.
    expect(document.querySelector('video')).not.toBeNull();
    expect(document.querySelector('details')).toBeNull();
    // Watched pill + true total (threads + replies, not just visible threads).
    expect(screen.getByLabelText('Video watched')).toHaveTextContent('Watched');
    expect(screen.getByText('3 comment(s) total · 1 thread(s)')).toBeInTheDocument();
    // Page-level mark-read for the whole video (same shape as the index row).
    expect(screen.getByLabelText('Mark threads read for Vid One')).toHaveTextContent('Mark read');
    expect(screen.getByText('Open video →')).toBeInTheDocument();
    cleanup();
  });
});

describe('UserActivityPage', () => {
  it('shows contributions, friend state, and toggle', () => {
    render(
      <MemoryRouter initialEntries={['/forum/user/Hot']}>
        <Routes><Route path="/forum/user/:author" element={<UserActivityPage />} /></Routes>
      </MemoryRouter>,
    );
    expect(screen.getByRole('heading', { name: 'Hot' })).toBeInTheDocument();
    expect(screen.getByText('hot take')).toBeInTheDocument();
    expect(screen.getByLabelText('Remove friend Hot')).toBeInTheDocument();
    cleanup();
  });

  it('hide/unhide buttons render per thread, no collapse controls', () => {
    render(
      <MemoryRouter initialEntries={['/forum/video/v1']}>
        <Routes><Route path="/forum/video/:videoId" element={<VideoThreadPage />} /></Routes>
      </MemoryRouter>,
    );
    expect(screen.getByLabelText('Hide thread by Hot')).toBeInTheDocument();
    // Body and replies are always visible; no expand/collapse toggles exist.
    expect(screen.getByText('hot take')).toBeInTheDocument();
    expect(screen.queryByLabelText(/Collapse thread/)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/Show replies/)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/Hide replies/)).not.toBeInTheDocument();
    cleanup();
  });
});
