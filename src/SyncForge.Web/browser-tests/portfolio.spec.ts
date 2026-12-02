import { expect, test } from '@playwright/test';
import { readFile } from 'node:fs/promises';

const headings: Record<string, string> = {
  '': 'Operations overview', transactions: 'Transactions', partners: 'Trading partners', mappings: 'Mapping Studio',
  documents: 'Document Explorer', failed: 'Failed Transactions', diagnostics: 'Diagnostics',
  analytics: 'Analytics', audit: 'Audit Logs', settings: 'Settings',
};

test('landing, all workspace sections, deep links, refresh and mobile stay on the static origin', async ({ page, baseURL }) => {
  const invalidRequests: string[] = [], errors: string[] = [];
  const root = new URL(baseURL!);
  page.on('request', request => {
    const url = new URL(request.url());
    if (url.origin !== root.origin || !url.pathname.startsWith(root.pathname)) invalidRequests.push(request.url());
  });
  page.on('response', response => { if (response.status() >= 400) invalidRequests.push(response.url()); });
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', entry => { if (entry.type() === 'error') errors.push(entry.text() + ' ' + entry.location().url); });
  await page.goto('./');
  await expect(page.getByRole('heading', { name: 'From partner files to actionable records.' })).toBeVisible();
  await page.getByRole('button', { name: 'Transform' }).click();
  await expect(page.getByText('Apply reviewed mappings', { exact: false })).toBeVisible();
  await expect(page.getByRole('link', { name: 'GitHub source' })).toHaveAttribute('href', 'https://github.com/AnujVakil/syncforge-ai');
  await page.getByRole('link', { name: 'Explore Interactive Demo' }).click();
  await expect(page.getByRole('heading', { name: 'Operations overview', exact: true })).toBeVisible();
  await expect(page.getByRole('complementary', { name: 'Browser demo notice' })).toContainText('confidential business information');
  for (const [path, title] of Object.entries(headings)) {
    await page.goto('demo/#/' + path);
    await expect(page.getByRole('heading', { name: title, exact: true })).toBeVisible();
  }
  await page.reload();
  await expect(page.getByRole('button', { name: 'Reset demo data' })).toBeVisible();
  const skip = page.getByRole('link', { name: 'Skip to content' });
  await skip.focus();
  await skip.press('Enter');
  await expect(page.getByRole('main')).toBeFocused();
  await expect(page).toHaveURL(/#\/settings$/);
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('./');
  await expect(page.getByRole('link', { name: 'Explore Interactive Demo' })).toBeVisible();
  await page.getByRole('link', { name: 'Explore Interactive Demo' }).click();
  await expect(page.getByRole('heading', { name: 'Operations overview', exact: true })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
  expect(errors).toEqual([]);
  expect(invalidRequests).toEqual([]);
});

test('processes, diagnoses, downloads, persists, and resets synthetic records', async ({ page }) => {
  await page.goto('demo/#/documents');
  await page.getByRole('button', { name: 'Upload document' }).click();
  await page.getByLabel('Synthetic sample').selectOption('csv');
  await page.getByRole('button', { name: 'Submit document' }).click();
  await expect(page.getByRole('heading', { name: 'SHIP-DEMO-100' })).toBeVisible();
  await page.getByRole('button', { name: 'canonical', exact: true }).click();
  await expect(page.getByText('PEN-BLUE', { exact: false }).first()).toBeVisible();
  const downloadPromise = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Download', exact: true }).click();
  const download = await downloadPromise;
  expect(download.suggestedFilename()).toBe('syncforge-canonical.json');
  expect(JSON.parse(await readFile((await download.path())!, 'utf8')).items).toHaveLength(2);
  await page.goto('demo/#/diagnostics');
  await page.getByRole('link', { name: 'sample-bad-x' }).click();
  await page.getByRole('button', { name: 'Request diagnosis' }).click();
  await expect(page.getByText('Rule-based ·', { exact: false }).last()).toBeVisible();
  page.once('dialog', dialog => dialog.accept());
  await page.getByRole('button', { name: 'Replay', exact: true }).click();
  await expect(page.getByText('Attempt 2 · ValidationFailed')).toBeVisible();
  await page.goto('demo/#/');
  await expect(page.locator('.metric').filter({ hasText: 'Total transactions' })).toContainText('9');
  await page.reload();
  await expect(page.locator('.metric').filter({ hasText: 'Total transactions' })).toContainText('9');
  await page.goto('demo/#/settings');
  page.once('dialog', dialog => dialog.accept());
  await Promise.all([
    page.waitForEvent('load'),
    page.getByRole('button', { name: 'Reset demo data' }).click(),
  ]);
  await expect(page.getByRole('heading', { name: 'Settings', exact: true })).toBeVisible();
  await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('link', { name: 'Overview', exact: true }).click();
  await expect(page.locator('.metric').filter({ hasText: 'Total transactions' })).toContainText('8');
});

test('a reviewed draft transforms a new partner document on replay', async ({ page }) => {
  await page.goto('demo/#/partners');
  await page.getByRole('button', { name: 'Onboard partner' }).click();
  await page.getByLabel('Company name').fill('Synthetic Paper');
  await page.getByLabel('Partner code').fill('DEMO-PAPER');
  await page.getByRole('button', { name: 'Continue' }).click();
  await page.getByLabel('Input format').selectOption('Json');
  await page.getByRole('button', { name: 'Continue' }).click();
  await page.getByRole('button', { name: 'Save and continue' }).click();
  await expect(page.getByRole('heading', { name: 'Configure Synthetic Paper' })).toBeVisible();
  const content = JSON.stringify({ purchaseReference: 'PO-PAPER-42', createdOn: '20260310', products: [{ sku: 'A4', qty: 2, priceEach: 4 }] });
  await page.getByLabel('Sample file').setInputFiles({ name: 'order.json', mimeType: 'application/json', buffer: Buffer.from(content) });
  await page.getByRole('button', { name: 'Continue' }).click();
  await page.getByRole('button', { name: 'Continue' }).click();
  await page.getByRole('button', { name: 'Continue' }).click();
  await page.getByRole('button', { name: 'Run sample integration' }).click();
  const awaiting = page.getByRole('link', { name: 'Awaiting Mapping Approval' });
  await expect(awaiting).toBeVisible();
  const transaction = await awaiting.evaluate(link => (link as HTMLAnchorElement).href);
  await page.goto('demo/#/mappings');
  await page.getByRole('combobox', { name: 'Partner', exact: true }).selectOption({ label: 'Synthetic Paper' });
  await page.getByLabel('Sample content').fill(content);
  await page.getByRole('button', { name: 'Inspect and suggest mappings' }).click();
  await page.getByRole('button', { name: 'Use suggestions' }).click();
  await page.getByRole('button', { name: 'Preview output' }).click();
  await expect(page.locator('pre')).toContainText('PO-PAPER-42');
  await page.getByRole('button', { name: 'Save draft' }).click();
  await page.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(page.getByRole('status')).toContainText('Mapping approved.');
  await page.goto(transaction);
  page.once('dialog', dialog => dialog.accept());
  await page.getByRole('button', { name: 'Replay', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'PO-PAPER-42' })).toBeVisible();
  await expect(page.getByText('Attempt 2 · Processed')).toBeVisible();
});
