import { describe, expect, it, vi, beforeEach } from 'vitest';
import { render, screen, cleanup } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { AppRoutes } from '../../routes';
import { Shell } from '../../components/Shell';
import { LibraryPage } from './LibraryPage';
import { HistoryPage } from '../history/HistoryPage';
import { ChannelsPage } from '../channels/ChannelsPage';
import { JobsPage } from '../jobs/JobsPage';
import { PlaylistsPage } from '../playlists/PlaylistsPage';
import { PlaylistDetailPage } from '../playlists/PlaylistDetailPage';
import { SettingsPage } from '../settings/SettingsPage';
import { DiagnosticsPage } from '../diagnostics/DiagnosticsPage';

const stableVideos = { items: [], page: 1, pageSize: 30, total: 0 };
const stableChannels: any[] = [];
const stableJobs = { items: [], page: 1, pageSize: 30, total: 0 };
const stableSettings = {
  scanIntervalHours: 4,
  liveMonitorIntervalMinutes: 5,
  downloadConcurrency: 2,
  liveRecordingConcurrency: 3,
  jobWorkerConcurrency: 4,
  duplicateThreshold: 0.9,
  possibleDuplicateThreshold: 0.8,
  markWatchedPercentage: 0.9,
  jobLogRetentionDays: 30,
  initialBackfillCount: 0,
  minimumVideoDurationSeconds: 720,
};

const { videosQueryCalls } = vi.hoisted(() => ({ videosQueryCalls: [] as any[] }));

// Mock RTK Query hooks to avoid network in unit tests (stable references prevent effect loops).
vi.mock('../../api/api', () => ({
  useVideosQuery: (...args: any[]) => { videosQueryCalls.push(args[0]); return { data: stableVideos, isLoading: false, error: null, refetch: () => {} }; },
  useChannelsQuery: () => ({ data: stableChannels, isLoading: false, error: null, refetch: () => {} }),
  useDashboardQuery: () => ({ data: null, isLoading: true, error: null, refetch: () => {} }),
  useJobsQuery: () => ({ data: stableJobs, isLoading: false, error: null, refetch: () => {} }),
  useJobLogsQuery: () => ({ data: [], isLoading: false }),
  useSettingsQuery: () => ({ data: stableSettings, isLoading: false, error: null, refetch: () => {} }),
  useDiagnosticsQuery: () => ({ data: null, isLoading: true, error: null, refetch: () => {} }),
  useServiceStatusQuery: () => ({ data: null, isLoading: true, error: null, refetch: () => {} }),
  useHealthQuery: () => ({ data: null }),
  useCreateChannelMutation: () => [() => ({ unwrap: () => Promise.resolve() }), { isLoading: false }],
  useUpdateChannelMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useDeleteChannelMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useScanChannelMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useScanAllMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useBackfillMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useDownloadVideoMutation: () => [() => ({ unwrap: () => Promise.resolve() }), { isLoading: false }],
  useMarkWatchedMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useMarkUnwatchedMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useClearJobsMutation: () => [() => ({ unwrap: () => Promise.resolve({ deleted: 0 }) }), { isLoading: false }],
  useVideoCommentsQuery: () => ({ data: [], isLoading: false }),
  useRefreshCommentsMutation: () => [() => ({ unwrap: () => Promise.resolve([]) }), { isLoading: false }],
  useDeleteVideoMutation: () => [() => ({ unwrap: () => Promise.resolve({ deleted: true, filesDeleted: 0 }) }), { isLoading: false }],
  useStorageAuditQuery: () => ({ data: null, isLoading: true, error: null, refetch: () => {} }),
  useDeleteStorageFileMutation: () => [() => ({ unwrap: () => Promise.resolve({ deleted: true }) })],
  useRepairFaststartMutation: () => [() => ({ unwrap: () => Promise.resolve({ queued: 0, skipped: 0 }) }), { isLoading: false }],
  useBlockedAuthorsQuery: () => ({ data: [], isLoading: false }),
  useBlockCommentAuthorMutation: () => [() => ({ unwrap: () => Promise.resolve({}) }), { isLoading: false }],
  useUnblockCommentAuthorMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useRepairThumbnailMutation: () => [() => ({ unwrap: () => Promise.resolve({ queued: true }) }), { isLoading: false }],
  useVerifyLibraryMutation: () => [() => ({ unwrap: () => Promise.resolve({ queued: true }) }), { isLoading: false }],
  useCancelJobMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useRetryJobMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useUpdateSettingsMutation: () => [() => ({ unwrap: () => Promise.resolve() }), { isLoading: false }],
  useVideoQuery: () => ({ data: null, isLoading: true, error: null, refetch: () => {} }),
  useUpdateProgressMutation: () => [() => ({ catch: () => {} })],
  usePlaylistsQuery: () => ({ data: [], isLoading: false, error: null, refetch: () => {} }),
  usePlaylistQuery: () => ({ data: null, isLoading: true, error: null, refetch: () => {} }),
  useCreatePlaylistMutation: () => [() => ({ unwrap: () => Promise.resolve({}) }), { isLoading: false }],
  useUpdatePlaylistMutation: () => [() => ({ unwrap: () => Promise.resolve({}) })],
  useDeletePlaylistMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
  useAddPlaylistVideoMutation: () => [() => ({ unwrap: () => Promise.resolve({ added: true }) })],
  useRemovePlaylistVideoMutation: () => [() => ({ unwrap: () => Promise.resolve() })],
}));

