import { expect, test as base, type Page } from '@playwright/test';

// The administrator created in the "empty" phase (scripts/e2e.sh sets these).
export const adminUser = process.env.E2E_ADMIN_USER ?? 'e2e-admin';
export const adminPassword = process.env.E2E_ADMIN_PASSWORD ?? 'e2e admin passphrase';

/** Signs in through the real API; the browser context keeps the session cookie. */
export async function signIn(page: Page, userName = adminUser, password = adminPassword) {
  const resp = await page.request.post('/api/v1/auth/login', {
    data: { user_name: userName, password },
    headers: { 'X-Hostlight-Client': 'e2e' },
  });
  expect(resp.status(), await resp.text()).toBe(200);
}

/** A test whose page is already signed in as the administrator. */
export const test = base.extend({
  page: async ({ page }, provide) => {
    await signIn(page);
    await provide(page);
  },
});

export { expect };
