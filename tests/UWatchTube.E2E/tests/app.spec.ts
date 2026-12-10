import { expect, test } from '@playwright/test';

// Deterministic fake API: intercept /api/v1/* and serve canned responses so E2E
// does not depend on real YouTube network calls.
async function mockApi(page: any) {
  const channels = [
    {
      id: '11111111-1111-1111-1111-111111111111',
      youTubeChannelId: 'UC1234567890123456789012',
      handle: '@fake',
      name: 'Fake Channel',
      description: 'desc',
      thumbnailUrl: null,
      uploadsPlaylistId: 'UU123',
      storageKey: 'UC1234567890123456789012',
      isEnabled: true,
      monitorUploads: true,
      monitorLive: true,
      addedAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
      lastScanAtUtc: new Date().toISOString(),
      lastSuccessfulScanAtUtc: new Date().toISOString(),
      lastError: null,
      downloadedCount: 2,
      duplicateCount: 1,
      unwatchedCount: 1,
    },
  ];
  const videos = [
    {
      id: '22222222-2222-2222-2222-222222222222',
      youtubeVideoId: 'vidAAA111111',
      title: 'First video',
      description: 'hello',
      channelId: channels[0].id,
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
      duplicateScore: 0.1,
      duplicateOf: null,
      watchPosition: 0,
      watchPercentage: 0,
      isCompleted: false,
      downloadState: 'Downloaded',
      processingState: 'Done',
      thumbnailState: 'Available',
    },
    {
      id: '33333333-3333-3333-3333-333333333333',
      youtubeVideoId: 'vidBBB222222',
      title: 'Second video (repost)',
      description: 'hello',
      channelId: channels[0].id,
      channelName: 'Fake Channel',
      publishedAtUtc: new Date().toISOString(),
      downloadedAtUtc: new Date().toISOString(),
      durationSeconds: 125,
      viewCount: 50,
      likeCount: 5,
      videoType: 'Normal',
      thumbnailUrl: '/api/v1/videos/33333333-3333-3333-3333-333333333333/thumbnail',
      streamUrl: '/api/v1/videos/33333333-3333-3333-3333-333333333333/stream',
      hasCaptions: true,
      isDuplicate: true,
      duplicateState: 'Duplicate',
      duplicateScore: 0.94,
      duplicateOf: { id: '22222222-2222-2222-2222-222222222222', title: 'First video', youtubeVideoId: 'vidAAA111111' },
      watchPosition: 0,
      watchPercentage: 0,
      isCompleted: false,
      downloadState: 'Downloaded',
      processingState: 'Done',
      thumbnailState: 'Available',
    },
  ];
  await page.route('**/api/v1/dashboard', (r: any) =>
    r.fulfill({
      json: {
        totalChannels: 1, enabledChannels: 1, totalVideos: 2, downloadedVideos: 2,
        unwatchedVideos: 1, watchedVideos: 1, duplicates: 1, possibleDuplicates: 0,
        activeDownloads: 1, activeLiveRecordings: 1, failedJobs: 1,
        lastGlobalScan: new Date().toISOString(), nextGlobalScan: new Date().toISOString(),
        mediaStorageBytes: 1024, freeDiskBytes: 1024 * 1024,
      },
    }),
  );
  await page.route('**/api/v1/channels', (r: any) => {
    if (r.request().method() === 'GET') return r.fulfill({ json: channels });
    return r.fulfill({ json: channels[0], status: 201 });
  });
  await page.route('**/api/v1/channels/*', (r: any) => r.fulfill({ json: { jobId: 'job1' }, status: 202 }));
  await page.route('**/api/v1/videos?*', (r: any) => {
    const url = new URL(r.request().url());
    const watched = url.searchParams.get('watched');
    let items = videos;
    if (watched === 'unwatched' || watched === 'false') items = videos.filter((v) => !v.isDuplicate && !v.isCompleted);
    if (watched === 'true') items = videos.filter((v) => v.isCompleted);
    return r.fulfill({ json: { items, page: 1, pageSize: 30, total: items.length } });
  });
  await page.route('**/api/v1/videos/*/progress', (r: any) => {
    if (r.request().method() === 'GET')
      return r.fulfill({ json: { positionSeconds: 42, durationSeconds: 120, percentage: 0.35, isCompleted: false } });
    return r.fulfill({ json: { positionSeconds: 42, durationSeconds: 120, percentage: 0.35, isCompleted: false } });
  });
  await page.route('**/api/v1/videos/*', (r: any) => {
    const url = r.request().url();
    if (url.includes('/thumbnail')) return r.fulfill({ body: Buffer.from([1, 2, 3]), contentType: 'image/jpeg' });
    if (url.includes('/captions')) return r.fulfill({ json: [] });
    const id = url.split('/videos/')[1]?.split('/')[0]?.split('?')[0];
    const v = videos.find((x) => x.id === id) ?? videos[0];
    return r.fulfill({
      json: { video: v, relativeVideoPath: 'UC1/vid/video.mp4', captions: [], progress: { positionSeconds: 42, durationSeconds: 120, percentage: 0.35, isCompleted: false } },
    });
  });
  await page.route('**/api/v1/jobs*', (r: any) => {
    const url = r.request().url();
    if (url.includes('/logs')) return r.fulfill({ json: [{ id: 1, timestampUtc: new Date().toISOString(), level: 'Information', message: 'ok' }] });
    if (url.includes('/cancel') || url.includes('/retry')) return r.fulfill({ json: { jobId: 'job1' } });
    if (r.request().method() === 'DELETE') return r.fulfill({ json: { deleted: 2 } });
    return r.fulfill({
      json: {
        items: [
          {
            id: 'job-fail-1', type: 'DownloadVideo', status: 'Failed', priority: 0, progressPercent: 62,
            progressText: 'Downloading 62.5%', attemptCount: 2, maxAttempts: 5, createdAtUtc: new Date().toISOString(), lastError: 'boom',
            videoTitle: 'First video', channelName: 'Fake Channel',
          },
          {
            id: 'job-run-1', type: 'RecordLiveStream', status: 'Running', priority: 100, progressPercent: 10,
            progressText: 'Recording live 10.0%', attemptCount: 1, maxAttempts: 3, createdAtUtc: new Date().toISOString(),
            videoTitle: 'Live show', channelName: 'Fake Channel',
          },
        ],
        page: 1, pageSize: 30, total: 2,
      },
    });
  });
  await page.route('**/api/v1/videos/*/comments*', (r: any) => {
    const payload = [{ id: 'c1', author: 'Jane', text: 'Great video', likeCount: 5, publishedAtUtc: new Date().toISOString(), replies: [{ id: 'c1r1', author: 'Bob', text: 'Agreed', likeCount: 2, publishedAtUtc: new Date().toISOString(), replies: [] }] }];
    return r.fulfill({ json: payload });
  });
  await page.route('**/api/v1/settings', (r: any) => {
    if (r.request().method() === 'GET')
      return r.fulfill({ json: { scanIntervalHours: 4, liveMonitorIntervalMinutes: 5, downloadConcurrency: 2 } });
    return r.fulfill({ status: 204, body: '' });
  });
  await page.route('**/api/v1/diagnostics', (r: any) =>
    r.fulfill({
      json: {
        version: '1.0.0', databaseOk: true, databaseInfo: 'sqlite', mediaRoot: '/data/media', mediaRootWritable: true,
        ytDlpFound: true, ytDlpVersion: '2026.01.01', ffmpegFound: true, ffmpegVersion: 'ffmpeg 8', ffprobeFound: true,
        ffprobeVersion: 'ffprobe 8', schedulerStatus: 'running', workerCounts: 4, runningJobs: [], youTubeApiConfigured: true,
        videosWithMediaMissing: 0, videosWithThumbnailMissing: 0, videosWithThumbnailFailed: 0, videosRequiringRepair: 0,
      },
    }),
  );
  await page.route('**/api/v1/health', (r: any) => r.fulfill({ json: { status: 'healthy', time: new Date().toISOString() } }));
  const playlists = [
    {
      id: '44444444-4444-4444-4444-444444444444',
      name: 'My Playlist',
      description: null,
      videoCount: 2,
      watchedCount: 1,
      totalDurationSeconds: 245,
      createdAtUtc: new Date().toISOString(),
      updatedAtUtc: new Date().toISOString(),
    },
  ];
  await page.route('**/api/v1/playlists', (r: any) => {
    if (r.request().method() === 'GET') return r.fulfill({ json: playlists });
    if (r.request().method() === 'DELETE') return r.fulfill({ status: 204, body: '' });
    return r.fulfill({ json: playlists[0], status: 201 });
  });
  await page.route('**/api/v1/playlists/*', (r: any) => {
    const url = r.request().url();
    const method = r.request().method();
    if (url.includes('/videos') && method === 'POST') return r.fulfill({ json: { added: true }, status: 201 });
    if (url.includes('/videos') && method === 'DELETE') return r.fulfill({ status: 204, body: '' });
    if (method === 'DELETE') return r.fulfill({ status: 204, body: '' });
    if (method === 'PUT') return r.fulfill({ json: playlists[0] });
    return r.fulfill({ json: { playlist: playlists[0], items: videos } });
  });
}

