import { expect, test, type Page } from '../src/SyncForge.Web/node_modules/@playwright/test';
import { readFileSync } from 'node:fs';

const password = process.env.SYNCFORGE_E2E_PASSWORD;
const json = readFileSync('../../samples/json/supplier-purchase-order.json', 'utf8');
const malformed = readFileSync('../../samples/invalid/malformed-shipment.xml', 'utf8');

async function signIn(page: Page) {
  await page.goto('/');
  await page.getByLabel('Username').fill('admin');
  await page.getByLabel('Password').fill(password!);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Operations overview' })).toBeVisible();
}
async function ingest(page: Page, code: string, type: string, content: string) {
  const partners = await (await page.request.get('/api/partners')).json() as { id: string; code: string }[];
  const partnerId = partners.find(partner => partner.code === code)?.id;
  expect(partnerId).toBeTruthy();
  const response = await page.request.post('/api/transactions/ingest', { data: { partnerId, type, content } });
  expect(response.status()).toBe(202);
  const transaction: { id: string } = await response.json();
  await page.goto(`/transactions/${transaction.id}`);
  return transaction.id;
}

test.skip(!password, 'Set SYNCFORGE_E2E_PASSWORD after starting and seeding the full stack.');

test.beforeEach(async ({ page }) => {
  await signIn(page);
});

test('onboards a supplier, approves a mapping, tests and activates it', async ({ page, context }) => {
  await page.getByRole('link', { name: 'Trading Partners' }).click();
  await page.getByRole('button', { name: 'Onboard partner' }).click();
  const code = `E2E-${Date.now()}`;
  await page.getByLabel('Company name').fill(`Synthetic supplier ${code}`);
  await page.getByLabel('Partner code').fill(code);
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.getByLabel('Input format').selectOption('Json');
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.getByRole('button', { name: 'Save and continue' }).click();
  await page.getByLabel('Sample file').setInputFiles({ name: 'sample.json', mimeType: 'application/json', buffer: Buffer.from(json) });
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  const popup = context.waitForEvent('page');
  await page.getByRole('link', { name: 'Open Mapping Studio' }).click();
  const studio = await popup;
  await studio.getByLabel('Sample content').fill(json);
  await studio.getByRole('button', { name: 'Inspect and suggest mappings' }).click();
  await studio.getByRole('button', { name: 'Use suggestions' }).click();
  await studio.getByRole('button', { name: 'Preview output' }).click();
  await studio.getByRole('button', { name: 'Save draft' }).click();
  await studio.getByRole('button', { name: 'Approve' }).click();
  await expect(studio.getByText('Active', { exact: true })).toBeVisible();
  await studio.close();
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.getByRole('button', { name: 'Run sample integration' }).click();
  await expect(page.getByRole('link', { name: 'Processed' })).toBeVisible({ timeout: 45_000 });
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.getByRole('button', { name: 'Activate partner' }).click();
  await expect(page.getByRole('row').filter({ hasText: code }).getByText('Active')).toBeVisible();
});

test('processes a document through Azure Functions and displays its canonical payload', async ({ page }) => {
  await ingest(page, 'DEMO-SUPPLY', 'PurchaseOrder', json.replace('PO-DEMO-100', `E2E-${Date.now()}`));
  await expect(page.getByText('Processed', { exact: true }).first()).toBeVisible({ timeout: 45_000 });
  await page.getByRole('button', { name: 'canonical' }).click();
  await expect(page.locator('pre')).toContainText('PAPER-A4');
});

test('diagnoses a rejected document and replays only after confirmation', async ({ page }) => {
  await ingest(page, 'DEMO-CARRIER', 'Shipment', malformed.replace('SHIP-DEMO-BAD', `BAD-${Date.now()}`));
  await expect(page.getByText('Validation Failed', { exact: true }).first()).toBeVisible({ timeout: 45_000 });
  await page.getByRole('button', { name: 'Request diagnosis' }).click();
  await expect(page.getByText('Rule-based', { exact: false })).toBeVisible();
  page.once('dialog', dialog => dialog.accept());
  await page.getByRole('button', { name: 'Replay' }).click();
  await expect(page.getByText('Replay requested', { exact: true })).toBeVisible({ timeout: 45_000 });
});