function renderPage(ui: React.ReactElement) {
  return render(<MemoryRouter>{ui}</MemoryRouter>);
}

describe('pages', () => {
  beforeEach(() => { cleanup(); videosQueryCalls.length = 0; });
  it('library is unwatched-only with no watched selector', () => {
    renderPage(<LibraryPage />);
    expect(screen.getByText('Library')).toBeInTheDocument();
    expect(screen.getByLabelText('Search')).toBeInTheDocument();
    expect(screen.getByLabelText('Channel filter')).toBeInTheDocument();
    expect(screen.queryByLabelText('Watched filter')).not.toBeInTheDocument();
    expect(screen.getByLabelText('Duplicate filter')).toBeInTheDocument();
    const libParams = videosQueryCalls.map((a) => a).filter((p) => p && (p.watched === 'false' || p.watched === 'true'));
    expect(libParams.length).toBeGreaterThan(0);
    for (const p of libParams) expect(p.watched).toBe('false');
  });
  it('history is watched-only sorted by watched time', () => {
    renderPage(<HistoryPage />);
    expect(screen.getByText('History')).toBeInTheDocument();
    expect(screen.queryByLabelText('Watched filter')).not.toBeInTheDocument();
    const histParams = videosQueryCalls.map((a) => a).filter((p) => p && (p.watched === 'false' || p.watched === 'true'));
    expect(histParams.length).toBeGreaterThan(0);
    for (const p of histParams) {
      expect(p.watched).toBe('true');
      expect(p.sort).toBe('watched');
    }
  });
  it('channels form renders', () => {
    renderPage(<ChannelsPage />);
    expect(screen.getByLabelText('Channel input')).toBeInTheDocument();
  });
  it('jobs tabs render', () => {
    renderPage(<JobsPage />);
    expect(screen.getByText('Jobs')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Clear jobs' })).toBeInTheDocument();
  });
  it('playlists page renders with create form', () => {
    renderPage(<PlaylistsPage />);
    expect(screen.getByText('Playlists')).toBeInTheDocument();
    expect(screen.getByLabelText('Playlist name')).toBeInTheDocument();
  });
  it('playlist detail loading', () => {
    renderPage(<PlaylistDetailPage />);
    expect(screen.getByRole('status')).toBeInTheDocument();
  });
  it('settings form renders with minimum duration defaulting to 12 minutes', () => {
    renderPage(<SettingsPage />);
    expect(screen.getByText('Settings')).toBeInTheDocument();
    const minutes = screen.getByLabelText('Minimum video duration') as HTMLInputElement;
    expect(minutes.value).toBe('12');
  });
  it('navigation contains Library, History and Dashboard', () => {
    render(<MemoryRouter><Shell /></MemoryRouter>);
    expect(screen.getByRole('link', { name: 'Library' })).toHaveAttribute('href', '/library');
    expect(screen.getByRole('link', { name: 'History' })).toHaveAttribute('href', '/history');
    expect(screen.getByRole('link', { name: 'Dashboard' })).toHaveAttribute('href', '/dashboard');
  });
  it('root redirects to library', () => {
    render(<MemoryRouter initialEntries={['/']}><AppRoutes /></MemoryRouter>);
    expect(screen.getByRole('heading', { name: 'Library' })).toBeInTheDocument();
  });
  it('dashboard and history routes render', () => {
    const { unmount } = render(<MemoryRouter initialEntries={['/dashboard']}><AppRoutes /></MemoryRouter>);
    // Dashboard shows its loading indicator with the mocked hook.
    expect(screen.getByRole('status')).toBeInTheDocument();
    unmount();
    cleanup();
    render(<MemoryRouter initialEntries={['/history']}><AppRoutes /></MemoryRouter>);
    expect(screen.getByRole('heading', { name: 'History' })).toBeInTheDocument();
  });
  it('diagnostics loading', () => {
    renderPage(<DiagnosticsPage />);
    expect(screen.getByRole('status')).toBeInTheDocument();
  });
});