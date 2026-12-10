import { describe, expect, it, vi } from 'vitest';
import { render, screen, cleanup, fireEvent } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { ForumPage } from './ForumPage';

const videos = {
  items: [
    {
      videoId: 'v1', videoTitle: 'Vid One', channelName: 'Chan', channelId: 'c1',
      threadCount: 2, replyCount: 3, unreadCount: 2, lastActivityAtUtc: '2026-09-14T02:00:00Z',
      isWatched: false,
    },
    {
      videoId: 'v2', videoTitle: 'Vid Two', channelName: 'Chan', channelId: 'c1',
      threadCount: 1, replyCount: 0, unreadCount: 0, lastActivityAtUtc: '2026-09-13T00:00:00Z',
      isWatched: true,
    },
  ],
  page: 1, pageSize: 20, total: 2,
};

vi.mock('../../api/api', () => ({
  useChannelsQuery: () => ({ data: [], isLoading: false, error: null, refetch: () => {} }),
  useForumVideosQuery: () => ({ data: videos, isLoading: false, error: null, refetch: () => {} }),
  useMarkVideoThreadsReadMutation: () => [() => ({ unwrap: () => Promise.resolve({ marked: 2 }) })],
  useRefreshCommentsMutation: () => [() => ({ unwrap: () => Promise.resolve([]) }), { isLoading: false }],
}));

describe('ForumPage video index', () => {
  it('lists video titles only, no comment text', () => {
    render(<MemoryRouter><ForumPage /></MemoryRouter>);
    expect(screen.getByRole('heading', { name: 'Forum' })).toBeInTheDocument();
    expect(screen.getByText('Vid One')).toBeInTheDocument();
    expect(screen.getByText('Vid Two')).toBeInTheDocument();
    expect(screen.getByText(/2 threads/)).toBeInTheDocument();
    expect(screen.getByText(/all read/)).toBeInTheDocument();
    // Watched state per video row.
    expect(screen.getByLabelText('Video unwatched')).toHaveTextContent('Unwatched');
    expect(screen.getByLabelText('Video watched')).toHaveTextContent('Watched');
    // No comment bodies on the index.
    expect(screen.queryByText('hot take')).not.toBeInTheDocument();
    cleanup();
  });

  it('has sort tabs, filters, and per-video actions', () => {
    render(<MemoryRouter><ForumPage /></MemoryRouter>);
    for (const tab of ['Active', 'New', 'Most threads']) {
      expect(screen.getByRole('tab', { name: tab })).toBeInTheDocument();
    }
    expect(screen.getByLabelText('Hide read videos')).toBeChecked();
    expect(screen.getAllByLabelText(/Refresh comments for /).length).toBe(2);
    expect(screen.getAllByLabelText(/Mark threads read for /).length).toBe(2);
    expect(screen.getAllByLabelText(/Open threads for /).length).toBe(2);
    fireEvent.click(screen.getAllByLabelText(/Mark threads read for /)[0]);
    cleanup();
  });
});
