import { expect, test } from '@playwright/test';

// Production single-origin suite: runs against the published ASP.NET Core app
// (React served from wwwroot, NO Vite). Requires E2E_PROD_URL, otherwise skipped.
// The smoke script seeds one channel + one downloaded video with real files.
const PROD = process.env.E2E_PROD_URL ?? '';
test.skip(!PROD, 'E2E_PROD_URL not set (run scripts/smoke-prod.ps1)');

test('prod root serves React', async ({ request }) => {
  const resp = await request.get(`${PROD}/`);
  expect(resp.status()).toBe(200);
  const type = resp.headers()['content-type'] ?? '';
  expect(type).toContain('text/html');
});

test('prod api health/dashboard/channels/videos succeed', async ({ request }) => {
  for (const p of ['/api/v1/health', '/api/v1/dashboard', '/api/v1/channels', '/api/v1/videos?page=1&pageSize=5']) {
    const resp = await request.get(`${PROD}${p}`);
    expect(resp.status(), p).toBe(200);
  }
});

test('prod thumbnail + range stream work', async ({ request }) => {
  const list = await request.get(`${PROD}/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc`);
  expect(list.status()).toBe(200);
  const body = await list.json();
  const first = body.items?.[0];
  if (!first?.id) {
    test.skip(true, 'empty library: smoke script seeds one video on Windows; nothing to stream here');
    return;
  }
  const thumb = await request.get(`${PROD}/api/v1/videos/${first.id}/thumbnail`);
  expect(thumb.status()).toBe(200);
  expect(thumb.headers()['content-type'] ?? '').toContain('image/');
  const range = await request.get(`${PROD}/api/v1/videos/${first.id}/stream`, {
    headers: { Range: 'bytes=0-65535' },
  });
  expect(range.status()).toBe(206);
  expect(range.headers()['accept-ranges']).toBe('bytes');
  const contentRange = range.headers()['content-range'] ?? '';
  expect(contentRange).toMatch(/^bytes 0-\d+\/\d+$/);
  const rangeBody = await range.body();
  const end = Number(contentRange.split(' ')[1].split('/')[0].split('-')[1]);
  expect(rangeBody.length).toBe(end + 1);
});

test('prod UI renders without 5xx', async ({ page }) => {
  const bad: string[] = [];
  page.on('response', (r) => {
    if (r.url().includes('/api/v1/') && r.status() >= 500) bad.push(`${r.status()} ${r.url()}`);
  });
  await page.goto(`${PROD}/`);
  await expect(page.getByRole('heading', { name: 'Dashboard' })).toBeVisible({ timeout: 15000 });
  await page.goto(`${PROD}/library`);
  await expect(page.getByRole('heading', { name: 'Library' })).toBeVisible({ timeout: 15000 });
  expect(bad).toEqual([]);
});
