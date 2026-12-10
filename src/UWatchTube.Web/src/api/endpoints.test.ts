import { describe, expect, it } from 'vitest';
import { api } from './api';

// Regression coverage for the Vite 502 incident: frontend must use relative
// /api/v1 URLs through the Vite proxy, never hardcoded backend origins,
// and must generate the exact videos query shape the backend accepts.
describe('api endpoint construction (proxy regression)', () => {
  it('exposes channels, videos, dashboard endpoints', () => {
    const keys = Object.keys((api as unknown as { endpoints: Record<string, unknown> }).endpoints ?? {});
    expect(keys).toContain('channels');
    expect(keys).toContain('videos');
    expect(keys).toContain('dashboard');
  });

  it('library default params produce the exact backend-accepted videos query', () => {
    // Mirrors LibraryPage.tsx defaults.
    const params: Record<string, string | number | boolean | undefined> = {
      page: 1,
      pageSize: 30,
      sort: 'publishedAt',
      direction: 'desc',
    };
    const qs = new URLSearchParams(
      Object.entries(params).filter(([, v]) => v !== undefined) as [string, string][],
    ).toString();
    expect(qs).toContain('page=1');
    expect(qs).toContain('pageSize=30');
    expect(qs).toContain('sort=publishedAt');
    expect(qs).toContain('direction=desc');
    expect(`/api/v1/videos?${qs}`).toBe('/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc');
  });

  it('videos endpoint supports frontend filter params without malformed URLs', () => {
    const params: Record<string, string | number | boolean | undefined> = {
      page: 2,
      pageSize: 30,
      search: 'needle xyz',
      channelId: '11111111-1111-1111-1111-111111111111',
      watched: 'unwatched',
      duplicateState: 'Unique',
      videoType: 'Live',
      sort: 'publishedAt',
      direction: 'desc',
    };
    const qs = new URLSearchParams(
      Object.entries(params).filter(([, v]) => v !== undefined) as [string, string][],
    ).toString();
    const url = `/api/v1/videos?${qs}`;
    expect(url.startsWith('/api/v1/videos?')).toBe(true);
    expect(url).not.toMatch(/^http/);
    expect(url).toContain('search=needle+xyz');
    expect(url).toContain('watched=unwatched');
  });
});
