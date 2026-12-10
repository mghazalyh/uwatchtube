import { describe, expect, it, vi } from 'vitest';
import { render, screen, cleanup, fireEvent } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { JobLogsViewer } from '../jobs/JobLogsViewer';
import { DeleteVideoButton } from '../../components/DeleteVideoButton';

const logs = [
  { id: 1, timestampUtc: '2026-09-22T10:00:00Z', level: 'Information', message: 'Starting ennen' },
  { id: 2, timestampUtc: '2026-09-22T10:01:00Z', level: 'Warning', message: 'slow fragment' },
  { id: 3, timestampUtc: '2026-09-22T10:02:00Z', level: 'Error', message: 'boom failed' },
];

vi.mock('../../api/api', () => ({
  useJobLogsQuery: () => ({ data: logs, isLoading: false, error: null, refetch: () => {} }),
  useDeleteVideoMutation: () => [() => ({ unwrap: () => Promise.resolve({ deleted: true, filesDeleted: 1 }) }), { isLoading: false }],
}));

describe('JobLogsViewer', () => {
  it('shows counts and filters by level and search', () => {
    render(<MemoryRouter><JobLogsViewer jobId="job1" jobActive={false} onClose={() => {}} /></MemoryRouter>);
    expect(screen.getByText(/3 entries/)).toBeInTheDocument();
    expect(screen.getByText(/1 errors/)).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Log level filter'), { target: { value: 'Error' } });
    expect(screen.getByText('boom failed')).toBeInTheDocument();
    expect(screen.queryByText('Starting ennen')).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Log level filter'), { target: { value: 'All' } });
    fireEvent.change(screen.getByLabelText('Search logs'), { target: { value: 'fragment' } });
    expect(screen.getByText('slow fragment')).toBeInTheDocument();
    expect(screen.queryByText('boom failed')).not.toBeInTheDocument();
    cleanup();
  });

  it('newest-first reverses row order', () => {
    render(<MemoryRouter><JobLogsViewer jobId="job1" jobActive={false} onClose={() => {}} /></MemoryRouter>);
    const list = screen.getByLabelText('Job log entries');
    const first = list.querySelector('div')?.textContent ?? '';
    expect(first).toContain('Starting ennen');
    fireEvent.click(screen.getByLabelText('Newest first'));
    const first2 = screen.getByLabelText('Job log entries').querySelector('div')?.textContent ?? '';
    expect(first2).toContain('boom failed');
    cleanup();
  });
});

describe('DeleteVideoButton', () => {
  it('confirms with media checkbox before deleting', () => {
    window.alert = vi.fn();
    render(<MemoryRouter><DeleteVideoButton videoId="v1" videoTitle="Clip" /></MemoryRouter>);
    fireEvent.click(screen.getByLabelText('Delete Clip'));
    expect(screen.getByLabelText('Also delete media file from NAS')).toBeInTheDocument();
    fireEvent.click(screen.getByLabelText('Also delete media file from NAS'));
    fireEvent.click(screen.getByLabelText('Confirm delete Clip'));
    cleanup();
  });
});
