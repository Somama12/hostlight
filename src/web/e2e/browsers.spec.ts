import { test as base } from '@playwright/test';
import { adminPassword, adminUser, expect, test, watchCsp } from './auth';

// A cross-browser pass over the main screens. It runs in Chromium, Firefox and WebKit
// (the engine behind Safari) while the real agent reports (E2E_PHASE=live), so it covers
// what differs between engines: the session cookie, charts, server-sent events for live
// tail, forms and the Content-Security-Policy. The other specs run in Chromium only.
const phase = process.env.E2E_PHASE;
const hostName = process.env.E2E_HOST_NAME ?? '';
const shots = process.env.E2E_SCREENSHOTS;

test.skip(phase !== 'live', 'only while the agent is reporting');

/** Fails the test on any uncaught script error in the page. */
function trackErrors(page: import('@playwright/test').Page) {
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  return errors;
}

base('signs in through the form and out again', async ({ page, browserName }) => {
  base.skip(phase !== 'live', 'only while the agent is reporting');
  const errors = trackErrors(page);
  const violations = watchCsp(page);
  await page.goto('/hosts');
  await expect(page).toHaveURL(/\/login/);
  await page.getByLabel('User name').fill(adminUser);
  await page.getByLabel('Password').fill(adminPassword);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByTestId('hosts-table').getByRole('row').filter({ hasText: hostName })).toHaveCount(1);
  // The session survives a reload, so the browser kept the SameSite=Strict cookie.
  await page.reload();
  await expect(page.getByTestId('user-menu')).toContainText('Admin');
  if (shots)
    await page.screenshot({
      path: `${shots}/browser-${browserName}-hosts.png`,
    });

  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page).toHaveURL(/\/login/);
  await page.goto('/hosts');
  await expect(page).toHaveURL(/\/login/);
  expect(errors).toEqual([]);
  expect(violations, 'Content-Security-Policy violations').toEqual([]);
});

test('host charts draw', async ({ page }) => {
  const errors = trackErrors(page);
  await page.goto('/hosts');
  await page.getByTestId('hosts-table').getByRole('link', { name: hostName }).click();
  await expect(page.getByTestId('host-title')).toContainText(hostName);
  for (const id of ['cpu-usage', 'memory-usage']) {
    await expect(page.getByTestId(`panel-${id}`).locator('canvas').first(), id).toBeVisible();
  }
  await expect(page.getByRole('alert')).toHaveCount(0);
  expect(errors).toEqual([]);
});

test('log search and live tail work', async ({ page, browserName }) => {
  const errors = trackErrors(page);
  await page.goto('/logs?q=e2e-log&range=15m');
  const rows = page.getByTestId('log-row');
  await expect(rows.first()).toContainText('e2e-log');
  await expect(page.getByRole('img', { name: /Log volume/ })).toBeVisible();

  await page.goto('/logs?q=e2e-log&live=true');
  await expect(page.getByTestId('live-status')).toContainText('Live');
  const first = rows.first();
  await expect(first).toContainText('e2e-log');
  const lineNo = async () => Number((await first.textContent())?.match(/e2e-log (\d+)/)?.[1] ?? 0);
  const before = await lineNo();
  // New lines arrive over server-sent events, without a reload.
  await expect.poll(lineNo, { timeout: 30_000 }).toBeGreaterThan(before);
  if (shots)
    await page.screenshot({
      path: `${shots}/browser-${browserName}-live-tail.png`,
    });
  await page.getByRole('button', { name: 'Pause' }).click();
  await expect(page.getByTestId('live-status')).toContainText('Paused');
  expect(errors).toEqual([]);
});

test('settings forms work: API key, retention, audit log', async ({ page, browserName }) => {
  const errors = trackErrors(page);
  const name = `browser-${browserName}-${Date.now()}`;
  await page.goto('/settings/api-keys');
  await page.getByRole('button', { name: 'Create key' }).click();
  const form = page.getByRole('region', { name: 'Create API key' });
  await form.getByLabel('Name').fill(name);
  await form.getByRole('button', { name: 'Create key' }).click();
  await expect(page.getByTestId('ingest-key-secret')).toHaveText(/^\s*hlik_/);
  await page.getByRole('button', { name: 'Done' }).click();
  const row = page.getByTestId('ingest-keys-table').getByRole('row').filter({ hasText: name });
  await row.getByRole('button', { name: `Revoke ${name}` }).click();
  await row.getByRole('button', { name: `Revoke ${name}`, exact: true }).click();
  await expect(row).toContainText('Revoked');

  await page.goto('/settings/retention');
  await expect(page.getByRole('heading', { name: 'Data retention', level: 1 })).toBeVisible();
  await expect(page.getByTestId('storage-table')).toBeVisible();

  await page.goto('/settings/audit');
  await expect(page.getByTestId('audit-table').getByRole('row').filter({ hasText: name }).first()).toBeVisible();
  if (shots)
    await page.screenshot({
      path: `${shots}/browser-${browserName}-audit.png`,
    });
  expect(errors).toEqual([]);
});

test('alert rule form switches to a log search', async ({ page }) => {
  const errors = trackErrors(page);
  await page.goto('/alerts/rules');
  await expect(page.getByTestId('rules-table')).toContainText('Host not reporting');
  await page.getByRole('link', { name: 'New rule' }).click();
  await page.getByLabel('Watch').selectOption('log_count');
  await expect(page.getByLabel('Log search')).toBeVisible();
  await page.getByLabel('Log search').fill('level:error');
  await expect(page.getByLabel('Log search')).toHaveValue('level:error');
  expect(errors).toEqual([]);
});