test('loads all operations pages with scoped API data and uploads a CSV from Document Explorer', async ({ page }) => {
  const nav = page.getByRole('navigation', { name: 'Primary navigation' });
  const routes = [
    ['Overview', 'Operations overview', '/api/dashboard/summary'],
    ['Transactions', 'Transactions', '/api/transactions?'],
    ['Trading Partners', 'Trading partners', '/api/partners'],
    ['Mapping Studio', 'Mapping Studio', '/api/mappings'],
    ['Document Explorer', 'Document Explorer', '/api/transactions?'],
    ['Failed Transactions', 'Failed Transactions', 'failedOnly=true'],
    ['AI Diagnostics', 'AI Diagnostics', 'failedOnly=true'],
    ['Analytics', 'Analytics', '/api/dashboard/trends'],
    ['Audit Logs', 'Audit Logs', '/api/audit-events'],
    ['Settings', 'Settings', '/api/assistant/status'],
  ];
  for (const [label, title, endpoint] of routes) {
    const loaded = page.waitForResponse(response => response.url().includes(endpoint) && response.ok());
    await nav.getByRole('link', { name: label, exact: true }).click();
    await expect(page.getByRole('heading', { name: title, exact: true })).toBeVisible();
    await loaded;
  }
  await expect(page.getByText('Configured provider', { exact: true })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Worker and backlog' })).toBeVisible();
  const dueOutbox = page.locator('dt:has-text("Due outbox") + dd');
  await expect(dueOutbox).toHaveText(/^\d+$/);
  await nav.getByRole('link', { name: 'Document Explorer', exact: true }).click();
  await page.getByRole('button', { name: 'Upload document' }).click();
  const warehouse = (await (await page.request.get('/api/partners')).json())
    .find((partner: { code: string }) => partner.code === 'DEMO-WAREHOUSE');
  await page.getByRole('combobox', { name: 'Trading partner', exact: true }).selectOption(warehouse.id);
  await page.locator('form').getByRole('combobox', { name: 'Document type', exact: true }).selectOption('Shipment');
  const csv = readFileSync('../../samples/csv/warehouse-shipment.csv', 'utf8').replaceAll('SHIP-DEMO-100', `AUDIT-${Date.now()}`);
  await page.getByLabel('File', { exact: true }).setInputFiles({ name: 'shipment.csv', mimeType: 'text/csv', buffer: Buffer.from(csv) });
  await page.getByRole('button', { name: 'Submit document' }).click();
  await expect(page.getByText('Processed', { exact: true }).first()).toBeVisible({ timeout: 45_000 });
  await page.getByRole('button', { name: 'canonical' }).click();
  await expect(page.locator('pre')).toContainText('"items"');
});

test('processes all four X12 transaction types through the live queue', async ({ page }) => {
  const code = `X12-${Date.now()}`;
  const types = ['PurchaseOrder', 'Shipment', 'Invoice', 'Acknowledgment'];
  const response = await page.request.post('/api/partners', { data: {
    name: 'Synthetic X12 browser audit', code, type: 'Retailer', active: true,
    documentTypes: types, inputFormat: 'X12', outputFormat: 'Json', protocol: 'Rest',
  } });
  expect(response.status()).toBe(201);
  const partnerId = (await response.json()).id;
  for (const type of types) {
    const sample = readFileSync(`../../samples/edi/${type}-retail.edi`, 'utf8');
    const id = await ingest(page, code, type, sample);
    await expect(page.getByText('Processed', { exact: true }).first()).toBeVisible({ timeout: 45_000 });
    const detail = await (await page.request.get(`/api/transactions/${id}`)).json();
    if (type === 'Invoice') expect(detail.order).toBeTruthy();
    const output = await (await page.request.get(`/api/transactions/${id}/payload?kind=outbound`)).text();
    expect(output).toContain(type === 'Acknowledgment' ? '"accepted":true' : 'AK5*A');
    await expect(page.getByRole('region', { name: 'EDI segments' })).toBeVisible();
    if (type === 'PurchaseOrder') {
      await page.getByRole('button', { name: 'Raw text' }).click();
      await expect(page.getByLabel('Document text')).toContainText('BEG*');
    }
  }
  await page.getByRole('link', { name: 'Analytics', exact: true }).click();
  await page.getByRole('combobox', { name: 'Trading partner' }).selectOption(partnerId);
  await expect(page.locator('.metric').filter({ hasText: 'Total transactions' })).toContainText('4');
});

test('compares mapping versions and restores a previously approved version', async ({ page }) => {
  const code = `MAP-${Date.now()}`;
  const partner = await page.request.post('/api/partners', { data: {
    name: 'Synthetic mapping comparison', code, type: 'Supplier', active: true,
    documentTypes: ['PurchaseOrder'], inputFormat: 'Json', outputFormat: 'Json', protocol: 'Rest',
  } });
  expect(partner.status()).toBe(201);
  const { id: partnerId } = await partner.json();
  const targets = ['orderId', 'orderDate', 'lines[].productId', 'lines[].quantity', 'lines[].unitPrice'];
  async function approveDraft(extra: { source: string; target: string; operation: string }[]) {
    const draft = await page.request.post('/api/mappings', { data: {
      partnerId, type: 'PurchaseOrder', format: 'Json',
      rules: [...targets.map(target => ({ source: target, target, operation: 'copy' })), ...extra],
    } });
    expect(draft.status()).toBe(201);
    const { id } = await draft.json();
    expect((await page.request.post(`/api/mappings/${id}/approve`, { data: {} })).ok()).toBeTruthy();
    return id;
  }
  const original = await approveDraft([]);
  const replacement = await approveDraft([{ source: 'currency', target: 'currency', operation: 'upper' }]);
  await page.goto(`/mappings?partner=${partnerId}`);
  const current = page.getByRole('row').filter({ hasText: 'Active' });
  await current.getByRole('button', { name: 'Inspect' }).click();
  await page.getByRole('combobox', { name: 'Compare with version' }).selectOption(original);
  await expect(page.locator('pre').filter({ hasText: 'currency' })).toBeVisible();
  await page.getByRole('button', { name: 'Restore' }).click();
  await expect.poll(async () => {
    const rows = await (await page.request.get(`/api/mappings?partnerId=${partnerId}`)).json();
    return rows.find((row: { id: string; active: boolean }) => row.active)?.id;
  }).toBe(original);
  const history = await (await page.request.get(`/api/mappings/${replacement}/history`)).json();
  expect(history.some((row: { action: string }) => row.action === 'Mapping approve')).toBeTruthy();
});

test('preserves layout and keyboard navigation across desktop, tablet and mobile', async ({ page }) => {
  const navigation = page.getByRole('navigation', { name: 'Primary navigation' });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  for (const viewport of [{ width: 1440, height: 1000 }, { width: 820, height: 1024 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(viewport);
    await page.getByRole('button', { name: 'Collapse navigation' }).click();
    await expect(page.getByRole('button', { name: 'Expand navigation' })).toHaveAttribute('aria-expanded', 'false');
    await page.getByRole('button', { name: 'Expand navigation' }).click();
    for (const name of ['Overview', 'Transactions', 'Trading Partners', 'Mapping Studio', 'Document Explorer',
      'Failed Transactions', 'AI Diagnostics', 'Analytics', 'Audit Logs', 'Settings']) {
      await navigation.getByRole('link', { name, exact: true }).click();
      await expect(navigation.getByRole('link', { name, exact: true })).toHaveAttribute('aria-current', 'page');
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), `${name} at ${viewport.width}px`).toBe(true);
    }
  }
  await page.reload();
  await page.getByRole('heading', { name: 'Settings' }).waitFor();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('link', { name: 'Skip to content' })).toBeFocused();
  expect(errors).toEqual([]);
});

