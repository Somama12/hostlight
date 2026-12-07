import { expect, test } from '@playwright/test';
import { adminPassword, adminUser, signIn } from './auth';

// Runs on a fresh stack before any agent enrolls (E2E_PHASE=empty).
test.skip(process.env.E2E_PHASE !== 'empty', 'only before the agent enrolls');
test.describe.configure({ mode: 'serial' });

const shots = process.env.E2E_SCREENSHOTS;
const setupCode = process.env.E2E_SETUP_CODE ?? '';

test('first run: the setup page creates the administrator with the code from the server log', async ({ page }) => {
  expect(setupCode, 'E2E_SETUP_CODE must be set').toMatch(/^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$/);
  await page.goto('/');
  await expect(page).toHaveURL(/\/setup$/);
  await expect(page.getByRole('heading', { name: 'Welcome to Hostlight' })).toBeVisible();

  await page.getByLabel('Setup code').fill('AAAA-BBBB-CCCC');
  await page.getByLabel('User name').fill(adminUser);
  await page.getByLabel('Display name').fill('E2E Admin');
  await page.getByLabel('Password', { exact: true }).fill(adminPassword);
  await page.getByLabel('Confirm password').fill(adminPassword);
  if (shots) await page.screenshot({ path: `${shots}/setup.png`, fullPage: false });
  await page.getByRole('button', { name: 'Create administrator' }).click();
  await expect(page.getByRole('alert')).toContainText('setup code does not match');

  await page.getByLabel('Setup code').fill(setupCode.toLowerCase());
  await page.getByRole('button', { name: 'Create administrator' }).click();
  await expect(page).toHaveURL(/\/hosts$/);
  await expect(page.getByTestId('user-menu')).toContainText('E2E Admin');
  await expect(page.getByTestId('user-menu')).toContainText('Admin');
});

test('setup cannot run twice', async ({ page }) => {
  await page.goto('/setup');
  await expect(page).toHaveURL(/\/login$/);
  const resp = await page.request.post('/api/v1/auth/setup', {
    data: { setup_code: setupCode, user_name: 'intruder', password: 'intruder passphrase' },
    headers: { 'X-Hostlight-Client': 'e2e' },
  });
  expect(resp.status()).toBe(409);
});

test('the API refuses requests without a session', async ({ request }) => {
  const resp = await request.get('/api/v1/hosts');
  expect(resp.status()).toBe(401);
  expect((await resp.json()).title).toBe('Sign-in required');
});

test('sign-in rejects a wrong password, then signs in and returns to the requested page; sign-out ends the session', async ({ page }) => {
  await page.goto('/hosts?refresh=off');
  await expect(page).toHaveURL(/\/login\?redirect=/);
  await page.getByLabel('User name').fill(adminUser);
  await page.getByLabel('Password').fill('not the password');
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('alert')).toContainText('user name or password is not correct');
  await page.getByLabel('Password').fill(adminPassword);
  if (shots) await page.screenshot({ path: `${shots}/login.png`, fullPage: false });
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page).toHaveURL(/\/hosts\?refresh=off$/);

  const cookies = await page.context().cookies();
  const session = cookies.find((c) => c.name === 'hostlight_session');
  expect(session?.httpOnly).toBe(true);
  expect(session?.sameSite).toBe('Strict');

  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page).toHaveURL(/\/login$/);
  // The old cookie no longer works anywhere: the server revoked the session.
  const replay = await page.request.get('/api/v1/hosts', { headers: { Cookie: `hostlight_session=${session!.value}` } });
  expect(replay.status()).toBe(401);
});

test('a fresh install gives an admin the command to add the first host', async ({ page }) => {
  await signIn(page);
  await page.goto('/');
  await expect(page).toHaveURL(/\/hosts$/);
  await expect(page.getByTestId('no-hosts')).toContainText('No hosts yet');
  await page.getByTestId('no-hosts').getByRole('button', { name: 'Add host' }).click();
  await page.getByRole('button', { name: 'Create install command' }).click();
  const command = page.getByTestId('agent-install-command');
  await expect(command).toContainText('/scripts/install-agent.sh');
  await expect(command).toContainText(/--token hlet_[A-Za-z0-9_-]+/);
  await expect(page.getByTestId('server-version')).toContainText('Hostlight');
});
