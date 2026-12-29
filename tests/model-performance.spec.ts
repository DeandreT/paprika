import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { menuAction } from './navigation';
import { textPdf } from './fixtures';

const headers = { 'X-paprika': '1' };
async function json(response: APIResponse) {
  expect(response.ok(), await response.text()).toBe(true);
  return response.json();
}
async function dashboard(page: Page) {
  await page.goto('/');
  await menuAction(page, 'classification-advanced');
  await menuAction(page, 'platform-toggle');
  await page.getByRole('button', { name: 'Quality and training', exact: true }).click();
  await page.locator('app-quality-panel').getByText('Quality, independent QA and trained text models', { exact: true }).click();
  const panel = page.locator('app-model-performance');
  await panel.getByText('Model performance', { exact: true }).click();
  return panel;
}

test('compares frozen held-out samples separately from an offline human type correction', async ({ request, page }) => {
  test.setTimeout(90_000);
  const suffix = randomUUID().replaceAll('-', '');
  const dataset = await json(await request.post('/api/training/datasets', { headers, data: { name: `Artificial labels ${suffix}` } }));
  const api = `/api/training/datasets/${dataset.id}`;
  const examples = Array.from({ length: 10 }, (_, n) => [
    { id: `bill-${n}`, text: `invoice payment due artificialbill${n}`, label: 'invoice', synthetic: true },
    { id: `note-${n}`, text: `general greeting message artificialnote${n}`, label: 'unknown', synthetic: true },
    { id: `signed-${n}`, text: `delivery signed received artificialsigned${n}`, label: 'pod', synthetic: true },
  ]).flat();
  await json(await request.post(`${api}/examples`, { headers, data: { examples } }));
  const first = await json(await request.post(`${api}/models`, { headers, data: { name: 'Artificial first', threshold: .95 } }));
  await json(await request.post(`${api}/examples`, { headers, data: { examples: [{ ...examples[0], id: 'duplicate' }] } }));
  const second = await json(await request.post(`${api}/models`, { headers, data: { name: 'Artificial second', threshold: 1 } }));
  const catalog = await json(await request.get('/api/workflows'));
  const baseline = catalog.entries.find((e: any) => e.kind === 'workflow' && e.id === 'general-logistics' && e.version === 1);
  const draft = await json(await request.post('/api/workflows/catalog', { headers, data: {
    kind: 'workflow', id: `performance-${suffix}`, name: `Artificial performance ${suffix}`, description: 'Offline synthetic fixture',
    workflow: { ...baseline.workflow, mode: 'simulation', model: 'local-simulation-1',
      defaultSplit: { mode: 'separate', pageCount: 1, pattern: '' }, capabilities: { training: { id: first.id } } },
  } }));
  await json(await request.post(`/api/workflows/catalog/workflow/${draft.id}/${draft.version}/publish`, { headers, data: { revision: draft.revision } }));
  const queued = await json(await request.post('/api/packets', { headers, multipart: {
    files: { name: `ARTIFICIAL-${suffix}.pdf`, mimeType: 'application/pdf', buffer: textPdf(['invoice payment due']) },
    workflowId: draft.id, workflowVersion: String(draft.version),
  } }));
  const packetUrl = `/api/packets/${queued.id}`;
  await expect.poll(async () => (await json(await request.get(packetUrl))).status).toBe('review');
  const packet = await json(await request.get(packetUrl));
  expect(packet.documents[0].type).toBe('invoice');
  await json(await request.put(`${packetUrl}/review`, { headers, data: {
    revision: packet.revision, documents: [{ ...packet.documents[0], type: 'pod' }], approve: false,
  } }));

  const calls: string[] = [];
  page.on('request', r => { if (r.url().endsWith('/performance')) calls.push(r.url()); });
  const panel = await dashboard(page);
  const primary = panel.getByRole('combobox', { name: 'Model version' });
  await expect(primary).toBeVisible();
  expect(calls).toHaveLength(0);
  await primary.selectOption(first.id);
  await expect(panel).toContainText('Eligible held-out pages: 66.7% (4/6)');
  await expect(panel).toContainText('Type corrections / human-reviewed pages: 100% (1/1)');
  await expect(panel).toContainText('Automation disabled: 1');
  await expect(panel).toContainText('Small sample');
  const matrix = panel.getByRole('table', { name: /Confusion matrix/ });
  await expect(matrix.getByRole('row', { name: 'unknown 0 0 2' })).toBeVisible();
  const byType = panel.getByRole('table', { name: 'All held-out pages by type' });
  await expect(byType).toContainText('Precision');
  await expect(byType.getByRole('row', { name: 'invoice 100% (2/2) 100% (2/2)' })).toBeVisible();
  await panel.getByRole('combobox', { name: 'Compare with' }).selectOption(second.id);
  await expect(panel.getByRole('article')).toHaveCount(2);
  await expect(panel).toContainText('Different or unverified cohorts');
  await expect(panel).toContainText('Different thresholds');
  const comparison = panel.getByRole('article').last();
  await expect(comparison).toContainText('Eligible held-out pages: 0% (0/6)');
  await expect(comparison).toContainText('Eligible sample accuracy: Unavailable (0 evaluated)');
  await expect(comparison).toContainText('Type corrections / human-reviewed pages: Unavailable');
  await expect(panel).not.toContainText('artificialbill');
  await expect(panel).not.toContainText(queued.id);
});

test('historical reports do not invent coverage and a lost admin session clears the panel', async ({ page }) => {
  const evaluation = { status: 'held-out', examples: 4, correct: 3, accuracy: .75, errorUpperBound: .8, threshold: .95 };
  const artifact = { trainingExamples: 16, labels: ['invoice', 'unknown'], synthetic: true, evaluation };
  const model = { id: 'historical', hash: 'a'.repeat(64), name: 'Historical fixture', approved: false, artifact };
  await page.route('**/api/training/models', route => route.fulfill({ json: [model] }));
  const url = '**/api/training/models/historical/performance';
  await page.route(url, route => route.fulfill({ json: {
    id: model.id, hash: model.hash, createdAt: '2025-01-01T00:00:00Z', ...artifact, heldOut: null, needsReevaluation: true,
    outcomes: { sampleLimit: 50, truncated: false, attributedRuns: 0, syntheticRuns: 0, unverifiedRuns: 0, manualOnly: 0,
      automationEnabled: 0, automaticRoutes: 0, missingRoutes: 0, reviewedPages: 0, correctedPages: 0, incompleteReviews: 0 },
  } }));
  const panel = await dashboard(page);
  await panel.getByRole('combobox', { name: 'Model version' }).selectOption(model.id);
  await expect(panel).toContainText('Historical sample accuracy: 75% (3/4)');
  await expect(panel).toContainText('Legacy evaluation may count unknown predictions');
  await expect(panel).toContainText('type breakdown unavailable');
  await expect(panel.getByRole('table')).toHaveCount(0);
  await page.route(url, route => route.fulfill({ json: { id: model.id, hash: 'unrelated' } }), { times: 1 });
  await panel.getByRole('button', { name: 'Refresh results' }).click();
  await expect(panel.getByRole('alert')).toContainText('Model versions changed');
  await expect(panel.getByRole('article')).toHaveCount(0);
  await page.route(url, route => route.fulfill({ status: 403, json: { error: 'Forbidden' } }));
  await panel.getByRole('button', { name: 'Refresh results' }).click();
  await expect(panel).toHaveCount(0);
  await expect(page.locator('app-quality-panel')).not.toContainText(model.name);
  await expect(page.locator('app-quality-panel')).toContainText('Administrator access is required');
});
