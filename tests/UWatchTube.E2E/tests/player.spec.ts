import { expect, test } from '@playwright/test';

// Uses the same deterministic fake API shape as app.spec.ts (mocked backend).
async function mockPlayerApi(page: any) {
  const video = {
    id: '22222222-2222-2222-2222-222222222222',
    youtubeVideoId: 'vidAAA111111',
    title: 'First video',
    description: 'hello',
    channelId: '11111111-1111-1111-1111-111111111111',
    channelName: 'Fake Channel',
    publishedAtUtc: new Date().toISOString(),
    downloadedAtUtc: new Date().toISOString(),
    durationSeconds: 120,
    viewCount: 100,
    likeCount: 10,
    videoType: 'Normal',
    thumbnailUrl: '/api/v1/videos/22222222-2222-2222-2222-222222222222/thumbnail',
    streamUrl: '/api/v1/videos/22222222-2222-2222-2222-222222222222/stream',
    hasCaptions: true,
    isDuplicate: false,
    duplicateState: 'Unique',
    watchPosition: 0,
    watchPercentage: 0,
    isCompleted: false,
    downloadState: 'Downloaded',
    processingState: 'Ready',
    thumbnailState: 'Available',
  };
  await page.route('**/api/v1/videos/*', (r: any) => {
    const url = r.request().url();
    if (url.includes('/progress')) {
      return r.fulfill({ json: { positionSeconds: 10, durationSeconds: 120, percentage: 0.08, isCompleted: false } });
    }
    if (url.includes('/comments')) return r.fulfill({ json: [] });
    return r.fulfill({
      json: { video, relativeVideoPath: 'UC1/vid/video.mp4', captions: [], progress: null },
    });
  });
}

test('video uses playsInline and thumbnail poster for iOS', async ({ page }) => {
  await mockPlayerApi(page);
  await page.goto('/videos/22222222-2222-2222-2222-222222222222');
  const el = page.getByTestId('video-element');
  await expect(el).toBeVisible();
  await expect(el).toHaveAttribute('playsinline', '');
  await expect(el).toHaveAttribute('poster', '/api/v1/videos/22222222-2222-2222-2222-222222222222/thumbnail');
});

test('media session metadata is configured from video', async ({ page }) => {
  await mockPlayerApi(page);
  await page.goto('/videos/22222222-2222-2222-2222-222222222222');
  await expect(page.getByTestId('video-element')).toBeVisible();
  const meta = await page.evaluate(() => {
    const ms: any = (navigator as any).mediaSession;
    if (!ms?.metadata) return null;
    return { title: ms.metadata.title, artist: ms.metadata.artist, album: ms.metadata.album };
  });
  expect(meta?.title).toBe('First video');
  expect(meta?.artist).toBe('Fake Channel');
  expect(meta?.album).toBe('uWatchTube');
});

test('hiding the page never pauses playback, but persists progress', async ({ page }) => {
  await mockPlayerApi(page);
  // Count real pause() calls on media elements.
  await page.addInitScript(() => {
    (window as any).__pauses = 0;
    const proto: any = (window as any).HTMLMediaElement.prototype;
    const orig = proto.pause;
    proto.pause = function (this: any, ...args: any[]) {
      (window as any).__pauses++;
      return orig.apply(this, args);
    };
  });
  await page.goto('/videos/22222222-2222-2222-2222-222222222222');
  await expect(page.getByTestId('video-element')).toBeVisible();
  const bodies: string[] = [];
  page.on('request', (r) => {
    if (r.method() === 'PUT' && r.url().includes('/progress')) bodies.push(r.postData() ?? '');
  });
  // Simulate loaded media (no real stream in mocked tests) then background the tab.
  await page.evaluate(() => {
    const el = document.querySelector('[data-testid="video-element"]') as HTMLVideoElement;
    Object.defineProperty(el, 'duration', { configurable: true, get: () => 120 });
    el.currentTime = 42;
  });
  await page.evaluate(() => {
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'hidden' });
    document.dispatchEvent(new Event('visibilitychange'));
  });
  await page.waitForTimeout(500);
  const pauses = await page.evaluate(() => (window as any).__pauses);
  expect(pauses).toBe(0);
  expect(bodies.length).toBeGreaterThan(0);
  expect(bodies[0]).toContain('42');
});
