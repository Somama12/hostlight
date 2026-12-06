import { expect, signIn, test } from './auth';

// Runs while the real agent reports into the stack (E2E_PHASE=live).
test.skip(process.env.E2E_PHASE !== 'live', 'only while the agent is reporting');

const hostName = process.env.E2E_HOST_NAME ?? '';
const shots = process.env.E2E_SCREENSHOTS;
const viewer = `viewer-${Date.now()}`;
const viewerPassword = 'viewer passphrase 1';

test('an admin adds a viewer, who can read hosts but not manage users', async ({ page, browser }) => {
  await page.goto('/hosts');
  await page.getByRole('link', { name: 'Users' }).click();
  await expect(page).toHaveURL(/\/users$/);
  await page.getByRole('button', { name: 'Add user' }).click();
  const form = page.getByRole('region', { name: 'Add user' });
  await form.getByLabel('User name').fill(viewer);
  await form.getByLabel('Display name').fill('Vic Viewer');
  await form.getByLabel('Initial password').fill(viewerPassword);
  await form.getByRole('button', { name: 'Add user' }).click();
  const row = page.getByTestId('users-table').getByRole('row').filter({ hasText: viewer });
  await expect(row).toContainText('Viewer');
  await expect(row).toContainText('Never');
  if (shots) await page.screenshot({ path: `${shots}/users.png`, fullPage: false });

  const ctx = await browser.newContext();
  const vp = await ctx.newPage();
  await vp.goto('/login');
  await vp.getByLabel('User name').fill(viewer);
  await vp.getByLabel('Password').fill(viewerPassword);
  await vp.getByRole('button', { name: 'Sign in' }).click();
  await expect(vp.getByTestId('hosts-table').getByRole('row').filter({ hasText: hostName })).toHaveCount(1);
  await expect(vp.getByTestId('user-menu')).toContainText('Viewer');
  await expect(vp.getByRole('link', { name: 'Users' })).toHaveCount(0);
  await vp.goto('/users');
  await expect(vp).toHaveURL(/\/hosts$/);
  expect((await vp.request.get('/api/v1/users')).status()).toBe(403);
  if (shots) await vp.screenshot({ path: `${shots}/hosts-viewer.png`, fullPage: false });

  // Deleting the viewer ends their session at once.
  await page.reload();
  await row.getByRole('button', { name: `Delete ${viewer}` }).click();
  await row.getByRole('button', { name: `Delete ${viewer}` }).click();
  await expect(row).toHaveCount(0);
  expect((await vp.request.get('/api/v1/hosts')).status()).toBe(401);
  await ctx.close();
});

test('the account page changes the password', async ({ browser }) => {
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  await signIn(page);
  const name = `pw-${Date.now()}`;
  const created = await page.request.post('/api/v1/users', {
    data: { user_name: name, password: 'first passphrase 1', role: 'viewer' },
    headers: { 'X-Hostlight-Client': 'e2e' },
  });
  expect(created.status()).toBe(201);
  await ctx.clearCookies();
  await signIn(page, name, 'first passphrase 1');
  await page.goto('/account');
  await page.getByLabel('Current password').fill('first passphrase 1');
  await page.getByLabel('New password', { exact: true }).fill('second passphrase 2');
  await page.getByLabel('Confirm new password').fill('second passphrase 2');
  await page.getByRole('button', { name: 'Change password' }).click();
  await expect(page.getByRole('status')).toContainText('Password changed');
  await ctx.clearCookies();
  await signIn(page, name, 'second passphrase 2');
  await ctx.close();
});