test('library is unwatched-only with no watched selector', async ({ page }) => {
  await mockApi(page);
  await page.goto('/library');
  await expect(page.getByText('First video')).toBeVisible();
  // Library no longer offers a Watched filter; watched items live in History.
  await expect(page.getByLabel('Watched filter')).toHaveCount(0);
});

test('video page shows duplicate banner with link to original', async ({ page }) => {
  await mockApi(page);
  await page.goto('/videos/33333333-3333-3333-3333-333333333333');
  await expect(page.getByTestId('duplicate-banner')).toContainText('94%');
  await expect(page.getByRole('link', { name: /First video/ })).toBeVisible();
});

test('jobs page shows failure and running live recording', async ({ page }) => {
  await mockApi(page);
  await page.goto('/jobs');
  await expect(page.getByText('First video').first()).toBeVisible();
  await expect(page.getByText('Live show')).toBeVisible();
  await expect(page.getByText('DownloadVideo').first()).toBeVisible();
  await expect(page.getByText('boom')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Clear jobs' })).toBeVisible();
});

test('video page shows comments with refresh', async ({ page }) => {
  await mockApi(page);
  await page.goto('/videos/33333333-3333-3333-3333-333333333333');
  await expect(page.getByRole('heading', { name: /Comments/ })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Refresh comments' })).toBeVisible();
  await expect(page.getByText('Great video')).toBeVisible();
  await expect(page.getByText('Agreed')).toBeVisible();
});

test('root redirects to library; dashboard and diagnostics render', async ({ page }) => {
  await mockApi(page);
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Library' })).toBeVisible();
  await page.goto('/dashboard');
  await expect(page.getByRole('heading', { name: 'Dashboard' })).toBeVisible();
  await page.goto('/diagnostics');
  await expect(page.getByRole('heading', { name: 'Diagnostics' })).toBeVisible();
});

test('channels page allows add input', async ({ page }) => {
  await mockApi(page);
  await page.goto('/channels');
  await expect(page.getByLabel('Channel input')).toBeVisible();
});

test('playlists page lists, creates, and opens detail with sort', async ({ page }) => {
  await mockApi(page);
  await page.goto('/playlists');
  await expect(page.getByText('My Playlist')).toBeVisible();
  await expect(page.getByLabel('Playlist name')).toBeVisible();
  await page.goto('/playlists/44444444-4444-4444-4444-444444444444');
  await expect(page.getByRole('heading', { name: 'My Playlist' })).toBeVisible();
  await expect(page.getByLabel('Playlist sort')).toBeVisible();
  await page.getByLabel('Playlist sort').selectOption('progress');
  await page.getByLabel('Playlist direction').selectOption('asc');
  await expect(page.getByText('First video')).toBeVisible();
});
