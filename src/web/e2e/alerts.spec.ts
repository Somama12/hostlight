import type { APIRequestContext } from '@playwright/test';
import { expect, test } from './auth';

// Runs while the real agent reports into the stack (E2E_PHASE=live). The e2e compose
// override adds Mailpit (SMTP on mailpit:1025, API on 127.0.0.1:8025) and a webhook sink
// (webhook-sink:9099, requests listed on 127.0.0.1:9099), and evaluates every 5 s.
test.skip(process.env.E2E_PHASE !== 'live', 'only while the agent is reporting');

const hostName = process.env.E2E_HOST_NAME ?? '';
const shots = process.env.E2E_SCREENSHOTS;
const SINK = 'http://127.0.0.1:9099';
const MAILPIT = 'http://127.0.0.1:8025';
const rule = 'E2E CPU canary';

interface SinkRequest {
  path: string;
  body: string;
  headers: Record<string, string>;
}

async function sinkRequests(request: APIRequestContext): Promise<SinkRequest[]> {
  return (await (await request.get(`${SINK}/requests`)).json()) as SinkRequest[];
}

async function mailSubjects(request: APIRequestContext): Promise<string[]> {
  const body = (await (await request.get(`${MAILPIT}/api/v1/messages`)).json()) as { messages: { Subject: string }[] };
  return body.messages.map((m) => m.Subject);
}

test.describe.configure({ mode: 'serial' });

test('an admin adds webhook and email channels and tests them', async ({ page }) => {
  await page.goto('/alerts/channels');
  await expect(page.getByRole('heading', { name: 'Notification channels' })).toBeVisible();

  await page.getByRole('button', { name: 'Add channel' }).click();
  let form = page.getByRole('region', { name: 'Add channel' });
  await form.getByLabel('Type').selectOption('webhook');
  await form.getByLabel('Name').fill('Ops webhook');
  await form.getByLabel('URL').fill('http://webhook-sink:9099/hook');
  await form.getByLabel('Signing secret').fill('e2e-signing-secret');
  await form.getByRole('button', { name: 'Add channel' }).click();
  await expect(page.getByTestId('channels-table')).toContainText('Ops webhook');

  await page.getByRole('button', { name: 'Add channel' }).click();
  form = page.getByRole('region', { name: 'Add channel' });
  await form.getByLabel('Type').selectOption('email');
  await form.getByLabel('Name').fill('On-call email');
  await form.getByLabel('Email addresses').fill('oncall@example.com');
  await form.getByRole('button', { name: 'Add channel' }).click();
  const emailRow = page.getByTestId('channels-table').getByRole('row').filter({ hasText: 'On-call email' });
  await expect(emailRow).toContainText('oncall@example.com');

  // Secrets never come back: the table shows only scheme and host.
  const hookRow = page.getByTestId('channels-table').getByRole('row').filter({ hasText: 'Ops webhook' });
  await expect(hookRow).toContainText('http://webhook-sink:9099/…');
  await hookRow.getByRole('button', { name: 'Test' }).click();
  await expect(hookRow).toContainText('Test sent');
  await emailRow.getByRole('button', { name: 'Test' }).click();
  await expect(emailRow).toContainText('Test sent');
  await expect.poll(() => mailSubjects(page.request)).toContain('[TEST] Test notification');
  const test = (await sinkRequests(page.request)).find((r) => r.path === '/hook');
  expect(test, 'webhook test request').toBeTruthy();
  expect(JSON.parse(test!.body)).toMatchObject({ status: 'test', version: 1 });
  expect(test!.headers['x-hostlight-signature']).toMatch(/^sha256=[0-9a-f]{64}$/);
  if (shots) await page.screenshot({ path: `${shots}/alerts-channels.png` });
});

