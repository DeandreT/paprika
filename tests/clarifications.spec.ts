import { expect, test } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { textPdf } from './fixtures';
import { menuAction } from './navigation';

test('an explicit clarification holds the saved packet through correction and requires fresh approval', async ({ page, request }) => {
  test.setTimeout(90_000);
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
  const url = `/api/packets/${packet.id}`;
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
