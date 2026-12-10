import { defineConfig, devices } from '@playwright/test';

// Real-backend config: NO API mocks. Expects a running backend on E2E_API_URL
// (bypasses Vite) or a Vite proxy baseURL. Used by scripts/real-e2e.* which
// start ASP.NET Core (dedicated TEST database) + Vite proxy, then run this.
export default defineConfig({
  testDir: './tests/real',
  timeout: 30_000,
  retries: 0,
  use: {
    baseURL: process.env.E2E_BASE_URL ?? 'http://localhost:5174',
    trace: 'retain-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
});
