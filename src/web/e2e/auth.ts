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

/**
 * Collects the Content-Security-Policy violations the browser reports. Chromium and WebKit
 * say "Content Security Policy", Firefox says "Content-Security-Policy".
 */
export function watchCsp(page: Page) {
  const violations: string[] = [];
  page.on('console', (msg) => {
    if (msg.type() === 'error' && /Content[- ]Security[- ]Policy/i.test(msg.text())) violations.push(msg.text());
  });
  return violations;
}

/**
 * A test whose page is already signed in as the administrator. It also fails when the
 * browser reports a Content-Security-Policy violation, so the server's CSP header is
 * checked against every page the tests visit.
 */
export const test = base.extend({
  page: async ({ page }, provide) => {
    const violations = watchCsp(page);
    await signIn(page);
    await provide(page);
    expect(violations, 'Content-Security-Policy violations').toEqual([]);
  },
});

export { expect };
