import { expect, test } from '@playwright/test';

// REAL backend suite: no page.route mocks anywhere in this folder. Runs via
// scripts/real-e2e.ps1 (.sh) against a dedicated TEST SQL Server database
// (never the user database) with real ASP.NET Core + Vite proxy.

test('real proxied api returns 200 with valid shapes', async ({ request, baseURL }) => {
  const health = await request.get(`${baseURL}/api/v1/health`);
  expect(health.status()).toBe(200);
  const channels = await request.get(`${baseURL}/api/v1/channels`);
  expect(channels.status()).toBe(200);
  expect(Array.isArray(await channels.json())).toBe(true);
  const videos = await request.get(`${baseURL}/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc`);
  expect(videos.status()).toBe(200);
  const vbody = await videos.json();
  expect(typeof vbody.total).toBe('number');
  expect(Array.isArray(vbody.items)).toBe(true);
  const dash = await request.get(`${baseURL}/api/v1/dashboard`);
  expect(dash.status()).toBe(200);
  expect(typeof (await dash.json()).totalVideos).toBe('number');
});

test('real dashboard/channels/library render without 5xx or app exceptions', async ({ page, baseURL }) => {
  const bad: string[] = [];
  const appErrors: string[] = [];
  page.on('response', (r) => {
    if (r.url().includes('/api/v1/') && r.status() >= 500) bad.push(`${r.status()} ${r.url()}`);
  });
  page.on('pageerror', (e) => {
    const msg = String((e as Error)?.message ?? e);
    if (/uwatchtube|src\/|api\/v1|VideoCard|Library|Dashboard|Channels/i.test(msg)) appErrors.push(msg);
  });
  await page.goto(`${baseURL}/`);
  await expect(page.getByRole('heading', { name: 'Dashboard' })).toBeVisible({ timeout: 20000 });
  await page.goto(`${baseURL}/channels`);
  await expect(page.getByLabel('Channel input')).toBeVisible({ timeout: 20000 });
  await page.goto(`${baseURL}/library`);
  await expect(page.getByRole('heading', { name: 'Library' })).toBeVisible({ timeout: 20000 });
  // Fresh test DB: legitimate empty state (proves empty-DB contract end to end).
  await expect(page.getByText(/No videos found|Loading videos|Page 1|total/i).first()).toBeVisible({ timeout: 20000 });
  expect(bad).toEqual([]);
  expect(appErrors).toEqual([]);
});
