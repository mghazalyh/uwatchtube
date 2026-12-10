import { expect, test } from '@playwright/test';

// iPhone-sized viewport: layout must stay usable at 390px without desktop-only
// patterns (separate mocks; no backend needed).
async function mockMobileApi(page: any) {
  await page.route('**/api/v1/dashboard', (r: any) =>
    r.fulfill({ json: { totalChannels: 1, enabledChannels: 1, totalVideos: 1, downloadedVideos: 1, unwatchedVideos: 1, watchedVideos: 0, duplicates: 0, possibleDuplicates: 0, activeDownloads: 0, activeLiveRecordings: 0, failedJobs: 0, lastGlobalScan: null, nextGlobalScan: null, mediaStorageBytes: 10, freeDiskBytes: 100 } }));
  await page.route('**/api/v1/channels', (r: any) => r.fulfill({ json: [] }));
  await page.route('**/api/v1/videos?*', (r: any) =>
    r.fulfill({ json: { items: [], page: 1, pageSize: 30, total: 0 } }));
  await page.route('**/api/v1/playlists', (r: any) => r.fulfill({ json: [] }));
  await page.route('**/api/v1/jobs*', (r: any) =>
    r.fulfill({ json: { items: [], page: 1, pageSize: 30, total: 0 } }));
  await page.route('**/api/v1/settings', (r: any) => r.fulfill({ json: {} }));
  await page.route('**/api/v1/diagnostics', (r: any) =>
    r.fulfill({
      json: { version: '1.0.0', databaseOk: true, databaseInfo: 'sql', mediaRoot: '/m', mediaRootWritable: true, ytDlpFound: true, ffmpegFound: true, ffprobeFound: true, schedulerStatus: 'running', workerCounts: 1, runningJobs: [], youTubeApiConfigured: true, videosWithMediaMissing: 0, videosWithThumbnailMissing: 0, videosWithThumbnailFailed: 0, videosRequiringRepair: 0, databaseProvider: 'SQL', downloadConcurrency: 1, liveRecordingConcurrency: 1, runningDownloads: 0, runningLiveRecordings: 0 },
    }));
  await page.route('**/api/v1/health', (r: any) => r.fulfill({ json: { status: 'healthy', time: new Date().toISOString() } }));
}

test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

for (const path of ['/', '/library', '/channels', '/jobs', '/playlists', '/diagnostics']) {
  test(`mobile layout usable at ${path}`, async ({ page }) => {
    await mockMobileApi(page);
    await page.goto(path);
    await page.waitForLoadState('networkidle').catch(() => {});
    // No horizontal overflow at iPhone width.
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow, `horizontal overflow at ${path}`).toBeLessThanOrEqual(1);
    // Primary nav reachable.
    await expect(page.getByRole('navigation').getByRole('link', { name: 'Library' })).toBeVisible();
  });
}

test('mobile library shows large tappable cards', async ({ page }) => {
  await page.route('**/api/v1/dashboard', (r: any) => r.fulfill({ json: {} }));
  await page.route('**/api/v1/channels', (r: any) => r.fulfill({ json: [] }));
  await page.route('**/api/v1/videos?*', (r: any) =>
    r.fulfill({
      json: {
        items: [{
          id: '22222222-2222-2222-2222-222222222222', youtubeVideoId: 'vid1', title: 'Tap me', description: '',
          channelId: 'c1', channelName: 'Chan', durationSeconds: 60, viewCount: 1, likeCount: 0, videoType: 'Normal',
          thumbnailUrl: '/api/v1/videos/x/thumbnail', streamUrl: '/s', hasCaptions: false, isDuplicate: false,
          duplicateState: 'Unique', watchPosition: 0, watchPercentage: 0, isCompleted: false,
          downloadState: 'Downloaded', processingState: 'Ready', thumbnailState: 'Available',
        }],
        page: 1, pageSize: 30, total: 1,
      },
    }));
  await page.goto('/library');
  const card = page.getByTestId('video-card');
  await expect(card).toBeVisible();
  const box = await card.boundingBox();
  // Large thumbnail: card spans nearly the full phone width.
  expect(box?.width ?? 0).toBeGreaterThan(300);
  await expect(card.getByText('Tap me')).toBeVisible();
});
