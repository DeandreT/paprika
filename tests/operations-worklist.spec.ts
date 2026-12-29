import { expect, test } from '@playwright/test';
import { menuAction } from './navigation';
import { randomUUID } from 'node:crypto';
import { textPdf } from './fixtures';

test('Simulation team queue pages, filters, claims and opens the exact review revision', async ({ page, request }) => {
  const base = '/api/operations-platform';
  const headers = { 'X-paprika': '1' };
  expect((await (await request.get(`${base}/session`)).json()).mode).toBe('local');
  const catalog = await (await request.get('/api/workflows')).json();
  const baseline = catalog.entries.find((e: { kind: string; id: string; version: number }) =>
    e.kind === 'workflow' && e.id === 'general-logistics' && e.version === 1);
  const workflowId = `queue-${randomUUID()}`;
  const created = await request.post('/api/workflows/catalog', { headers, data: {
    kind: 'workflow', id: workflowId, name: workflowId, description: 'Synthetic queue',
    workflow: { ...baseline.workflow, mode: 'simulation', model: 'local-simulation-1',
      requiredIdentifierKinds: [], capabilities: { clarifications: true } },
  } });
  expect(created.ok()).toBeTruthy();
  const draft = await created.json();
  const published = await request.post(`/api/workflows/catalog/workflow/${workflowId}/${draft.version}/publish`,
    { headers, data: { revision: draft.revision } });
  expect(published.ok()).toBeTruthy();
  const ids: string[] = [];
  for (let i = 0; i < 6; i++) {
    const response = await request.post('/api/packets', { headers, multipart: {
      workflowId, workflowVersion: String(draft.version),
      files: { name: `synthetic-review-${i}.pdf`, mimeType: 'application/pdf', buffer: textPdf([`Synthetic invoice ${i}`]) },
    } });
    expect(response.ok()).toBeTruthy();
    ids.push((await response.json()).id);
  }
  for (const id of ids) {
    await expect.poll(async () => (await (await request.get(`/api/packets/${id}`)).json()).status,
      { timeout: 30000 }).toBe('review');
  }
  const id = ids[0];
  const prior = await (await request.get(`/api/packets/${id}`)).json();
  const previous = await request.get(`${base}/tasks?packetId=${id}`);
  expect(previous.ok()).toBeTruthy();
  const held = await request.put(`/api/packets/${id}/review`, { headers, data: {
    revision: prior.revision, documents: prior.documents, approve: false,
    clarification: { action: 'hold', reason: 'Check the synthetic invoice number.' },
  } });
  expect(held.ok()).toBeTruthy();
  const packet = await (await request.get(`/api/packets/${id}`)).json();
  const [task] = await (await request.get(`${base}/tasks?packetId=${id}`)).json();
  const scheduled = await request.put(`${base}/tasks/${task.id}/schedule`, {
    headers, data: { revision: task.revision, priority: 100, dueAt: '2001-01-01T00:00:00Z' },
  });
  expect(scheduled.ok()).toBeTruthy();
  const reads: string[] = [];
  page.on('request', req => {
    const url = new URL(req.url());
    if (req.method() === 'GET') reads.push(url.pathname);
  });
  await page.goto('/');
  await menuAction(page, 'classification-advanced');
  await menuAction(page, 'platform-toggle');
  await page.getByRole('button', { name: 'Team access and tasks', exact: true }).click();
  const panel = page.getByRole('region', { name: 'Shared review operations' });
  const card = panel.locator('article').filter({ hasText: id });
  await expect(card).toContainText('Overdue');
  const target = `/?review=${id}&revision=${packet.revision}`;
  await expect(card.getByRole('link')).toHaveAttribute('href', target);
  const button = (name: string) => panel.getByRole('button', { name, exact: true });
  await panel.getByLabel('Tasks per page').selectOption({ label: '5' });
  await expect(panel.locator('article')).toHaveCount(5);
  await button('Next page').click();
  await expect(panel.getByText(/^Page 2 ·/)).toBeVisible();
  await expect(card).toHaveCount(0);
  await button('Previous page').click();
  await expect(card).toBeVisible();
  await panel.getByLabel('Sort by').selectOption('deadline');
  await panel.getByLabel('Workflow').selectOption(packet.workflow.id);
  await panel.getByLabel('Document type').selectOption(packet.documents[0].type);
  await panel.getByRole('button', { name: /^History/ }).click();
  await expect(card.getByRole('link')).toHaveAttribute('href', `/?review=${id}&revision=${prior.revision}`);
  await panel.getByRole('button', { name: /^Awaiting clarification/ }).click();
  await expect(card.getByRole('link')).toHaveAttribute('href', target);
  await expect(panel.getByText('Page 1 · 1 matching tasks')).toBeVisible();
  await panel.getByRole('button', { name: /^Available/ }).click();
  await card.getByRole('button', { name: 'Claim', exact: true }).click();
  await expect(card).toHaveCount(0);
  await panel.getByRole('button', { name: /^Mine/ }).click();
  await expect(card).toContainText('Claimed by local');
  await panel.getByLabel('Owner').selectOption('local');
  await button('Refresh').click();
  await expect(panel.getByLabel('Owner')).toHaveValue('local');
  await card.getByRole('button', { name: 'Release', exact: true }).click();
  await expect(card).toHaveCount(0);
  await button('Reset filters').click();
  await panel.getByRole('button', { name: /^Overdue/ }).click();
  await expect(card).toBeVisible();
  expect(reads).not.toContain(`${base}/retention`);
  expect(reads).not.toContain(`${base}/stats`);
  expect(reads).not.toContain(`${base}/tasks`);
  await page.setViewportSize({ width: 390, height: 844 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await card.getByRole('link').click();
  await expect(page.getByRole('heading', { name: 'Linked review' })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Shared review operations' })).toContainText(`Packet ${id} · revision ${packet.revision}`);
  await expect.poll(() => reads.includes(`${base}/tasks`)).toBe(true);
});
