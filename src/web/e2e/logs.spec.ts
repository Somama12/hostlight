import { expect, test } from './auth';

// Runs against the real stack while scripts/e2e.sh writes numbered "e2e-log" lines
// (about 5 per second, mixed levels) into a file the real agent tails.
const phase = process.env.E2E_PHASE;
const hostName = process.env.E2E_HOST_NAME ?? '';
const shots = process.env.E2E_SCREENSHOTS;
const journald = process.env.E2E_JOURNALD === '1';

test.describe('logs while the agent reports', () => {
  test.skip(phase !== 'live', 'only while the agent is reporting');
  test.describe.configure({ mode: 'serial' });

  test('search finds the agent\'s lines, with volume, filters and details', async ({ page }) => {
    await page.goto('/logs?q=e2e-log&range=15m');
    await expect(page.getByRole('heading', { name: 'Logs', level: 1 })).toBeVisible();
    const rows = page.getByTestId('log-row');
    await expect(rows.first()).toContainText('e2e-log');
    await expect(rows.first()).toContainText(hostName);
    await expect(page.getByTestId('log-count')).toContainText(/\d+ lines in the last 15 minutes/);
    await expect(page.getByRole('img', { name: /Log volume/ })).toBeVisible();
    if (shots) await page.screenshot({ path: `${shots}/logs-search.png` });

    await page.getByLabel('Level').selectOption('error');
    await expect(page).toHaveURL(/level=error/);
    await expect(rows.first()).toContainText('ERROR');
    for (const text of await rows.allTextContents()) expect(text).toMatch(/Error|Fatal/);

    await rows.first().getByRole('button').first().click();
    const detail = rows.first();
    await expect(detail).toContainText('log.file.name');
    await expect(detail).toContainText('app.log');
    await expect(detail.getByRole('link', { name: 'Open host' })).toBeVisible();
    if (shots) await page.screenshot({ path: `${shots}/logs-detail.png` });

    // Phrase search and exclusion through the search box.
    await page.getByLabel('Search logs').fill('"checkout step 3" -WARN');
    await page.getByRole('button', { name: 'Search', exact: true }).click();
    await expect(page).toHaveURL(/q=%22checkout/);
    await expect(rows.first()).toContainText('checkout step 3');
  });

  test('live tail shows new lines as the agent ships them', async ({ page }) => {
    await page.goto('/logs?q=e2e-log&live=true');
    await expect(page.getByTestId('live-status')).toContainText('Live');
    const first = page.getByTestId('log-row').first();
    await expect(first).toContainText('e2e-log');
    const before = (await first.textContent())!.match(/e2e-log (\d+)/)![1]!;
    // The writer adds lines continuously; a newer one must appear on top without a reload.
    await expect
      .poll(async () => Number((await first.textContent())!.match(/e2e-log (\d+)/)?.[1] ?? 0), { timeout: 30_000 })
      .toBeGreaterThan(Number(before));
    if (shots) await page.screenshot({ path: `${shots}/logs-live.png` });

    await page.getByRole('button', { name: 'Pause' }).click();
    await expect(page.getByTestId('live-status')).toContainText('Paused');
  });

  test('journald entries are searchable by service', async ({ page }) => {
    test.skip(!journald, 'journald is not readable on this host');
    await page.goto('/logs?q=e2e+journald+marker&range=15m');
    const row = page.getByTestId('log-row').first();
    await expect(row).toContainText('hostlight-e2e');
    await expect(row).toContainText('Error');
  });

  test('the host page links to its logs', async ({ page }) => {
    await page.goto('/hosts');
    await page.getByRole('link', { name: hostName }).first().click();
    await page.getByTestId('host-logs-link').click();
    await expect(page).toHaveURL(/\/logs\?host=/);
    await expect(page.getByTestId('log-row').first()).toContainText(hostName);
  });
});

test.describe('logs while ClickHouse is stopped', () => {
  test.skip(phase !== 'clickhouse-down', 'only while ClickHouse is stopped');

  test('the logs page explains the outage and offers a retry', async ({ page }) => {
    await page.goto('/logs');
    await expect(page.getByText('Could not search logs')).toBeVisible({ timeout: 30_000 });
    await expect(page.getByText(/ClickHouse/).first()).toBeVisible();
    await expect(page.getByRole('button', { name: /Retry/ }).first()).toBeVisible();
  });
});
