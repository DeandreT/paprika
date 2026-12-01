import { test, expect, type APIResponse } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { basename, join } from 'node:path';
import type { Packet } from '../client/src/models';
import { menuAction } from './navigation';

const headers = { 'X-paprika': '1' };

async function read<T>(response: APIResponse): Promise<T> {
  expect(response.ok(), await response.text()).toBe(true);
  return response.json();
}

test('regroup the mixed English packet and resolve its ambiguous shipment in review', async ({ page, request }, testInfo) => {
  const fixture = join(__dirname, 'fixtures', 'local-paperwork');
  const originals = testInfo.outputPath('originals');
  execFileSync(process.platform === 'win32' ? 'python' : 'python3', [join(fixture, 'generate.py'), originals]);
  const unique = randomUUID().slice(0, 8);
  const dataset = await read<{ id: string; version: number; hash: string }>(await request.post('/api/references/datasets', {
    headers,
    data: { id: `paperwork-review-${unique}`, name: 'Local paperwork shipments', synthetic: true, entries: [
      { reference: '000023', recordId: 'shipment-23-east', label: 'EAST GATE' },
      { reference: '000023', recordId: 'shipment-23-west', label: 'WEST GATE' },
    ] },
  }));
  const workflow = await read<{ id: string; version: number; revision: number }>(await request.post('/api/workflows/catalog', {
    headers,
    data: { kind: 'workflow', id: `paperwork-ui-${unique}`, name: 'Local paperwork browser review', description: '',
      workflow: { release: { id: 'logistics', version: 1 }, mode: 'simulation', providerProfile: 'default',
        model: 'local-simulation-1', instructions: '', defaultSplit: { mode: 'separate', pageCount: 1, pattern: '' },
        identifierKinds: ['order', 'shipment'], requiredIdentifierKinds: ['shipment'],
        capabilities: { reference: { mode: 'local', datasetId: dataset.id, datasetVersion: dataset.version,
          datasetHash: dataset.hash, requireVerified: true, autoVerify: false, identifierKinds: ['shipment'] } } },
    },
  }));
  await read(await request.post(`/api/workflows/catalog/workflow/${workflow.id}/${workflow.version}/publish`, {
    headers, data: { revision: workflow.revision },
  }));

  const multipart = new FormData();
  multipart.append('workflowId', workflow.id);
  multipart.append('workflowVersion', String(workflow.version));
  for (const file of ['mixed.pdf', '2/sample.pdf', '3/sample.pdf', 'receipt.png']) {
    multipart.append('files', new Blob([await readFile(join(originals, file))]), basename(file));
  }
  const queued = await read<Packet>(await request.post('/api/packets', { headers, multipart }));
  let prediction!: Packet;
  const path = `/api/packets/${queued.id}`;
  await expect.poll(async () => {
    prediction = await read<Packet>(await request.get(path));
    return prediction.status;
  }).toBe('review');
  expect(prediction.revision).toBe(1);
  expect(prediction.pages).toHaveLength(7);
  const mixed = prediction.pages.filter(p => p.origin?.source.attachmentOccurrence === 1);
  const bolFirst = mixed.find(p => p.pageNumber === 3)!;
  const bolSecond = mixed.find(p => p.pageNumber === 1)!;
  const destination = prediction.documents.find(d => d.pageIds.includes(bolFirst.id))!;
  expect(destination.pageIds).not.toContain(bolSecond.id);
  const receipt = prediction.pages.find(p => p.origin?.source.attachmentOccurrence === 4)!;
  expect(receipt.text).toBe('');

  await page.setViewportSize({ width: 1440, height: 1200 });
  await page.goto('/');
  await menuAction(page, 'classification-advanced');
  await page.getByRole('searchbox', { name: 'Search packets' }).fill(queued.name);
  await page.getByRole('button').filter({ hasText: queued.name }).click();
  const thumbnail = (id: string) => page.locator(`[data-page-id="${id}"]`);
  await thumbnail(bolSecond.id).click();
  await expect(page.getByTestId('page-origin')).toContainText('File 1: mixed.pdf · Source page 1');
  await page.getByRole('combobox', { name: 'Move page to document', exact: true }).selectOption(destination.id);
  await page.getByTestId('document-card').filter({ has: thumbnail(receipt.id) })
    .getByTestId('document-type').selectOption('receipt');
  await page.getByTestId('save-review').click();
  await expect(page.getByTestId('save-review')).toBeDisabled();
  const saved = await read<Packet>(await request.get(path));
  expect(saved.documents.find(d => d.id === destination.id)?.pageIds).toEqual([bolFirst.id, bolSecond.id]);
  expect(saved.documents.find(d => d.pageIds.includes(receipt.id))?.type).toBe('receipt');
  expect(saved.documents.flatMap(d => d.pageIds).sort()).toEqual(prediction.pages.map(p => p.id).sort());

  await thumbnail(bolFirst.id).click();
  await menuAction(page, 'classification-guided');
  await page.getByTestId('guided-reference').fill('000023');
  await page.getByTestId('check-shipment').click();
  const panel = page.getByTestId('shipment-check');
  await expect(panel).toContainText('Multiple records match');
  expect((await request.get(`${path}/export`)).status()).toBe(409);
  await panel.getByRole('button', { name: 'Verify record shipment-23-east' }).click();
  await expect(panel).toContainText('Verified shipment: shipment-23-east');
  expect((await request.get(`${path}/export`)).status()).toBe(409);
});
