import { expect, test } from '@playwright/test';

// Runs on a fresh stack before any agent enrolls (E2E_PHASE=empty).
test.skip(process.env.E2E_PHASE !== 'empty', 'only before the agent enrolls');

test('a fresh install explains how to add the first host', async ({ page }) => {
  await page.goto('/');
  await expect(page).toHaveURL(/\/hosts$/);
  await expect(page.getByTestId('no-hosts')).toContainText('No hosts yet');
  await expect(page.getByTestId('no-hosts')).toContainText('enrollment-token create');
});
