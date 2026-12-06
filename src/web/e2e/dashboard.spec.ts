import type { Page } from '@playwright/test';
import { expect, signIn, test } from './auth';

// Runs while the real agent reports into the stack (E2E_PHASE=live).
test.skip(process.env.E2E_PHASE !== 'live', 'only while the agent is reporting');

const hostName = process.env.E2E_HOST_NAME ?? '';
const shots = process.env.E2E_SCREENSHOTS;

const CHARTS = [
  'cpu-usage',
  'load-average',
  'memory-usage',
  'disk-throughput',
  'disk-operations',
  'network-traffic',
  'network-packets',
  'file-system-usage',
];

async function openHost(page: Page) {
  await page.goto('/hosts');
  const row = page.getByTestId('hosts-table').getByRole('row').filter({ hasText: hostName });
  await expect(row).toHaveCount(1);
  await row.getByRole('link', { name: hostName }).click();
  await expect(page.getByTestId('host-title')).toContainText(hostName);
}

test('the overview lists the enrolled host as online with real values', async ({ page }) => {
  expect(hostName, 'E2E_HOST_NAME must be set').not.toBe('');
  await page.goto('/hosts');
  const row = page.getByTestId('hosts-table').getByRole('row').filter({ hasText: hostName });
  await expect(row).toContainText('Online');
  // CPU and memory come from the agent; a percentage means a real sample arrived.
  await expect(row.locator('td').nth(2)).toHaveText(/\d+(\.\d+)?%/);
  await expect(row.locator('td').nth(3)).toHaveText(/\d+(\.\d+)?%/);
  await expect(row.locator('td').nth(7)).toHaveText(/\d+s ago|\dm ago/);
  if (shots) await page.screenshot({ path: `${shots}/hosts.png`, fullPage: true });
});

test('the host page shows stats and draws every chart from the API', async ({ page }) => {
  await openHost(page);
  for (const id of ['stat-cpu', 'stat-memory', 'stat-load', 'stat-uptime', 'stat-disk']) {
    await expect(page.getByTestId(id).locator('.stat-value')).not.toHaveText('No data');
  }
  // Swap is either a value or "None" on hosts without swap; both come from the agent.
  await expect(page.getByTestId('stat-swap').locator('.stat-value')).toHaveText(/%|None/);
  for (const id of CHARTS) {
    await expect(page.getByTestId(`panel-${id}`).locator('canvas').first(), id).toBeVisible();
  }
  await expect(page.getByTestId('panel-swap-usage')).toBeVisible();
  await expect(page.getByTestId('panel-filesystems').locator('tbody tr').first()).toBeVisible();
  await expect(page.getByRole('alert')).toHaveCount(0);
  if (shots) await page.screenshot({ path: `${shots}/host-1h.png`, fullPage: true });
});

test('every time range queries the API and renders', async ({ page }) => {
  await openHost(page);
  // 1h is the default and already loaded; it is checked last, from the cache.
  for (const range of ['15m', '6h', '24h', '7d', '1h']) {
    const button = page.getByRole('group', { name: 'Time range' }).getByRole('button', { name: range, exact: true });
    if (range === '1h') {
      await button.click();
    } else {
      const response = page.waitForResponse((r) => r.url().includes('/timeseries?') && r.url().includes(`range=${range}&`));
      await button.click();
      const r = await response;
      expect(r.status(), range).toBe(200);
      const body = await r.json();
      expect(body.timestamps.length, range).toBeGreaterThan(10);
    }
    await expect(button).toHaveAttribute('aria-pressed', 'true');
    await expect(page).toHaveURL(new RegExp(`range=${range}`));
    await expect(page.getByTestId('panel-cpu-usage').locator('canvas').first()).toBeVisible();
    await expect(page.getByRole('alert')).toHaveCount(0);
    if (shots && range === '15m') await page.screenshot({ path: `${shots}/host-15m.png`, fullPage: true });
  }
});

test('the host picker and shared URLs keep the selected range', async ({ page }) => {
  await openHost(page);
  await page.getByRole('group', { name: 'Time range' }).getByRole('button', { name: '6h', exact: true }).click();
  const url = page.url();
  await page.goto(url);
  await expect(page.getByRole('button', { name: '6h', exact: true })).toHaveAttribute('aria-pressed', 'true');
  const picker = page.getByRole('combobox', { name: 'Select host' });
  await expect(picker.locator('option', { hasText: hostName })).toHaveCount(1);
});

test('automatic refresh polls the API', async ({ page }) => {
  await openHost(page);
  await page.getByRole('combobox', { name: 'Automatic refresh' }).selectOption('10s');
  await expect(page).toHaveURL(/refresh=10s/);
  const before = Date.now();
  await page.waitForResponse((r) => r.url().includes('/timeseries?'), { timeout: 20_000 });
  expect(Date.now() - before).toBeLessThan(20_000);
});

test('an unknown host shows a not found page', async ({ page }) => {
  await page.goto('/hosts/00000000-0000-0000-0000-000000000000');
  await expect(page.getByTestId('host-not-found')).toBeVisible();
});

test('the layout works on a phone', async ({ browser }) => {
  const ctx = await browser.newContext({ viewport: { width: 390, height: 844 }, deviceScaleFactor: 2 });
  const page = await ctx.newPage();
  await signIn(page);
  await openHost(page);
  await expect(page.getByTestId('panel-cpu-usage').locator('canvas').first()).toBeVisible();
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(overflow).toBeLessThanOrEqual(1);
  if (shots) await page.screenshot({ path: `${shots}/host-mobile.png`, fullPage: false });
  await ctx.close();
});
