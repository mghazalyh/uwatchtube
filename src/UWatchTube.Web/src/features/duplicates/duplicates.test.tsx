import { describe, expect, it, vi } from 'vitest';
import { render, screen, cleanup, fireEvent } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { DuplicatesPage } from './DuplicatesPage';

const audit = {
  pairs: [
    {
      a: { videoId: 'a1', youtubeVideoId: 'ya1', title: 'Original Vid', channelName: 'Chan One', channelId: 'c1', durationSeconds: 3600, publishedAtUtc: '2026-09-01T00:00:00Z' },
      b: { videoId: 'b1', youtubeVideoId: 'yb1', title: 'Reupload Vid', channelName: 'Chan Two', channelId: 'c2', durationSeconds: 3610, publishedAtUtc: '2026-09-02T00:00:00Z' },
      score: 0.97, sameChannel: false,
    },
    {
      a: { videoId: 'a2', youtubeVideoId: 'ya2', title: 'Clip A', channelName: 'Chan One', channelId: 'c1', durationSeconds: 600, publishedAtUtc: null },
      b: { videoId: 'b2', youtubeVideoId: 'yb2', title: 'Clip B', channelName: 'Chan One', channelId: 'c1', durationSeconds: 610, publishedAtUtc: null },
      score: 0.82, sameChannel: true,
    },
  ],
  scannedVideos: 10, comparedPairs: 45, minScore: 0.8,
  duplicateThreshold: 0.9, possibleThreshold: 0.8, truncated: false, totalVideos: 20,
};

let queryArgs: any = null;
vi.mock('../../api/api', () => ({
  useChannelsQuery: () => ({ data: [], isLoading: false, error: null, refetch: () => {} }),
  useDuplicatesAuditQuery: (args: any, opts: any) => {
    queryArgs = args;
    if (opts?.skip) return { data: undefined, isLoading: false, isFetching: false, error: null, refetch: () => {} };
    return { data: audit, isLoading: false, isFetching: false, error: null, refetch: () => {} };
  },
  useBackfillCaptionsMutation: () => [() => ({ unwrap: () => Promise.resolve({ queued: 7 }) }), { isLoading: false }],
}));

describe('DuplicatesPage', () => {
  it('runs the check on demand and shows ranked cross-channel pairs', () => {
    render(<MemoryRouter><DuplicatesPage /></MemoryRouter>);
    expect(screen.getByText('Duplicates')).toBeInTheDocument();
    expect(screen.getByLabelText('Cross-channel only')).toBeChecked();
    // Nothing fetched before Run.
    expect(screen.queryByText('Original Vid')).not.toBeInTheDocument();
    fireEvent.click(screen.getByText('Run check'));
    expect(queryArgs.crossChannelOnly).toBe(true);
    expect(screen.getByText('Original Vid')).toBeInTheDocument();
    expect(screen.getByText('Reupload Vid')).toBeInTheDocument();
    expect(screen.getByText(/97% duplicate/)).toBeInTheDocument();
    expect(screen.getByText('cross-channel')).toBeInTheDocument();
    expect(screen.getByText(/10 of 20 videos fingerprinted/)).toBeInTheDocument();
    cleanup();
  });

  it('sensitivity toggle filters to duplicates only', () => {
    render(<MemoryRouter><DuplicatesPage /></MemoryRouter>);
    fireEvent.click(screen.getByText('Run check'));
    expect(screen.getByText('Clip A')).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Sensitivity'), { target: { value: 'duplicates' } });
    expect(screen.queryByText('Clip A')).not.toBeInTheDocument();
    expect(screen.getByText('Original Vid')).toBeInTheDocument();
    cleanup();
  });

  it('backfill button queues missing-caption fetches', async () => {
    render(<MemoryRouter><DuplicatesPage /></MemoryRouter>);
    fireEvent.click(screen.getByText('Backfill missing captions'));
    await screen.findByText(/7 video\(s\) queued for caption fetch/);
    cleanup();
  });
});
