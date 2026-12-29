import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { textPdf } from './fixtures';
import { menuAction } from './navigation';

async function uploadPacket(page: Page, request: APIRequestContext) {
  const id = `clarification-${randomUUID()}`;
  const headers = { 'X-paprika': '1' };
  const catalog = await (await request.get('/api/workflows')).json();
  const base = catalog.entries.find((entry: { kind: string; id: string; version: number }) =>
    entry.kind === 'workflow' && entry.id === catalog.defaultWorkflow.id && entry.version === catalog.defaultWorkflow.version);
  const created = await request.post('/api/workflows/catalog', { headers, data: {
    kind: 'workflow', id, name: id, description: 'Synthetic review',
    workflow: { ...base.workflow, mode: 'simulation', model: 'local-simulation-1',
      requiredIdentifierKinds: [], capabilities: { clarifications: true } },
  } });
  expect(created.ok(), await created.text()).toBe(true);
  const draft = await created.json();
  const published = await request.post(`/api/workflows/catalog/workflow/${id}/${draft.version}/publish`,
    { headers, data: { revision: draft.revision } });
  expect(published.ok(), await published.text()).toBe(true);

  await page.goto('/');
  await menuAction(page, 'classification-advanced');
  await page.getByTestId('workflow-select').selectOption(`${id}@${draft.version}`);
  const upload = page.waitForResponse(r => r.url().endsWith('/api/packets') && r.request().method() === 'POST');
  await page.getByTestId('upload-input').setInputFiles({ name: `${id}.pdf`, mimeType: 'application/pdf',
    buffer: textPdf(['Synthetic page for review']) });
  const packet = await (await upload).json();
  await expect(page.getByRole('region', { name: 'Packet clarification' })).toBeVisible();
  return `/api/packets/${packet.id}`;
}

test('linked hold and resolution drafts guard navigation and competing changes until cancelled or saved', async ({ page, request }) => {
  test.setTimeout(90_000);
  const url = await uploadPacket(page, request);
  const packet = await (await request.get(url)).json();
  await page.goto(`/?review=${packet.id}&revision=${packet.revision}`);
  const panel = page.getByRole('region', { name: 'Packet clarification' });
  const reference = page.getByPlaceholder('Add a reference').first();
  const cancel = panel.getByRole('button', { name: 'Cancel clarification draft' });
  const dialogs: string[] = [];
  page.on('dialog', async dialog => {
    dialogs.push(dialog.type());
    await dialog.dismiss();
  });
  for (const resolving of [false, true]) {
    await page.getByRole('button', { name: 'Claim', exact: true }).click();
    const release = page.getByRole('button', { name: 'Release', exact: true });
    await expect(release).toBeEnabled();
    if (!resolving) await panel.getByText('Request clarification').click();
    const input = panel.getByLabel(resolving ? 'Resolution' : 'Reason for hold');
    const submit = panel.getByRole('button', { name: resolving ? 'Resolve clarification' : 'Place on hold' });
    const note = resolving ? 'Checked the source.' : 'Check the page order.';
    await input.fill('   ');
    await expect(submit).toBeDisabled();
    await expect(reference).toBeEnabled();
    await input.fill(note);
    await expect(submit).toBeEnabled();
    await expect(reference).toBeDisabled();
    await expect(page.getByTestId('approve-review')).toBeDisabled();
    await expect(release).toBeDisabled();
    await expect(page.getByRole('button', { name: 'Renew lease' })).toBeEnabled();
    for (const action of [page.getByRole('button', { name: 'Refresh', exact: true }),
      page.getByRole('link', { name: 'Back to review queue' })]) {
      await action.click();
      await expect.poll(() => dialogs.length).toBe(1);
      expect(dialogs.shift()).toBe('beforeunload');
      await expect(input).toHaveValue(note);
    }
    await cancel.click();
    await expect(input).toHaveValue('');
    await expect(reference).toBeEnabled();
    await expect(release).toBeEnabled();
    await input.fill(note);
    await page.route(`**${url}/review`, route => route.fulfill({ status: 400, json: { error: 'Check the note.' } }), { times: 1 });
    await submit.click();
    await expect(page.getByTestId('error-message')).toContainText('Check the note.');
    await expect(input).toHaveValue(note);
    await expect(reference).toBeDisabled();
    await submit.click();
    const next = page.getByRole('link', { name: 'Open current review' });
    await next.click();
    await expect(panel).toContainText(note);
    expect(dialogs).toEqual([]);
  }
  await expect(panel).toContainText('Clarification resolved');
});

test('an explicit clarification holds the saved packet through correction and requires fresh approval', async ({ page, request }) => {
  test.setTimeout(90_000);
  const url = await uploadPacket(page, request);
  const panel = page.getByRole('region', { name: 'Packet clarification' });
  await panel.getByText('Request clarification').click();
  const hold = panel.getByRole('button', { name: 'Place on hold' });
  await expect(hold).toBeDisabled();
  await panel.getByLabel('Reason for hold').fill('Confirm the reference.');
  await hold.click();
  await expect(panel).toContainText('On hold');
  const approve = page.getByTestId('approve-review');
  await expect(approve).toBeDisabled();
  await expect(page.getByTestId('reprocess-packet')).toBeDisabled();
  await expect(page.getByTestId('reprocess-workflow')).toBeDisabled();
  await page.getByRole('textbox', { name: 'Business reference', exact: true }).fill('Example');
  await expect(panel.getByLabel('Resolution')).toBeDisabled();
  await page.getByTestId('save-review').click();
  await expect(panel.getByLabel('Resolution')).toBeEnabled();
  await expect(panel).toContainText('Confirm the reference.');
  expect((await request.get(`${url}/export`)).status()).toBe(409);
  await panel.getByLabel('Resolution').fill('Checked the original.');
  await panel.getByRole('button', { name: 'Resolve clarification' }).click();
  await expect(panel).toContainText('Clarification resolved');
  await expect(approve).toBeEnabled();
  await expect(page.getByTestId('reprocess-packet')).toBeEnabled();
  await expect(page.getByTestId('reprocess-workflow')).toBeEnabled();
  expect((await request.get(`${url}/export`)).status()).toBe(409);
  await approve.click();
  await expect.poll(async () => (await (await request.get(url)).json()).status).toBe('approved');
  expect((await request.get(`${url}/export`)).status()).toBe(200);
});
