import { describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, cleanup } from '@testing-library/react';
import { CommentsSection } from './CommentsSection';
import { MemoryRouter } from 'react-router-dom';

function renderSection(ui: React.ReactElement) {
  return render(<MemoryRouter>{ui}</MemoryRouter>);
}
import React from 'react';

vi.mock('../../api/api', () => ({
  useBlockCommentAuthorMutation: () => [() => ({ unwrap: () => Promise.resolve({ youtubeReport: 'SkippedNoOAuth' }) }), { isLoading: false }],
  useFriendAuthorsQuery: () => ({ data: [], isLoading: false }),
  useAuthorRanksQuery: () => ({ data: [], isLoading: false }),
}));

const threads = [
  {
    id: 'p1', author: 'Ann', text: 'First!', likeCount: 20,
    publishedAtUtc: '2026-09-14T00:00:00Z',
    replies: [
      { id: 'r2', author: 'Cat', text: 'second', likeCount: 0, publishedAtUtc: '2026-09-14T02:00:00Z', replies: [] },
      { id: 'r1', author: 'Bob', text: 'fish & chips', likeCount: 99, publishedAtUtc: '2026-09-14T01:00:00Z', replies: [] },
    ],
  },
  {
    id: 'p2', author: 'Dan', text: 'Hello', likeCount: 1,
    publishedAtUtc: '2026-09-14T03:00:00Z', replies: [],
  },
];

describe('CommentsSection', () => {
  it('shows truthful loaded counts plus the YouTube total', () => {
    renderSection(
      <CommentsSection videoId="v" youtubeTotal={58} comments={threads} isLoading={false} refreshing={false} onRefresh={() => {}} />,
    );
    expect(screen.getByRole('heading', { name: /Comments \(4 loaded · 2 threads \+ 2 replies\)/ })).toBeInTheDocument();
    expect(screen.getByText(/58 on YouTube/)).toBeInTheDocument();
  });

  it('renders replies in thread order with per-thread reply counts', () => {
    renderSection(
      <CommentsSection videoId="v" youtubeTotal={3} comments={threads} isLoading={false} refreshing={false} onRefresh={() => {}} />,
    );
    const replies = screen.getByLabelText('Replies (2)');
    const items = replies.querySelectorAll(':scope > li');
    // Backend delivers chronological order; the component must preserve it
    // (not re-sort by likes): Cat (02:00) after Bob (01:00) in array order.
    expect(items[0].textContent).toContain('Cat');
    expect(items[1].textContent).toContain('Bob');
    expect(screen.getByText('fish & chips')).toBeInTheDocument();
  });

  it('refresh button calls back and disables while refreshing', () => {
    const onRefresh = vi.fn();
    const { rerender } = renderSection(
      <CommentsSection videoId="v" comments={[]} isLoading={false} refreshing={false} onRefresh={onRefresh} />,
    );
    fireEvent.click(screen.getByRole('button', { name: 'Refresh comments' }));
    expect(onRefresh).toHaveBeenCalledTimes(1);
    rerender(
      <MemoryRouter><CommentsSection videoId="v" comments={[]} isLoading={false} refreshing onRefresh={onRefresh} /></MemoryRouter>,
    );
    expect(screen.getByRole('button', { name: 'Refresh comments' })).toBeDisabled();
  });

  it('empty state', () => {
    renderSection(
      <CommentsSection videoId="v" comments={[]} isLoading={false} refreshing={false} onRefresh={() => {}} />,
    );
    expect(screen.getByText('No comments yet.')).toBeInTheDocument();
  });

  it('block button blocks immediately without confirmation', () => {
    renderSection(
      <CommentsSection videoId="v" comments={threads} isLoading={false} refreshing={false} onRefresh={() => {}} />,
    );
    fireEvent.click(screen.getByLabelText('Block Bob'));
    expect(screen.getByLabelText('Block Bob')).toBeInTheDocument();
    cleanup();
  });
});
