import { expect, test } from '@playwright/test';

// Real-backend proxy regression: verifies Vite dev proxy routes /api/v1/*
// to the ASP.NET Core backend. Fails with 502 if the proxy target drifts
// (e.g. backend on :5089 while Vite expects :8080). No mocks: uses the live
// backend started via scripts/dev.ps1 (or dotnet run --no-launch-profile).
// Run with backend + Vite running: backend :8080, frontend :5173.

const API = [
  '/api/v1/health',
  '/api/v1/channels',
  '/api/v1/videos?page=1&pageSize=30&sort=publishedAt&direction=desc',
  '/api/v1/dashboard',
];

test('proxied /api/v1/* return 200 (no 502)', async ({ request, baseURL }) => {
  for (const p of API) {
    const resp = await request.get(`${baseURL}${p}`);
    const body = await resp.text();
    expect(resp.status(), `${p} -> ${resp.status()}: ${body.slice(0, 500)}`).toBe(200);
  }
});

test('dashboard, channels, library render without 5xx or uncaught app errors', async ({ page, baseURL }) => {
  const failed: string[] = [];
  const consoleErrors: string[] = [];
  page.on('response', (r) => {
    const url = r.url();
    if (url.includes('/api/v1/') && r.status() >= 500) failed.push(`${r.status()} ${url}`);
  });
  page.on('pageerror', (e) => {
    const msg = String(e?.message ?? e);
    // Ignore external extension/DevTools noise; fail on uWatchTube app errors.
    if (/uwatchtube|src\/|api\/v1|VideoCard|Library|Dashboard|Channels/i.test(msg)) consoleErrors.push(msg);
  });
  page.on('console', (m) => {
    if (m.type() !== 'error') return;
    const text = m.text();
    if (text.includes('/api/v1/') && /(500|502|503|504)/.test(text)) consoleErrors.push(text);
  });

  await page.goto(`${baseURL}/`);
  await expect(page.getByRole('heading', { name: 'Dashboard' })).toBeVisible({ timeout: 15000 });

  await page.goto(`${baseURL}/channels`);
  await expect(page.getByLabel('Channel input')).toBeVisible({ timeout: 15000 });

  await page.goto(`${baseURL}/library`);
  await expect(page.getByRole('heading', { name: 'Library' })).toBeVisible({ timeout: 15000 });
  // Real data or legitimate empty state, never a proxy failure overlay.
  await expect(page.getByText(/No videos found|Loading videos|Page 1|total/i).first()).toBeVisible({ timeout: 15000 });

  expect(failed, `API 5xx via proxy: ${failed.join('; ')}`).toEqual([]);
  expect(consoleErrors, `app console errors: ${consoleErrors.join(' | ')}`).toEqual([]);
});
