import { expect, test } from '@playwright/test';

// Real-backend thumbnail regression (no mocks): every video-card image served
// from /api/v1/videos/*/thumbnail must either load or fall back explicitly,
// and no thumbnail request may return 5xx.
test('library thumbnails load or fall back explicitly, no 5xx', async ({ page, baseURL }) => {
  const bad: string[] = [];
  const thumbStatuses: number[] = [];
  page.on('response', (r) => {
    const url = r.url();
    if (!url.includes('/thumbnail')) return;
    thumbStatuses.push(r.status());
    if (r.status() >= 500) bad.push(`${r.status()} ${url}`);
  });

  await page.goto(`${baseURL}/library`);
  await expect(page.getByRole('heading', { name: 'Library' })).toBeVisible({ timeout: 15000 });
  // Wait for the video grid to settle (cards or empty state).
  await expect(page.getByText(/No videos found|Page 1|total/i).first()).toBeVisible({ timeout: 15000 });

  // Images are lazy-loaded: scroll each card into view and wait for its
  // thumbnail request to finish before asserting.
  const cards = page.locator('[data-testid="video-card"]');
  const cardCount = await cards.count();
  expect(cardCount, 'expected library cards').toBeGreaterThan(0);
  for (let i = 0; i < cardCount; i++) {
    await cards.nth(i).scrollIntoViewIfNeeded();
    await page.waitForTimeout(400);
  }
  await page.waitForLoadState('networkidle', { timeout: 15000 }).catch(() => {});

  // Every card must show either a loaded image or the explicit fallback.
  for (let i = 0; i < cardCount; i++) {
    const card = cards.nth(i);
    if ((await card.locator('img').count()) > 0) {
      const ok = await card.locator('img').evaluate((el: HTMLImageElement) => el.complete && el.naturalWidth > 0);
      expect(ok, `card image ${i} failed to load`).toBe(true);
    } else {
      await expect(card.getByLabel('No thumbnail')).toBeVisible();
    }
  }
  expect(bad, `thumbnail 5xx: ${bad.join('; ')}`).toEqual([]);
  expect(thumbStatuses.length, 'expected real thumbnail requests').toBeGreaterThan(0);
});

test('thumbnail repair endpoint accepts requests', async ({ request, baseURL }) => {
  const list = await request.get(`${baseURL}/api/v1/videos?page=1&pageSize=1`);
  expect(list.status()).toBe(200);
  const body = await list.json();
  const id = body.items?.[0]?.id;
  expect(id).toBeTruthy();
  const repair = await request.post(`${baseURL}/api/v1/videos/${id}/thumbnail/repair`);
  expect([200, 202]).toContain(repair.status());
});

test('verify-library endpoint accepts requests', async ({ request, baseURL }) => {
  const resp = await request.post(`${baseURL}/api/v1/diagnostics/verify-library`);
  expect([200, 202]).toContain(resp.status());
});
