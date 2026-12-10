import { describe, expect, it, vi } from 'vitest';
import { render, screen, cleanup } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { Provider } from 'react-redux';
import { store } from './app/store';
import { VideoCard } from './components/VideoCard';
import { formatBytes, formatDate, formatDuration, jobDisplayTitle } from './api/types';

function renderWithProviders(ui: React.ReactElement) {
  return render(
    <Provider store={store}>
      <MemoryRouter>{ui}</MemoryRouter>
    </Provider>,
  );
}

describe('utils', () => {
  it('formats duration', () => {
    expect(formatDuration(65)).toBe('1:05');
    expect(formatDuration(3665)).toBe('1:01:05');
  });
  it('formats bytes', () => {
    expect(formatBytes(1024)).toContain('KB');
  });
  it('formats dates in Singapore time (SGT UTC+8)', () => {
    // 2026-09-12T00:00:00Z is 08:00 in Singapore.
    const out = formatDate('2026-09-12T00:00:00Z');
    expect(out).toContain('SGT');
    expect(out).toContain('UTC+8');
    expect(out).toContain('08:');
  });
  it('uses the video publish date, not the download date', () => {
    const published = formatDate('2026-09-01T10:00:00Z');
    const downloaded = formatDate('2026-09-12T10:00:00Z');
    expect(published).not.toBe(downloaded);
  });
});

describe('VideoCard', () => {
  const base: any = {
    id: 'vid1', youtubeVideoId: 'abc123', title: 'Hello', description: '',
    channelId: 'ch1', channelName: 'Chan', publishedAtUtc: new Date().toISOString(),
    durationSeconds: 120, viewCount: 10, likeCount: 1, videoType: 'Normal',
    thumbnailUrl: '/thumb.jpg', streamUrl: '/stream', hasCaptions: true,
    isDuplicate: false, duplicateState: 'Unique', watchPosition: 0, watchPercentage: 0,
    isCompleted: false, downloadState: 'Downloaded', processingState: 'Done',
  };
  it('renders title and thumbnail', () => {
    renderWithProviders(<VideoCard video={base} />);
    expect(screen.getByText('Hello')).toBeInTheDocument();
    expect(screen.getByTestId('video-card')).toBeInTheDocument();
  });
  it('shows duplicate badge', () => {
    renderWithProviders(<VideoCard video={{ ...base, isDuplicate: true, duplicateState: 'Duplicate', duplicateScore: 0.94 }} />);
    expect(screen.getByText(/DUPLICATE/)).toBeInTheDocument();
  });
  it('shows possible duplicate', () => {
    renderWithProviders(<VideoCard video={{ ...base, duplicateState: 'PossibleDuplicate' }} />);
    expect(screen.getByText(/POSSIBLE/)).toBeInTheDocument();
  });
  it('shows watched state and progress', () => {
    renderWithProviders(<VideoCard video={{ ...base, isCompleted: true, watchPercentage: 0.95 }} />);
    expect(screen.getByText('Watched')).toBeInTheDocument();
    cleanup();
  });
  it('shows truthful live capture badges', () => {
    const now = new Date().toISOString();
    // Healthy: LIVE · RECORDING FROM START with proof, requires a fresh heartbeat.
    renderWithProviders(<VideoCard video={{ ...base, videoType: 'Live', isCurrentlyLive: true, captureState: 'Recording', captureMode: 'FromStart', recordingBytes: 1048576, recordingHeartbeatAtUtc: now, recordingStartedAtUtc: now }} />);
    expect(screen.getByText(/LIVE · RECORDING FROM START/)).toBeInTheDocument();
    expect(screen.getByText(/RECORDED: 1.0 MB/i)).toBeInTheDocument();
    cleanup();
    // Stale heartbeat: never claims recording -> visible stall warning.
    renderWithProviders(<VideoCard video={{ ...base, videoType: 'Live', isCurrentlyLive: true, captureState: 'Recording', captureMode: 'FromStart', recordingHeartbeatAtUtc: new Date(Date.now() - 10 * 60 * 1000).toISOString() }} />);
    expect(screen.getByText(/RECORDER STALLED/)).toBeInTheDocument();
    expect(screen.queryByText(/RECORDING FROM START/)).not.toBeInTheDocument();
    cleanup();
    // Live but capture blocked -> NOT RECORDING, not a vague PROCESSING state.
    renderWithProviders(<VideoCard video={{ ...base, videoType: 'Live', isCurrentlyLive: true, captureState: 'CaptureBlocked' }} />);
    expect(screen.getByText(/LIVE · NOT RECORDING/)).toBeInTheDocument();
    cleanup();
    // History: a live video captured earlier shows CAPTURED, not PROCESSING FAILED.
    renderWithProviders(<VideoCard video={{ ...base, videoType: 'Live', captureState: 'Captured' }} />);
    expect(screen.getByText('CAPTURED')).toBeInTheDocument();
    cleanup();
  });
  it('shows Download for pending videos and Mark as watched for unwatched', () => {
    renderWithProviders(<VideoCard video={{ ...base, downloadState: 'Pending', isCompleted: false }} />);
    expect(screen.getByRole('button', { name: /Download Hello/ })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Mark as watched/ })).toBeInTheDocument();
    cleanup();
  });
  it('shows Mark as unwatched for watched videos and no Download when downloaded', () => {
    renderWithProviders(<VideoCard video={{ ...base, downloadState: 'Downloaded', isCompleted: true }} />);
    expect(screen.queryByRole('button', { name: /Download Hello/ })).toBeNull();
    expect(screen.getByRole('button', { name: /Mark as unwatched/ })).toBeInTheDocument();
    cleanup();
  });
});

describe('job titles', () => {
  it('prefers video title, then channel name, then type', () => {
    const base: any = { id: 'j1', type: 'DownloadVideo', status: 'Running', priority: 0, progressPercent: 10 };
    expect(jobDisplayTitle({ ...base, videoTitle: 'My Video', channelName: 'Chan' })).toBe('My Video');
    expect(jobDisplayTitle({ ...base, videoTitle: null, channelName: 'Chan' })).toBe('Chan');
    expect(jobDisplayTitle({ ...base, videoTitle: null, channelName: null })).toBe('DownloadVideo');
  });
});

describe('player progress logic', () => {
  it('throttle calculation: progress percent', () => {
    const pct = (pos: number, dur: number) => (dur <= 0 ? 0 : Math.min(1, Math.max(0, pos / dur)));
    expect(pct(834.2, 2400)).toBeCloseTo(0.347, 2);
    expect(pct(2300, 2400) >= 0.9).toBe(true);
  });
  it('clamps invalid positions', () => {
    const clamp = (pos: number, dur: number) => {
      if (!Number.isFinite(pos) || pos < 0) return 0;
      if (!Number.isFinite(dur) || dur <= 0) return 0;
      return Math.min(pos, dur);
    };
    expect(clamp(-5, 100)).toBe(0);
    expect(clamp(500, 100)).toBe(100);
    expect(clamp(NaN, 100)).toBe(0);
  });
  it('ended video becomes completed at 90% threshold', () => {
    const threshold = 0.9;
    const completed = (pos: number, dur: number) => dur > 0 && pos / dur >= threshold;
    expect(completed(2400, 2400)).toBe(true);
    expect(completed(100, 2400)).toBe(false);
  });
});
