import { expect, test, type APIRequestContext } from '@playwright/test';

const operations = '/api/operations-platform';
const headers = { 'X-paprika': '1' };
const link = (id: string, revision: number) => `/?review=${id}&revision=${revision}`;

async function sample(request: APIRequestContext) {
  const session = await (await request.get(`${operations}/session`)).json();
  test.skip(session.mode !== 'local', 'Uses the local synthetic packet and operations queue.');
  const created = await request.post('/api/packets/demo', { headers });
  expect(created.ok()).toBeTruthy();
  const { id } = await created.json();
  const packet = async () => (await request.get(`/api/packets/${id}`)).json();
  await expect.poll(async () => (await packet()).status).toBe('review');
  return packet();
}

test('queue link survives reload, split and merge close only the saved revision, then approval clears the queue', async ({ page, request }) => {
  const packet = await sample(request);
  const url = link(packet.id, packet.revision);
  const tasks = async () => (await request.get(`${operations}/tasks?packetId=${packet.id}`)).json();
  const queue = page.getByRole('region', { name: 'Shared review operations' });
  const entry = (revision: number) => queue.getByRole('link', {
    name: `View review for packet ${packet.id}, revision ${revision}`, exact: true,
  });
  const checkQueue = async (view: 'Active' | 'History', revisions: number[], absent = false) => {
    const selected = queue.getByRole('button', { name: new RegExp(`^${view}\\b`), pressed: true });
    await expect(selected).toBeEnabled();
    const status = queue.getByRole('status').filter({ hasText: /^Page / });
    await expect(status).toHaveText(/^Page 1 · \d+ matching tasks$/);
    const total = Number((await status.innerText()).match(/(\d+) matching tasks/)![1]);
    const size = Number(await queue.getByLabel('Tasks per page').locator('option:checked').textContent());
    expect(size).toBeGreaterThan(0);
    const pages = Math.max(1, Math.ceil(total / size));
    const remaining = new Set(revisions);
    for (let current = 1; current <= pages; current++) {
      if (current > 1) {
        await queue.getByRole('button', { name: 'Next page' }).click();
        await expect(status).toHaveText(`Page ${current} · ${total} matching tasks`);
        await expect(selected).toBeEnabled();
      }
      const expectedRows = Math.min(size, total - (current - 1) * size);
      await expect(queue.getByRole('link', { name: /^View review for packet / })).toHaveCount(expectedRows);
      for (const revision of remaining) {
        const row = entry(revision);
        if (absent) {
          await expect(row).toHaveCount(0);
        } else if (await row.count()) {
          await expect(row).toBeVisible();
          await expect(row).toHaveAttribute('href', link(packet.id, revision));
          remaining.delete(revision);
        }
      }
      if (!remaining.size) return;
    }
    if (!absent) expect([...remaining], `Missing packet revisions in ${view}`).toEqual([]);
  };
  await page.goto('/?queue=reviews');
  await checkQueue('Active', [packet.revision]);
  await expect(entry(packet.revision)).toHaveAttribute('href', url);
  const writes: string[] = [];
  page.on('request', req => {
    if (req.method() !== 'GET' && req.url().includes('/api/')) writes.push(req.method());
  });
  await entry(packet.revision).click();
  await expect(page.getByTestId('packet-name')).toHaveText(packet.name);
  await page.reload();
  await expect(page.getByTestId('document-card')).toHaveCount(packet.documents.length);
  expect(writes).toEqual([]);
  await page.getByRole('button', { name: 'Claim', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Renew lease' })).toBeEnabled();
  await page.getByTestId('page-item').nth(1).click();
  const move = page.getByRole('combobox', { name: 'Move page to document', exact: true });
  await move.selectOption('new');
  await expect(page.getByTestId('document-card')).toHaveCount(packet.documents.length + 1);
  await move.selectOption(packet.documents[1].id);
  await expect(page.getByTestId('document-card')).toHaveCount(packet.documents.length);
  await page.getByTestId('save-review').click();
  await expect(page.getByText(/Returned for correction/)).toBeVisible();
  await expect(page.getByTestId('approve-review')).toHaveCount(0);
  const saved = await (await request.get(`/api/packets/${packet.id}`)).json();
  expect(saved.documents.flatMap((d: { pageIds: string[] }) => d.pageIds).sort())
    .toEqual(packet.pages.map((p: { id: string }) => p.id).sort());
  expect(saved.documents[1].pageIds).toContain(packet.documents[0].pageIds[1]);
  expect(await tasks()).toEqual([
    expect.objectContaining({ packetRevision: saved.revision, state: 'available' }),
    expect.objectContaining({ packetRevision: packet.revision, state: 'completed', claimedBy: null }),
  ]);
  await page.reload();
  await expect(page.getByText(/This link is stale/)).toBeVisible();
  await expect(page.getByTestId('packet-name')).toHaveCount(0);
  await page.getByRole('link', { name: 'Open current review' }).click();
  await page.getByTestId('approve-review').click();
  await expect(page.getByText(/Review complete. Packet approved/)).toBeVisible();
  await expect(page.getByRole('link', { name: 'Open current review' })).toHaveCount(0);
  expect((await tasks()).map((t: { state: string }) => t.state)).toEqual(['completed', 'completed']);
  await page.getByRole('link', { name: 'Back to review queue' }).click();
  const completed = [packet.revision, saved.revision];
  await checkQueue('Active', completed, true);
  await queue.getByRole('button', { name: /^History\b/ }).click();
  await checkQueue('History', completed);

  // A separate, deliberate correction must invalidate approval and close its own claim.
  const approvedRevision = saved.revision + 1;
  const opened = await request.post(`${operations}/tasks/open`, {
    headers, data: { packetId: packet.id, revision: approvedRevision },
  });
  expect(opened.ok()).toBeTruthy();
  await page.goto(link(packet.id, approvedRevision));
  await page.getByRole('button', { name: 'Claim', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Renew lease' })).toBeEnabled();
  await page.getByPlaceholder('Add a reference').first().fill('Updated grouping');
  await page.getByRole('button', { name: 'Save correction for review' }).click();
  await expect(page.getByText(/Returned for correction/)).toBeVisible();
  const active = (await tasks()).filter((t: { state: string }) => ['available', 'claimed'].includes(t.state));
  expect(active).toEqual([expect.objectContaining({ packetRevision: approvedRevision + 1, state: 'available' })]);
});

test('approved correction links cannot download a later approval from another tab', async ({ page, context, request }) => {
  const packet = await sample(request);
  const openCorrection = async (revision: number) => {
    const opened = await request.post(`${operations}/tasks/open`, { headers, data: { packetId: packet.id, revision } });
    expect(opened.ok()).toBeTruthy();
    await page.goto(link(packet.id, revision));
    await expect(page.getByTestId('packet-name')).toHaveText(packet.name);
  };
  const other = await context.newPage();
  await other.goto(link(packet.id, packet.revision));
  await other.getByTestId('approve-review').click();
  await expect(other.getByText(/Review complete. Packet approved at revision 2\./)).toBeVisible();
  await openCorrection(2);
  const pdf = page.getByTestId('document-download').first();
  const zip = page.getByTestId('export-packet');
  await expect(pdf).toHaveAttribute('href', /\/download\?revision=2$/);
  await expect(zip).toHaveAttribute('href', /\/export\?revision=2$/);

  await other.goto(page.url());
  await other.getByPlaceholder('Add a reference').first().fill('Corrected reference');
  await other.getByRole('button', { name: 'Save correction for review' }).click();
  await other.getByRole('link', { name: 'Open current review' }).click();
  await other.getByTestId('approve-review').click();
  await expect(other.getByText(/Review complete. Packet approved at revision 4\./)).toBeVisible();
  for (const download of [pdf, zip]) {
    const response = await request.get((await download.getAttribute('href'))!);
    expect(response.status()).toBe(409);
  }

  await openCorrection(4);
  for (const download of [pdf, zip]) {
    await expect(download).toHaveAttribute('href', /\?revision=4$/);
    const started = page.waitForEvent('download');
    await download.click();
    expect(await (await started).failure()).toBeNull();
  }
});

test('shared sign-in keeps the exact target and a competing claim cannot switch packets', async ({ page, request }) => {
  const packet = await sample(request);
  let signedIn = false;
  // Exercise the sign-in view without configuring a shared deployment. Packet and task requests use the local API.
  await page.route(`**${operations}/session`, route => {
    if (route.request().method() === 'POST') signedIn = true;
    return route.fulfill({ json: { mode: 'shared', authenticated: signedIn,
      identity: signedIn ? { name: 'reviewer', roles: ['reviewer'], workflows: [packet.workflow.id], administrator: false } : null } });
  });
  const url = link(packet.id, packet.revision);
  await page.goto(url);
  await expect(page.getByTestId('packet-name')).toHaveCount(0);
  await page.getByLabel('Access token').fill(crypto.randomUUID());
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByTestId('packet-name')).toHaveText(packet.name);
  expect(new URL(page.url()).search).toBe(url.slice(1));
  await expect(page.getByTestId('approve-review')).toBeDisabled();
  const [task] = await (await request.get(`${operations}/tasks?packetId=${packet.id}`)).json();
  expect((await request.post(`${operations}/tasks/${task.id}/claim`, { headers, data: { revision: task.revision } })).ok()).toBeTruthy();
  await page.getByRole('button', { name: 'Claim', exact: true }).click();
  await expect(page.getByRole('alert')).toContainText('task, claim or revision changed');
  await page.reload();
  await expect(page.getByText(/Claimed by local until/)).toBeVisible();
  await expect(page.getByTestId('document-type').first()).toBeDisabled();
  await expect(page.getByRole('button', { name: 'Release', exact: true })).toHaveCount(0);
});

test('an expired lease blocks a draft without losing edits or silently reclaiming', async ({ page, request }) => {
  const packet = await sample(request);
  await page.clock.install();
  await page.goto(link(packet.id, packet.revision));
  await page.getByRole('button', { name: 'Claim', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Renew lease' })).toBeEnabled();
  const reference = page.getByPlaceholder('Add a reference').first();
  await reference.fill('Unsaved note');
  await expect(page.getByTestId('save-review')).toBeEnabled();
  await page.clock.fastForward('01:01:00');
  await expect(page.getByRole('alert')).toContainText('Lease expired');
  await expect(reference).toHaveValue('Unsaved note');
  await expect(page.getByTestId('save-review')).toBeDisabled();
  await expect(page.getByRole('button', { name: 'Renew lease' })).toBeDisabled();
});

test('a stale save keeps the draft visible without writing over another revision', async ({ page, request }) => {
  const packet = await sample(request);
  await page.goto(link(packet.id, packet.revision));
  const reference = page.getByPlaceholder('Add a reference').first();
  await reference.fill('Sample edit');
  const other = await request.put(`/api/packets/${packet.id}/review`, {
    headers, data: { revision: packet.revision, documents: packet.documents, approve: false },
  });
  expect(other.ok()).toBeTruthy();
  await page.getByTestId('save-review').click();
  await expect(page.getByTestId('error-message')).toContainText('Revision changed');
  await expect(reference).toHaveValue('Sample edit');
  await expect(page.getByTestId('save-review')).toBeDisabled();
  const latest = await (await request.get(`/api/packets/${packet.id}`)).json();
  expect(latest.revision).toBe(packet.revision + 1);
  expect(latest.documents[0].businessReference).toBe(packet.documents[0].businessReference);
});

test('ambiguous, unavailable, forbidden and manually closed links never select another item', async ({ page, request }) => {
  const packet = await sample(request);
  const url = link(packet.id, packet.revision);
  await page.goto(`${url}&revision=2`);
  await expect(page.getByRole('alert')).toContainText('Invalid review link');
  await page.goto(link('0'.repeat(32), 1));
  await expect(page.getByRole('alert')).toContainText('archived, missing or outside your access');
  await expect(page.getByTestId('packet-name')).toHaveCount(0);
  await page.route(`**/api/packets/${packet.id}`, route => route.fulfill({ status: 403 }), { times: 1 });
  await page.goto(url);
  await expect(page.getByRole('alert')).toContainText('Access forbidden');
  await expect(page.getByTestId('packet-name')).toHaveCount(0);
  const [task] = await (await request.get(`${operations}/tasks?packetId=${packet.id}`)).json();
  const action = `${operations}/tasks/${task.id}`;
  const claimed = await (await request.post(`${action}/claim`, { headers, data: { revision: task.revision } })).json();
  expect((await request.post(`${action}/complete`, { headers, data: { revision: claimed.revision, outcome: 'Checked' } })).ok()).toBeTruthy();
  await page.reload();
  await expect(page.getByText(/Review closed or unavailable/)).toBeVisible();
  await expect(page.getByTestId('packet-name')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Claim', exact: true })).toHaveCount(0);
});
