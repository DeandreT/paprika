import { test, expect, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import type { Packet } from '../client/src/models';
import type { ReviewTask } from '../client/src/operations-panel';
import { textPdf } from './fixtures';

const headers = { 'X-paprika': '1' };
const unique = '000017', duplicate = '000023';
const proof = process.env.PAPRIKA_SHIPMENT_PROOF_DIR;
const admin = process.env.PAPRIKA_SHIPMENT_TEST_ADMIN;
test.use({ viewport: { width: 1440, height: 1000 }, deviceScaleFactor: 1, colorScheme: 'light', reducedMotion: 'reduce' });

async function json<T>(response: APIResponse): Promise<T> {
  expect(response.ok(), await response.text()).toBe(true);
  return response.json();
}

async function makePacket(request: APIRequestContext, requireVerified = true, workflowId = `shipment-${randomUUID()}`, pageText = '') {
  const dataset = await json<{ id: string; version: number; hash: string }>(await request.post('/api/references/datasets', {
    headers, data: { id: `data-${randomUUID()}`, name: 'Synthetic shipments', synthetic: true, entries: [
      { reference: unique, recordId: 'record-17', label: 'Synthetic shipment' },
      { reference: duplicate, recordId: 'record-23-a', label: 'Synthetic shipment' },
      { reference: duplicate, recordId: 'record-23-b', label: 'Synthetic shipment' },
    ] },
  }));
  const draft = await json<{ id: string; version: number; revision: number }>(await request.post('/api/workflows/catalog', { headers, data: {
    kind: 'workflow', id: workflowId, name: 'Synthetic shipment review', description: 'Local browser fixture',
    workflow: { release: { id: 'logistics', version: 1 }, mode: 'simulation', providerProfile: 'default', model: 'local-simulation-1',
      instructions: '', defaultSplit: { mode: 'separate', pageCount: 1, pattern: '' }, identifierKinds: ['order', 'shipment'], requiredIdentifierKinds: ['shipment'],
      capabilities: { reference: { mode: 'local', datasetId: dataset.id, datasetVersion: dataset.version, datasetHash: dataset.hash,
        requireVerified, autoVerify: true } } },
  } }));
  await json(await request.post(`/api/workflows/catalog/workflow/${draft.id}/${draft.version}/publish`, { headers, data: { revision: draft.revision } }));
  const queued = await json<Packet>(await request.post('/api/packets', { headers, multipart: {
    workflowId: draft.id, workflowVersion: String(draft.version), files: { name: `Synthetic POD ${randomUUID().slice(0, 8)}.pdf`,
      mimeType: 'application/pdf', buffer: textPdf([`PROOF OF DELIVERY\nDelivered and signed\nSYNTHETIC fixture${pageText ? '\n' + pageText : ''}`]) },
  } }));
  let packet = queued;
  await expect.poll(async () => {
    packet = await json<Packet>(await request.get(`/api/packets/${queued.id}`));
    return packet.status;
  }).toBe('review');
  return packet;
}

async function open(page: Page, packet: Packet) {
  await page.goto('/');
  await page.getByTestId('existing-packets').click();
  await page.getByRole('searchbox', { name: 'Search packets' }).fill(packet.name);
  await page.getByRole('navigation', { name: 'Existing packets' }).getByRole('button').filter({ hasText: packet.name }).click();
  await expect(page.getByTestId('guided-reference')).toBeVisible();
}

async function check(page: Page, reference: string) {
  await page.getByLabel('Shipment ID', { exact: true }).fill(reference);
  await page.getByTestId('check-shipment').click();
}

async function review(request: APIRequestContext, packet: Packet, reference: string) {
  return json<Packet>(await request.put(`/api/packets/${packet.id}/review`, { headers, data: {
    revision: packet.revision, documents: packet.documents.map(d => ({ ...d, businessReference: reference })), approve: false,
  } }));
}

test('Guided distinguishes a candidate, explicitly verifies a duplicate, and gates release on the approved revision', async ({ page, request }) => {
  const packet = await makePacket(request);
  await open(page, packet);
  const panel = page.getByTestId('shipment-check');
  await expect(panel).toContainText('Enter the Shipment ID');
  await expect(page.getByTestId('guided-confidence')).toContainText(/Proof of delivery · \d+% rule score/);
  await page.getByTestId('finish-classification-review').click();
  await expect(page.getByTestId('guided-approve')).toBeDisabled();
  await expect(page.getByRole('alert')).toContainText('Add a Shipment ID to one document');
  await page.getByRole('button', { name: 'Back to review' }).click();

  await check(page, unique);
  await expect(panel).toContainText('One matching record');
  await expect(panel).toContainText('Synthetic dataset');
  await expect(panel.getByText('Verified shipment:', { exact: false })).toHaveCount(0);
  await check(page, 'MISSING');
  await expect(panel).toContainText("MISSING wasn't found");
  await expect(panel.getByRole('button', { name: /^Verify record/ })).toHaveCount(0);
  await check(page, duplicate);
  await expect(panel).toContainText('Multiple records match');
  await expect(panel.getByRole('button', { name: /^Verify record/ })).toHaveCount(2);
  await panel.getByRole('button', { name: 'Verify record record-23-b' }).click();
  await expect(panel).toContainText('Verified shipment: record-23-b');
  await page.getByTestId('finish-classification-review').click();
  await page.getByTestId('guided-approve').click();
  await expect(page.getByTestId('guided-export')).toBeVisible();
  expect((await request.get(`/api/packets/${packet.id}/export`)).status()).toBe(200);

  await page.getByRole('button', { name: 'Back to review' }).click();
  await expect(panel).toContainText('Verified shipment: record-23-b');
  const approved = await json<Packet>(await request.get(`/api/packets/${packet.id}`));
  const refreshed = page.waitForResponse(r => r.url().includes(`/references/packets/${packet.id}/review?revision=${approved.revision}`));
  await page.getByTestId('check-shipment').click();
  expect(await (await refreshed).json()).toMatchObject({ allVerified: true, canRelease: true });
  await expect(panel).toContainText('Verified shipment: record-23-b');
  expect((await request.get(`/api/packets/${packet.id}/export`)).status()).toBe(200);
  await page.getByRole('button', { name: 'Clear verified shipment and save draft' }).click();
  await expect(panel).toContainText('previous verification does not apply');
  await expect(page.getByTestId('guided-reference')).toHaveValue('');
  await page.getByTestId('guided-reference').fill(unique);
  await page.getByTestId('finish-classification-review').click();
  await expect(page.getByRole('main')).toContainText('before export or delivery');
  await page.getByTestId('guided-approve').click();
  await expect(page.getByRole('heading', { name: 'Packet approved' })).toBeVisible();
  await expect(page.getByTestId('guided-export')).toHaveCount(0);
  expect((await request.get(`/api/packets/${packet.id}/export`)).status()).toBe(409);
  await page.getByRole('button', { name: 'Back to review' }).click();
  const revisionBeforeCheck = (await json<Packet>(await request.get(`/api/packets/${packet.id}`))).revision;
  await check(page, unique);
  await panel.getByRole('button', { name: 'Verify record record-17' }).click();
  await expect(panel).toContainText('Verified shipment: record-17');
  await page.getByRole('button', { name: 'Return to export' }).click();
  await expect(page.getByTestId('guided-export')).toBeVisible();
  expect(await json<Packet>(await request.get(`/api/packets/${packet.id}`))).toMatchObject({ status: 'approved', revision: revisionBeforeCheck });
  expect((await request.get(`/api/packets/${packet.id}/export`)).status()).toBe(200);

  // The server also rejects stale bindings without changing the packet revision.
  // Verify that Guided obeys that verdict even with retained verified history.
  await page.route(`**/api/references/packets/${packet.id}/review?*`, async route => {
    const response = await route.fetch(), verdict = await response.json();
    await route.fulfill({ response, json: { ...verdict, allVerified: false, canRelease: false, releaseBlocker: 'references',
      results: verdict.results.map((r: object) => ({ ...r, status: 'stale', matches: [], candidateReferences: [] })) } });
  });
  await page.getByRole('button', { name: 'Back to review' }).click();
  await page.getByRole('button', { name: 'Return to export' }).click();
  await expect(page.getByRole('main')).toContainText('Export and delivery require verified references');
  await expect(page.getByTestId('guided-export')).toHaveCount(0);
  await page.getByRole('button', { name: 'Back to review' }).click();
  await expect(panel).toContainText('This check no longer applies');
  await expect(panel.getByRole('button', { name: /^Verify record/ })).toHaveCount(0);
});

test('Guided shipment suggestions exclude order-only IDs and a rejected draft stays editable', async ({ page, request }) => {
  const packet = await makePacket(request, true, undefined, `Order: ${unique}\nShipment: ${duplicate}\nShipment: 000099`);
  await open(page, packet);
  const panel = page.getByTestId('shipment-check'), reference = page.getByTestId('guided-reference');
  await expect(reference).toHaveValue('');
  await expect(panel).toContainText('Multiple identifiers');
  await expect(panel.getByRole('button', { name: `Use ${unique}`, exact: true })).toHaveCount(0);
  await expect(page.locator('.reference-candidate', { hasText: unique })).toHaveCount(0);
  await expect(panel.getByRole('button', { name: `Use ${duplicate}`, exact: true })).toBeEnabled();
  const oversized = '9'.repeat(501);
  await check(page, oversized);
  await expect(page.getByRole('alert')).toContainText('Correct the draft');
  await expect(panel).toContainText('500 characters or fewer');
  await expect(reference).toBeEditable();
  await expect(reference).toHaveValue(oversized);
  await expect(page.getByRole('button', { name: 'Refresh packet' })).toHaveCount(0);
  expect((await json<Packet>(await request.get(`/api/packets/${packet.id}`))).revision).toBe(packet.revision);
  await check(page, duplicate);
  await expect(panel).toContainText('Multiple records match');
  await expect(page.getByRole('alert')).toHaveCount(0);
});

test('Guided rejects a stale selection and optional verification does not block approved downloads', async ({ page, request }) => {
  const packet = await makePacket(request, false);
  await open(page, packet);
  await page.getByTestId('guided-reference').fill(duplicate);
  const panel = page.getByTestId('shipment-check');
  await expect(panel).toContainText('Not checked yet');
  const lookup = `**/api/references/packets/${packet.id}/lookup`;
  await page.route(lookup, route => route.fulfill({ status: 503, json: { error: 'Lookup temporarily unavailable.' } }), { times: 1 });
  await page.getByTestId('check-shipment').click();
  await expect(page.getByRole('alert')).toContainText('Lookup temporarily unavailable');
  await page.getByRole('button', { name: 'Refresh packet' }).click();
  await expect(page.getByTestId('guided-reference')).toHaveValue(duplicate);
  await page.getByTestId('check-shipment').click();
  await expect(panel).toContainText('Multiple records match');
  const current = await json<Packet>(await request.get(`/api/packets/${packet.id}`));
  await review(request, current, unique);
  await panel.getByRole('button', { name: 'Verify record record-23-b' }).click();
  await expect(page.getByRole('alert')).toContainText('Verification was not confirmed');
  await expect(panel).not.toContainText('Verified shipment');
  await page.getByRole('button', { name: 'Refresh packet' }).click();
  await expect(page.getByTestId('guided-reference')).toHaveValue(unique);
  await page.getByTestId('finish-classification-review').click();
  await page.getByTestId('guided-approve').click();
  await expect(page.getByTestId('guided-export')).toBeVisible();
  expect((await request.get(`/api/packets/${packet.id}/export`)).status()).toBe(200);
});

test('a late verification read error for one packet does not block the next packet', async ({ page, request }) => {
  const first = await makePacket(request), next = await makePacket(request);
  let failedRead!: () => void;
  const release = new Promise<void>(resolve => { failedRead = resolve; });
  const path = `/api/references/packets/${first.id}/review`;
  await page.route(`**${path}?*`, async route => {
    await release;
    await route.fulfill({ status: 409, json: { error: 'Previous packet changed.' } });
  });
  const pending = page.waitForRequest(r => new URL(r.url()).pathname === path);
  await open(page, first);
  await pending;
  await page.getByRole('button', { name: 'Open another packet' }).click();
  await page.getByRole('searchbox', { name: 'Search packets' }).fill(next.name);
  await page.getByRole('navigation', { name: 'Existing packets' }).getByRole('button').filter({ hasText: next.name }).click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText(next.name);
  const finished = page.waitForResponse(r => new URL(r.url()).pathname === path);
  failedRead();
  await finished;
  await check(page, unique);
  await expect(page.getByTestId('shipment-check')).toContainText('One matching record');
  await expect(page.getByRole('alert')).toHaveCount(0);
});

test('shared Guided review claims the saved revision and reports an intervening owner', async ({ browser, playwright, baseURL }) => {
  test.setTimeout(110_000);
  test.skip(!admin, 'Requires isolated shared-mode synthetic administrator, reviewer and viewer identities.');
  const setup = await playwright.request.newContext({ baseURL });
  const reviewer = await browser.newContext({ baseURL });
  const viewer = await browser.newContext({ baseURL });
  const signIn = (request: APIRequestContext, token: string) => request.post('/api/operations-platform/session', {
    headers: { ...headers, Authorization: `Bearer ${token}` }, data: {},
  }).then(json);
  try {
    await Promise.all([signIn(setup, admin!), signIn(reviewer.request, process.env.PAPRIKA_SHIPMENT_TEST_REVIEWER!),
      signIn(viewer.request, process.env.PAPRIKA_SHIPMENT_TEST_VIEWER!)]);
    const packet = await makePacket(setup, true, 'guided-shared-shipments');
    const page = await reviewer.newPage(), readOnly = await viewer.newPage();
    await open(readOnly, packet);
    await expect(readOnly.getByTestId('shipment-check')).toContainText('View only');
    await expect(readOnly.getByTestId('guided-reference')).toBeDisabled();
    await open(page, packet);
    await check(page, duplicate);
    const panel = page.getByTestId('shipment-check');
    await panel.getByRole('button', { name: 'Verify record record-23-a' }).click();
    await expect(panel).toContainText('Verified shipment: record-23-a');
    const tasks = await json<ReviewTask[]>(await setup.get(`/api/operations-platform/tasks?packetId=${packet.id}`));
    expect(tasks.find(t => t.packetRevision === packet.revision)?.state).toBe('completed');
    expect(tasks.find(t => t.packetRevision === packet.revision + 1)).toMatchObject({ state: 'claimed', claimedBy: 'reviewer' });

    const owned = tasks.find(t => t.packetRevision === packet.revision + 1)!;
    const lease = await json<ReviewTask>(await reviewer.request.post(`/api/operations-platform/tasks/${owned.id}/renew`, {
      headers, data: { revision: owned.revision, leaseSeconds: 30 },
    }));
    const reviewPath = `**/api/packets/${packet.id}/review`;
    // Hold the real PUT after its own claim has been checked. The backend must
    // reject it before writing; only that specific rejection can be retried.
    await page.route(reviewPath, async route => {
      await expect.poll(() => Date.now(), { timeout: 40_000, intervals: [1000, 3000, 5000] })
        .toBeGreaterThan(Date.parse(lease.leaseUntil!));
      await route.continue();
    }, { times: 1 });
    const rejected = page.waitForResponse(r => r.request().method() === 'PUT' && r.url().endsWith(`/packets/${packet.id}/review`) && r.status() === 409);
    await check(page, unique);
    expect(await (await rejected).json()).toMatchObject({ error: 'Claim the current review task before changing this packet.' });
    await expect(panel).toContainText('One matching record');
    const saved = await json<Packet>(await setup.get(`/api/packets/${packet.id}`));
    expect(saved).toMatchObject({ revision: packet.revision + 2, documents: [{ businessReference: unique }] });

    // A second owner claims before a rejected PUT can reacquire the lease.
    // Keep the unsaved field, permit access refresh, and don't replay against them.
    let foreign!: ReviewTask;
    await page.route(reviewPath, async route => {
      const current = (await json<ReviewTask[]>(await setup.get(`/api/operations-platform/tasks?packetId=${packet.id}`)))
        .find(t => t.packetRevision === saved.revision)!;
      const released = await json<ReviewTask>(await reviewer.request.post(`/api/operations-platform/tasks/${current.id}/release`,
        { headers, data: { revision: current.revision } }));
      foreign = await json<ReviewTask>(await setup.post(`/api/operations-platform/tasks/${released.id}/claim`, { headers, data: { revision: released.revision } }));
      await route.continue();
    }, { times: 1 });
    await check(page, duplicate);
    await expect(page.getByRole('alert')).toContainText('Your unsaved edits are still here');
    await expect(page.getByTestId('guided-reference')).toHaveValue(duplicate);
    await expect(page.getByTestId('check-shipment')).toBeDisabled();
    expect((await json<Packet>(await setup.get(`/api/packets/${packet.id}`))).revision).toBe(saved.revision);
    await json(await setup.post(`/api/operations-platform/tasks/${foreign.id}/release`, { headers, data: { revision: foreign.revision } }));
    await page.getByRole('button', { name: 'Refresh review access' }).click();
    await expect(page.getByTestId('guided-reference')).toBeEditable();
    await expect(page.getByTestId('guided-reference')).toHaveValue(duplicate);

    // Between saving the next draft and opening its claim, a different user takes it.
    const nextRevision = packet.revision + 3;
    await page.route('**/api/operations-platform/tasks/open', async route => {
      if (route.request().postDataJSON().revision === nextRevision) {
        const task = await json<{ id: string; revision: number }>(await setup.post('/api/operations-platform/tasks/open',
          { headers, data: { packetId: packet.id, revision: nextRevision } }));
        await json(await setup.post(`/api/operations-platform/tasks/${task.id}/claim`, { headers, data: { revision: task.revision } }));
      }
      await route.continue();
    });
    await page.getByTestId('check-shipment').click();
    await expect(page.getByRole('alert')).toContainText('Claimed by admin');
    await page.getByRole('button', { name: 'Refresh review access' }).click();
    await expect(panel).toContainText('Claimed by admin');
    await expect(page.getByTestId('check-shipment')).toBeDisabled();
    const rows = await json<{ revision: number }[]>(await setup.get(`/api/references/packets/${packet.id}`));
    expect(rows.some(r => r.revision === nextRevision)).toBe(false);
  } finally {
    await Promise.all([setup.dispose(), reviewer.close(), viewer.close()]);
  }
});

test('matched Guided shipment screenshots', async ({ page, request }) => {
  test.skip(!proof, 'Optional matched before/after capture using the same database.');
  const baseline = process.env.PAPRIKA_SHIPMENT_PROOF_BASELINE === '1';
  await mkdir(proof!, { recursive: true });
  for (const [state, value] of [['candidate', unique], ['ambiguous', duplicate]]) {
    const manifest = join(proof!, `${state}.json`);
    let packet: Packet;
    if (baseline) {
      packet = await review(request, await makePacket(request), value);
      await json(await request.post(`/api/references/packets/${packet.id}/lookup`, { headers, data: {
        packetId: packet.id, revision: packet.revision, documentId: packet.documents[0].id,
      } }));
      await writeFile(manifest, JSON.stringify({ id: packet.id, revision: packet.revision, documentId: packet.documents[0].id }));
    } else {
      const saved = JSON.parse(await readFile(manifest, 'utf8'));
      packet = await json<Packet>(await request.get(`/api/packets/${saved.id}`));
      expect([packet.revision, packet.documents[0].id]).toEqual([saved.revision, saved.documentId]);
    }
    await open(page, packet);
    await expect(page.getByTestId('shipment-check')).toContainText(state === 'candidate'
      ? baseline ? 'Shipment found' : 'One matching record'
      : baseline ? 'More than one shipment' : 'Multiple records match');
    const canvas = page.locator('.large-preview canvas');
    await expect.poll(() => canvas.evaluate((c: HTMLCanvasElement) => {
      const pixels = c.getContext('2d')!.getImageData(0, 0, c.width, c.height).data;
      for (let i = 0; i < pixels.length; i += 4) if (pixels[i + 3] && pixels[i] < 100) return true;
      return false;
    })).toBe(true);
    await page.evaluate(async () => { await document.fonts.ready; window.scrollTo(0, 0); });
    await page.screenshot({ path: join(proof!, `${state}-${baseline ? 'before' : 'after'}.png`), animations: 'disabled' });
  }
});
