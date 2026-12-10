import { describe, expect, it, vi, beforeEach } from 'vitest';
import { render, screen, cleanup, fireEvent, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { OpencodePage } from './OpencodePage';

function mockFetch(handler: (url: string) => unknown) {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => ({
    ok: true,
    status: 200,
    json: async () => handler(url),
  })));
}

describe('OpencodePage', () => {
  beforeEach(() => {
    sessionStorage.clear();
    vi.unstubAllGlobals();
  });

  it('shows setup help when the server has no token configured', async () => {
    mockFetch(() => ({ enabled: false }));
    render(<MemoryRouter><OpencodePage /></MemoryRouter>);
    await waitFor(() => expect(screen.getByText('Opencode shell')).toBeInTheDocument());
    expect(screen.getByText(/Disabled: set the/)).toBeInTheDocument();
    cleanup();
  });

  it('asks for token when enabled, then shows shell UI', async () => {
    mockFetch((url: string) => {
      if (url.endsWith('/status')) return { enabled: true };
      if (url.endsWith('/models')) return [{ id: 'opencode/m-x', provider: 'opencode', name: 'm-x' }];
      if (url.endsWith('/agents')) return ['build', 'plan'];
      if (url.endsWith('/sessions')) return [];
      if (url.endsWith('/sessions/available')) return [{ opencodeSessionId: 'ses_abc', title: 'Old work', updated: '4:42 PM' }];
      throw new Error('unexpected ' + url);
    });
    render(<MemoryRouter><OpencodePage /></MemoryRouter>);
    await waitFor(() => expect(screen.getByLabelText('Opencode token')).toBeInTheDocument());
    fireEvent.change(screen.getByLabelText('Opencode token'), { target: { value: 'secret' } });
    fireEvent.click(screen.getByText('Connect'));
    await waitFor(() => expect(screen.getByLabelText('Model')).toBeInTheDocument());
    expect(screen.getByLabelText('Agent')).toBeInTheDocument();
    expect(screen.getByLabelText('Variant')).toBeInTheDocument();
    expect(screen.getByText('+ New session')).toBeInTheDocument();
    expect(screen.getByText('No sessions yet.')).toBeInTheDocument();
    // Attach section lists on-disk sessions with fork-on default.
    expect(screen.getByLabelText('Existing session')).toBeInTheDocument();
    expect(screen.getByText(/Old work/)).toBeInTheDocument();
    expect(screen.getByLabelText('Fork on attach')).toBeChecked();
    cleanup();
  });
});