test('filters analytics and audit, then enforces operator partner access', async ({ page }) => {
  const operatorPassword = process.env.SYNCFORGE_E2E_OPERATOR_PASSWORD;
  test.skip(!operatorPassword, 'Set SYNCFORGE_E2E_OPERATOR_PASSWORD for the scoped login check.');
  await page.getByRole('link', { name: 'Analytics', exact: true }).click();
  const range = page.waitForResponse(response => response.url().includes('/api/dashboard/summary?days=7') && response.ok());
  await page.getByRole('combobox', { name: 'Reporting period' }).selectOption('7');
  await range;
  await page.getByRole('link', { name: 'Audit Logs', exact: true }).click();
  const category = page.waitForResponse(response => response.url().includes('category=Mapping') && response.ok());
  await page.getByRole('combobox', { name: 'Category' }).selectOption('Mapping');
  expect((await (await category).json()).every((item: { category: string }) => item.category === 'Mapping')).toBe(true);

  const partners = await (await page.request.get('/api/partners')).json() as { id: string; code: string }[];
  const retail = partners.find(partner => partner.code === 'DEMO-RETAIL')!;
  await page.getByRole('button', { name: 'Sign out' }).click();
  await page.getByLabel('Username').fill('operator');
  await page.getByLabel('Password').fill(operatorPassword!);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await page.getByRole('link', { name: 'Trading Partners', exact: true }).click();
  await expect(page.getByText('DEMO-SUPPLY · Demo')).toBeVisible();
  await expect(page.getByText('DEMO-RETAIL · Demo')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Onboard partner' })).toHaveCount(0);
  expect((await page.request.get(`/api/partners/${retail.id}/guide`)).status()).toBe(404);
});

test('reviews typed offline suggestions for an unfamiliar supplier schema', async ({ page }) => {
  await page.getByRole('link', { name: 'Mapping Studio', exact: true }).click();
  const sample = readFileSync('../../samples/json/unfamiliar-purchase-order.json', 'utf8');
  await page.getByLabel('Sample content').fill(sample);
  await page.getByRole('button', { name: 'Inspect and suggest mappings' }).click();
  await expect(page.getByRole('heading', { name: 'Rule-based suggestions' })).toBeVisible();
  await expect(page.getByText('purchaseReference → orderId', { exact: true })).toBeVisible();
  await expect(page.getByText('Hosted OpenAI is not configured.', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Use suggestions' }).click();
  await page.getByRole('button', { name: 'Preview output' }).click();
  await expect(page.locator('pre')).toContainText('"orderDate": "2026-11-30"');
  await expect(page.locator('pre')).toContainText('"unitPrice": 9.15');
});

test('returns to sign-in after an authenticated request loses its session', async ({ page, context }) => {
  await context.clearCookies();
  await page.getByRole('link', { name: 'Settings', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Primary navigation' })).toHaveCount(0);
});
