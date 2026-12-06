import { defineConfig, devices } from '@playwright/test';

// End-to-end tests run against a real stack (scripts/e2e.sh starts it and the
// agent). They never mock the API: what they see is what the agent reported.
const desktop = { chromium: 'Desktop Chrome', firefox: 'Desktop Firefox', webkit: 'Desktop Safari' } as const;
type Browser = keyof typeof desktop;

// E2E_BROWSERS picks the engines, e.g. "chromium,firefox,webkit" (CI). Default: Chromium.
const browsers = (process.env.E2E_BROWSERS ?? 'chromium')
  .split(',')
  .map((b) => b.trim())
  .filter((b): b is Browser => {
    if (!b) return false;
    if (b in desktop) return true;
    throw new Error(`E2E_BROWSERS: unknown browser "${b}" (use chromium, firefox, webkit)`);
  });

export default defineConfig({
  testDir: './e2e',
  timeout: 60_000,
  expect: { timeout: 20_000 },
  fullyParallel: false,
  workers: 1,
  retries: 0,
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: process.env.HOSTLIGHT_URL ?? 'http://127.0.0.1:8080',
    trace: 'off',
    screenshot: 'only-on-failure',
  },
  projects: browsers.map((name) => ({
    name,
    use: { ...devices[desktop[name]], viewport: { width: 1440, height: 1000 } },
    // Chromium runs every spec; Firefox and WebKit (Safari's engine) run the cross-browser pass.
    testMatch: name === 'chromium' ? undefined : /browsers\.spec\.ts/,
  })),
});
