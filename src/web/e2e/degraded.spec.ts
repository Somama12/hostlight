import { expect, test } from '@playwright/test';

// Runs while ClickHouse is stopped (E2E_PHASE=clickhouse-down).
test.skip(process.env.E2E_PHASE !== 'clickhouse-down', 'only while ClickHouse is stopped');

const hostName = process.env.E2E_HOST_NAME ?? '';
const shots = process.env.E2E_SCREENSHOTS;

test('with ClickHouse down the inventory still loads with a warning and charts show an error', async ({ page }) => {
  await page.goto('/hosts');
  await expect(page.getByText('Metrics are temporarily unavailable')).toBeVisible();
  const row = page.getByTestId('hosts-table').getByRole('row').filter({ hasText: hostName });
  await expect(row).toHaveCount(1);
  await row.getByRole('link', { name: hostName }).click();
  await expect(page.getByTestId('host-title')).toContainText(hostName);
  // Chart queries answer 503; after retries each panel shows what failed.
  await expect(page.getByTestId('panel-cpu-usage')).toContainText('The metrics store (ClickHouse) is unavailable.', { timeout: 30_000 });
  await expect(page.getByTestId('panel-cpu-usage').getByRole('button', { name: 'Retry' })).toBeVisible();
  if (shots) await page.screenshot({ path: `${shots}/host-clickhouse-down.png`, fullPage: false });
});