test('a rule on the real host fires, notifies, can be silenced, and resolves', async ({ page }) => {
  // Waits for real evaluations (every 5 s) and the page's 30 s refresh.
  test.setTimeout(240_000);
  // CPU is always above 0 %, so this rule fires within one evaluation.
  await page.goto('/alerts/rules');
  await expect(page.getByTestId('rules-table')).toContainText('Host not reporting');
  await page.getByRole('link', { name: 'New rule' }).click();
  await page.getByLabel('Name').fill(rule);
  await page.getByLabel('Severity').selectOption('critical');
  await page.getByLabel('Watch').selectOption('cpu_utilization');
  await page.getByLabel('Window').selectOption('60');
  await page.getByLabel('Threshold (%)').fill('0');
  await page.getByLabel('For', { exact: true }).selectOption('0');
  await expect(page.getByTestId('rule-preview')).toContainText('CPU usage above 0 % (average over 1 min)');
  if (shots) await page.screenshot({ path: `${shots}/alerts-rule-editor.png`, fullPage: true });
  await page.getByRole('button', { name: 'Create rule' }).click();
  await expect(page).toHaveURL(/\/alerts\/rules$/);

  await page.goto('/alerts');
  const row = page.getByTestId('alert-row').filter({ hasText: rule });
  await expect(row).toContainText('Firing', { timeout: 60_000 });
  await expect(row).toContainText(hostName);
  await expect(row).toContainText('above 0 %');
  await expect(page.getByTestId('firing-count')).not.toHaveText('0');
  if (shots) await page.screenshot({ path: `${shots}/alerts-active.png` });

  // The webhook and the email both got the firing notification, with a link back.
  await expect
    .poll(async () => (await sinkRequests(page.request)).map((r) => JSON.parse(r.body) as { status: string; rule_name: string }))
    .toContainEqual(expect.objectContaining({ status: 'firing', rule_name: rule }));
  const firing = (await sinkRequests(page.request)).map((r) => JSON.parse(r.body)).find((b) => b.status === 'firing' && b.rule_name === rule);
  expect(firing).toMatchObject({ severity: 'critical', host_name: hostName, operator: 'above', threshold: 0 });
  expect(firing.url).toMatch(/^http:\/\/127\.0\.0\.1:8080\/hosts\//);
  await expect.poll(() => mailSubjects(page.request)).toContain(`[FIRING] ${rule} on ${hostName}`);

  // The host page shows the alert above the charts.
  await row.getByRole('link', { name: hostName }).click();
  await expect(page.getByTestId('host-alerts')).toContainText(rule);
  if (shots) await page.screenshot({ path: `${shots}/alerts-host.png` });

  // Silence it for an hour from the alerts page.
  await page.goto('/alerts');
  await row.getByRole('button', { name: 'Silence' }).click();
  const silence = page.getByRole('form', { name: 'Silence alert' });
  await silence.getByLabel('Reason').fill('e2e: checking silences');
  await silence.getByRole('button', { name: 'Silence' }).click();
  await expect(row).toContainText('Silenced');
  if (shots) await page.screenshot({ path: `${shots}/alerts-silenced.png` });
  await page.goto('/alerts/silences');
  const silenceRow = page.getByTestId('silences-table').getByRole('row').filter({ hasText: 'e2e: checking silences' });
  await expect(silenceRow).toContainText('Active');
  await silenceRow.getByRole('button', { name: 'End now' }).click();
  await expect(silenceRow).toContainText('Ended');

  // Raise the threshold to 100 %: the alert resolves and a resolved notification goes out.
  await page.goto('/alerts/rules');
  await page.getByRole('link', { name: rule }).click();
  await page.getByLabel('Threshold (%)').fill('100');
  await page.getByRole('button', { name: 'Save rule' }).click();
  await expect(page).toHaveURL(/\/alerts\/rules$/);
  await page.goto('/alerts');
  await expect(page.getByTestId('alert-row').filter({ hasText: rule })).toHaveCount(0, { timeout: 60_000 });
  await expect
    .poll(async () => (await sinkRequests(page.request)).map((r) => JSON.parse(r.body) as { status: string; rule_name: string }))
    .toContainEqual(expect.objectContaining({ status: 'resolved', rule_name: rule }));
  await expect.poll(() => mailSubjects(page.request)).toContain(`[RESOLVED] ${rule} on ${hostName}`);

  await page.getByRole('button', { name: 'History' }).click();
  const history = page.getByTestId('alert-history').getByRole('row').filter({ hasText: rule });
  await expect(history.first()).toContainText('Firing →');
  await expect(history.first()).toContainText('OK');
  if (shots) await page.screenshot({ path: `${shots}/alerts-history.png` });
  await page.goto('/alerts/rules');
  await expect(page.getByTestId('rules-table').getByRole('row').filter({ hasText: rule })).toContainText('OK');
  if (shots) await page.screenshot({ path: `${shots}/alerts-rules.png` });
});

test('viewers see alerts and rules but cannot change them', async ({ page, browser }) => {
  const name = `alert-viewer-${Date.now()}`;
  const password = 'viewer passphrase 2';
  const created = await page.request.post('/api/v1/users', {
    data: { user_name: name, password, role: 'viewer' },
    headers: { 'X-Hostlight-Client': 'e2e' },
  });
  expect(created.status()).toBe(201);
  const ctx = await browser.newContext();
  const vp = await ctx.newPage();
  const login = await vp.request.post('/api/v1/auth/login', { data: { user_name: name, password }, headers: { 'X-Hostlight-Client': 'e2e' } });
  expect(login.status()).toBe(200);
  await vp.goto('/alerts/rules');
  await expect(vp.getByTestId('rules-table')).toContainText(rule);
  await expect(vp.getByRole('link', { name: 'New rule' })).toHaveCount(0);
  await expect(vp.getByRole('link', { name: 'Channels' })).toHaveCount(0);
  const post = await vp.request.post('/api/v1/alerts/rules', {
    data: { name: 'nope', signal: 'cpu_utilization', threshold: 1 },
    headers: { 'X-Hostlight-Client': 'e2e' },
  });
  expect(post.status()).toBe(403);
  await ctx.close();
});
