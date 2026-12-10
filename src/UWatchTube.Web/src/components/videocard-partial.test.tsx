import { describe, expect, it, vi } from 'vitest';
import { render, screen, cleanup } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { VideoCard } from './VideoCard';
import type { VideoDto } from '../api/types';

vi.mock('../api/api', () => ({
  useDownloadVideoMutation: () => [() => ({ unwrap: () => Promise.resolve({}) }), { isLoading: false }],
  useDeleteVideoMutation: () => [() => ({ unwrap: () => Promise.resolve({ deleted: true, filesDeleted: 0 }) }), { isLoading: false }],
  useMarkWatchedMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useMarkUnwatchedMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  usePlaylistsQuery: () => ({ data: [] }),
  useAddPlaylistVideoMutation: () => [() => ({ unwrap: () => Promise.resolve({ added: true }) })],
  useRemovePlaylistVideoMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
}));

const base: VideoDto = {
  id: 'v1', youtubeVideoId: 'abc123', title: 'Test live', channelId: 'c1',
  channelName: 'Chan', videoType: 'Live', liveStatus: 'was_live',
  streamUrl: '/api/v1/videos/v1/stream', hasCaptions: false,
  isDuplicate: false, duplicateState: 'Unique',
  watchPosition: 0, watchPercentage: 0, isCompleted: false,
  downloadState: 'Downloaded', processingState: 'Ready', thumbnailState: 'Available',
  isCurrentlyLive: false, isActuallyRecording: false,
};

describe('VideoCard partial capture', () => {
  it('shows PARTIAL CAPTURE badge with reason for partial videos', () => {
    render(<MemoryRouter><VideoCard video={{ ...base, isPartialCapture: true, captureNote: 'ERROR: removed for violating ToS' }} /></MemoryRouter>);
    const badge = screen.getByText('PARTIAL CAPTURE');
    expect(badge).toBeInTheDocument();
    expect(badge).toHaveAttribute('title', 'ERROR: removed for violating ToS');
    cleanup();
  });

  it('shows no partial badge for complete videos', () => {
    render(<MemoryRouter><VideoCard video={base} /></MemoryRouter>);
    expect(screen.queryByText('PARTIAL CAPTURE')).not.toBeInTheDocument();
    cleanup();
  });
});
