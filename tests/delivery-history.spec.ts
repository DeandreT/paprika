import { expect, test } from '@playwright/test';
import { isAbsolute } from 'node:path';
import { menuAction } from './navigation';

test('an approved sample gets one folder ACK and a separate immutable business receipt', async ({ page, request }) => {
  test.skip(process.env.PAPRIKA_TEST_FOLDER_INBOX === undefined, 'Delivery requires the isolated folder fixtures. See docs/development.md#isolated-operator-scenarios.');
  expect(isAbsolute(process.env.PAPRIKA_TEST_FOLDER_INBOX ?? ''), 'Run with the isolated folder fixtures').toBe(true);
  const configured = await request.get('/api/connectors/');
  expect(await configured.json()).toContainEqual(expect.objectContaining({ id: 'sample-outbox', kind: 'folderExport' }));
  await page.goto('/');
  await menuAction(page, 'classification-advanced');
  await page.getByTestId('demo-button').first().click();
  await expect(page.getByTestId('document-card').first()).toBeVisible();
  const approval = page.waitForResponse(r => r.request().method() === 'PUT' && r.url().endsWith('/review'));
  await page.getByTestId('approve-review').click();
  const packet = await (await approval).json();
  expect(packet.status).toBe('approved');
  await menuAction(page, 'platform-toggle');
  await page.getByRole('button', { name: 'References and connections' }).click();
  await page.getByText('Configured connectors', { exact: true }).click();
  const destination = page.locator('app-reference-panel details article').filter({ hasText: 'sample-outbox' });
  const queue = page.waitForResponse(r => r.url().endsWith(`/sample-outbox/packets/${packet.id}/deliveries`));
  const reopened = page.waitForResponse(r => r.url().endsWith(`/api/packets/${packet.id}`));
  await destination.getByRole('button', { name: 'Queue real delivery of current approved revision' }).click();
  const job = await (await queue).json();
  expect(job).toMatchObject({ packetId: packet.id, revision: packet.revision, connectorId: 'sample-outbox' });
  expect((await reopened).ok()).toBeTruthy();
  const url = `/api/connectors/deliveries/${job.id}`;
  await expect.poll(async () => (await (await request.get(`${url}/history`)).json()).delivery.status,
    { timeout: 15000 }).toBe('delivered');
  const ledger = page.getByRole('region', { name: 'Actual delivery ledger' });
  const row = ledger.locator('article').filter({ hasText: job.id });
  await expect(row).toBeVisible();
  await row.getByRole('button', { name: 'View delivery history' }).click();
  await expect(row).toContainText('Transport ACK: yes · Business receipt: pending');
  await expect(row.getByRole('listitem')).toHaveCount(2);
  await expect(row).toContainText('Transport acknowledged');
  await expect(row.getByRole('button', { name: /Retry same/ })).toHaveCount(0);
  await row.getByLabel('Business receipt ID').fill('sample-accepted');
  await row.getByLabel('Business result').selectOption('accepted');
  // Hold the real POST before it reaches the service. The parent can refresh independently.
  let releaseReceipt!: () => void;
  const held = new Promise<void>(resolve => { releaseReceipt = resolve; });
  await page.route(`**${url}/receipt`, async route => {
    await held;
    await route.continue();
  }, { times: 1 });
  const pending = page.waitForRequest(r => r.method() === 'POST' && r.url().endsWith(`${url}/receipt`));
  const receipt = page.waitForResponse(r => r.url().endsWith(`${url}/receipt`));
  const packetPath = `/api/packets/${packet.id}`;
  const submit = row.getByRole('button', { name: 'Record business receipt' });
  try {
    await submit.click();
    await pending;
    const parentRead = page.waitForResponse(r => r.url().includes(`/references/packets/${packet.id}/review?`));
    await page.locator('app-reference-panel').getByRole('button', { name: 'Refresh', exact: true }).click();
    expect((await parentRead).ok()).toBeTruthy();
    await expect(ledger).toHaveAttribute('aria-busy', 'true');
    await expect(row.getByLabel('Business receipt ID')).toHaveValue('sample-accepted');
    await expect(row.getByLabel('Business receipt ID')).toBeDisabled();
    await expect(submit).toBeDisabled();

    // Opening another packet tears down the panel. Come back before the POST settles.
    const other = page.waitForResponse(r => r.url().endsWith('/api/packets/demo'));
    const otherLedger = page.waitForResponse(r => r.url().includes('/api/connectors/deliveries?packetId=')
      && !r.url().endsWith(`packetId=${packet.id}`));
    await page.getByTestId('demo-button').first().click();
    const second = await (await other).json();
    expect(second.id).not.toBe(packet.id);
    expect((await otherLedger).url()).toContain(`packetId=${second.id}`);
    await expect(ledger).toContainText('No actual connector deliveries.');
    await expect(row).toHaveCount(0);

    const returned = page.waitForResponse(r => r.url().endsWith(packetPath));
    const panelReady = page.waitForResponse(r => r.url().includes(`/references/packets/${packet.id}/review?`));
    await page.locator('.packet-item').filter({ hasText: packet.name }).filter({ hasText: 'approved' }).first().click();
    expect((await returned).ok()).toBeTruthy();
    expect((await panelReady).ok()).toBeTruthy();
    await expect(ledger).toHaveAttribute('aria-busy', 'true');
    await expect(ledger.getByRole('button', { name: 'Refresh deliveries' })).toBeDisabled();
    await expect(ledger.getByRole('button', { name: 'Record business receipt' })).toHaveCount(0);
    await expect(ledger.getByLabel('Business receipt ID')).toHaveCount(0);
  } catch (error) {
    releaseReceipt();
    throw error;
  }
  const afterReceipt = page.waitForResponse(r => r.url().endsWith(packetPath));
  releaseReceipt();
  expect((await receipt).ok()).toBeTruthy();
  await expect(row).toContainText('Business receipt: accepted · sample-accepted');
  await expect(row.getByLabel('Business receipt ID')).toHaveCount(0);
  expect((await afterReceipt).ok()).toBeTruthy();
  const headers = { 'X-paprika': '1' };
  const data = { businessStatus: 'accepted', receiptId: 'sample-accepted' };
  expect((await request.post(`${url}/receipt`, { headers, data })).ok()).toBeTruthy();
  expect((await request.post(`${url}/receipt`, { headers, data: { ...data, businessStatus: 'rejected' } })).status()).toBe(409);
  const history = await (await request.get(`${url}/history?limit=2`)).json();
  expect(history.delivery).toMatchObject({ attempts: 1, idempotencyKey: job.idempotencyKey, businessStatus: 'accepted' });
  expect(history.events).toMatchObject([{ kind: 'receipt', sequence: 3 }, { kind: 'transportAck', sequence: 2 }]);
  const tail = await (await request.get(`${url}/history?before=${history.nextBefore}`)).json();
  expect(tail.events).toMatchObject([{ kind: 'queued', sequence: 1 }]);

  // Let an old ledger snapshot arrive after selecting a different packet.
  await expect(row).toContainText('Business receipt: accepted · sample-accepted');
  const previousList = `/api/connectors/deliveries?packetId=${packet.id}`;
  let releaseList!: () => void;
  const holdList = new Promise<void>(resolve => { releaseList = resolve; });
  await page.route(r => r.href.endsWith(previousList), async route => {
    const response = await route.fetch();
    await holdList;
    await route.fulfill({ response });
  }, { times: 1 });
  const oldRead = page.waitForRequest(r => r.url().endsWith(previousList));
  const oldResponse = page.waitForResponse(r => r.url().endsWith(previousList));
  try {
    await ledger.getByRole('button', { name: 'Refresh deliveries' }).click();
    await oldRead;
    const created = page.waitForResponse(r => r.url().endsWith('/api/packets/demo'));
    const newList = page.waitForResponse(r => r.url().includes('/api/connectors/deliveries?packetId=') && !r.url().endsWith(previousList));
    await page.getByTestId('demo-button').first().click();
    const nextPacket = await (await created).json();
    expect(nextPacket.id).not.toBe(packet.id);
    expect((await newList).url()).toContain(`packetId=${nextPacket.id}`);
    await expect(ledger).toContainText('No actual connector deliveries.');
  } finally {
    releaseList();
  }
  expect(await (await oldResponse).json()).toContainEqual(expect.objectContaining({ id: job.id }));
  await expect(ledger).toContainText('No actual connector deliveries.');
  await expect(row).toHaveCount(0);
});
