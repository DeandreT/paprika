import { test, expect, type Page } from '@playwright/test';
import { menuAction } from './navigation';

async function openTeamPanel(page: Page) {
  await page.goto('/');
  await menuAction(page, 'classification-advanced');
  await menuAction(page, 'platform-toggle');
  await page.getByRole('button', { name: 'Team access and tasks', exact: true }).click();
  return page.getByRole('region', { name: 'Shared review operations' });
}

async function interceptTeamData(page: Page) {
  const base = '**/api/operations-platform';
  const writes: string[] = [];
  await page.route(`${base}/retention/**`, route => {
    writes.push(route.request().method() + ' ' + new URL(route.request().url()).pathname);
    return route.abort();
  });
  await page.route(`${base}/session`, route => route.fulfill({ json: {
    mode: 'local', authenticated: true,
    identity: { name: 'local', administrator: true, workflows: [], roles: ['administrator'] },
  } }));
  const worklist = (tasks: unknown[], pageSize = 20) => page.route(`${base}/worklist**`, route => {
    const current = Number(new URL(route.request().url()).searchParams.get('page') ?? 1);
    const rows = tasks.slice((current - 1) * pageSize, current * pageSize);
    return route.fulfill({ json: {
      identity: { name: 'local', administrator: true, workflows: [], roles: ['administrator'] },
      items: rows.map(task => ({ task, documentTypes: [], awaitingClarification: false, overdue: false })),
      page: current, pageSize, total: tasks.length, workflows: ['letters'], documentTypes: [], owners: [],
      counts: { active: tasks.length, available: tasks.length, mine: 0, history: 0, clarification: 0, claimed: 0, completed: 0, overdue: 0 },
    } });
  });
  const candidates = ['packet-a', 'packet-b', 'packet-c', 'packet-d'].map((packetId, index) => ({
    packetId, revision: 3, eligible: index >= 2, reasons: index >= 2 ? [] : ['Already archived.'],
  }));
  await page.route(`${base}/retention`, route => route.fulfill({ json: {
    policy: { minimumAgeDays: 90, executionEnabled: true }, executionMode: 'preview', candidates,
  } }));
  return { base, candidates, writes, worklist };
}

test('retention expansion waits for queue work and cancels on collapse', async ({ page }) => {
  const { base, worklist, writes } = await interceptTeamData(page);
  await worklist([]);
  let previews = 0;
  await page.route(`${base}/retention`, route => {
    previews++;
    return route.fallback();
  });
  const panel = await openTeamPanel(page);
  const summary = panel.getByText('Retention policy and preview', { exact: true });
  const loading = panel.getByText('Loading retention preview…', { exact: true });
  const refresh = panel.getByRole('button', { name: 'Refresh' });
  await expect(refresh).toBeEnabled();
  for (const collapse of [true, false]) {
    let release!: () => void;
    const gate = new Promise<void>(resolve => { release = resolve; });
    await page.route(`${base}/worklist**`, async route => {
      await gate;
      return route.fallback();
    }, { times: 1 });
    const pending = page.waitForRequest(`${base}/worklist**`);
    await panel.getByRole('button', { name: collapse ? /^Mine/ : /^Available/ }).click();
    await pending;
    try {
      await summary.click();
      await expect(loading).toBeVisible();
      if (collapse) {
        await summary.click();
        await expect(loading).toHaveCount(0);
      }
      expect(previews).toBe(0);
    } finally {
      release();
    }
    await expect(refresh).toBeEnabled();
    if (!collapse) await expect(panel.getByText('Minimum age:', { exact: false })).toBeVisible();
    expect(previews).toBe(collapse ? 0 : 1);
  }
  expect(writes).toEqual([]);
});

test('retention confirmations apply to one packet revision and one fresh preview only', async ({ page }) => {
  const { base, candidates, writes, worklist } = await interceptTeamData(page);
  await worklist([]);
  let failPreview = false;
  await page.route(`${base}/retention/*/purge-plan`, route => {
    if (route.request().method() !== 'GET') return route.fallback();
    const packetId = new URL(route.request().url()).pathname.split('/').at(-2);
    if (failPreview) return route.fulfill({ status: 409, json: { error: 'Preview unavailable.' } });
    return route.fulfill({ json: { packetId, eligible: true, blockers: [] } });
  });
  const panel = await openTeamPanel(page);
  await panel.getByText('Retention policy and preview', { exact: true }).click();
  const [a, b, c, d] = candidates.map(({ packetId }) => panel.locator('article').filter({ hasText: packetId }));
  const archive = { name: 'Archive', exact: true };
  await c.getByLabel('Confirm logical archive').check();
  await expect(c.getByRole('button', archive)).toBeEnabled();
  await expect(d.getByRole('button', archive)).toBeDisabled();
  await d.getByLabel('Confirm logical archive').check();
  await expect(c.getByLabel('Confirm logical archive')).not.toBeChecked();
  await expect(c.getByRole('button', archive)).toBeDisabled();

  const preview = { name: 'Check permanent-deletion dependencies' };
  const remove = { name: 'Permanently delete' };
  for (const card of [a, b, a, a]) {
    await card.getByRole('button', preview).click();
    const checkbox = card.getByLabel('Confirm irreversible deletion');
    await expect(checkbox).toBeVisible();
    await expect(checkbox).not.toBeChecked();
    await expect(card.getByRole('button', remove)).toBeDisabled();
    await expect(panel.getByRole('button', remove)).toHaveCount(1);
    await expect(d.getByRole('button', archive)).toBeDisabled();
    await checkbox.check();
    await expect(card.getByRole('button', remove)).toBeEnabled();
  }
  failPreview = true;
  await b.getByRole('button', preview).click();
  await expect(panel.getByRole('alert')).toContainText('Preview unavailable.');
  await expect(panel.getByRole('button', remove)).toHaveCount(0);
  failPreview = false;
  await a.getByRole('button', preview).click();
  await a.getByLabel('Confirm irreversible deletion').check();
  candidates[0].revision++;
  await panel.getByRole('button', { name: 'Refresh' }).click();
  await expect(a).toContainText('revision 4');
  await expect(panel.getByRole('button', remove)).toHaveCount(0);
  await a.getByRole('button', preview).click();
  await expect(a.getByLabel('Confirm irreversible deletion')).not.toBeChecked();
  await expect(a.getByRole('button', remove)).toBeDisabled();
  await a.getByLabel('Confirm irreversible deletion').check();
  await panel.getByRole('button', { name: 'Refresh' }).click();
  await expect(panel.getByRole('button', { name: 'Refresh' })).toBeEnabled();
  await expect(panel.getByRole('button', remove)).toHaveCount(0);
  expect(writes).toEqual([]);
});

test.describe('team schedules', () => {
  test.use({ timezoneId: 'America/New_York' });

  test('paging and a lost claim retain only unchanged schedule edits until access is lost', async ({ page }) => {
    const { base, worklist } = await interceptTeamData(page);
    const tasks = ['first', 'second', 'third'].map(id => ({
      id, packetId: `letter-${id}`, packetRevision: 2, workflowId: 'letters', state: 'available',
      history: [], createdAt: '2030-01-01T00:00:00Z', claimedBy: null, leaseUntil: null, outcome: null,
      priority: 20, revision: 4, dueAt: '2030-01-12T16:15:00Z',
    }));
    await worklist(tasks, 2);
    await page.route(`${base}/tasks/second/claim`, route => {
      Object.assign(tasks[1], { revision: 5, state: 'claimed', claimedBy: 'another reviewer' });
      return route.fulfill({ status: 409, json: { error: 'Task revision changed.' } });
    });
    await page.route(`${base}/tasks/first/claim`, route => route.fulfill({ status: 403, json: { error: 'Access changed.' } }));
    const panel = await openTeamPanel(page);
    const [a, b, c] = tasks.map(task => panel.locator('article').filter({ hasText: task.packetId }));
    const expand = async () => {
      for (const card of [a, b]) await card.getByText('Set priority and due date').click();
    };
    await expand();
    await a.getByLabel('Priority').fill('87');
    await a.getByLabel('Due').fill('2030-01-13T12:45');
    await b.getByLabel('Priority').fill('65');
    await panel.getByRole('button', { name: 'Next page' }).click();
    await expect(c).toBeVisible();
    await panel.getByRole('button', { name: 'Previous page' }).click();
    await expand();
    await expect(a.getByLabel('Priority')).toHaveValue('87');
    await expect(b.getByLabel('Priority')).toHaveValue('65');
    const claim = { name: 'Claim', exact: true };
    await b.getByRole('button', claim).click();
    await expect(panel.getByRole('alert')).toContainText('Task revision changed.');
    await expect(panel.locator('article')).toHaveCount(0);
    await panel.getByRole('button', { name: 'Refresh' }).click();
    await expand();
    await expect(a.getByLabel('Priority')).toHaveValue('87');
    await expect(a.getByLabel('Due')).toHaveValue('2030-01-13T12:45');
    await expect(b.getByLabel('Priority')).toHaveValue('20');
    await expect(b.getByRole('button', claim)).toHaveCount(0);
    await a.getByRole('button', claim).click();
    await expect(panel.getByRole('alert')).toContainText('Access changed.');
    await expect(panel.locator('article')).toHaveCount(0);
    await panel.getByRole('button', { name: 'Refresh' }).click();
    await a.getByText('Set priority and due date').click();
    await expect(a.getByLabel('Priority')).toHaveValue('20');
    await expect(a.getByLabel('Due')).toHaveValue('2030-01-12T11:15');
  });

  test('drafts follow task revisions and preserve the untouched priority or due instant', async ({ page }) => {
    const { base, worklist } = await interceptTeamData(page);
    const common = { workflowId: 'letters', state: 'available', packetRevision: 2, history: [],
      createdAt: '2030-01-01T00:00:00Z', claimedBy: null, leaseUntil: null, outcome: null };
    const tasks = [
      { ...common, id: 'first', packetId: 'letter-a', revision: 7, priority: 61, dueAt: '2030-01-12T16:15:38.1234567Z' },
      { ...common, id: 'second', packetId: 'letter-b', revision: 4, priority: 27, dueAt: '2030-07-10T18:45:00Z' },
    ];
    const requests: unknown[] = [];
    await worklist(tasks);
    await page.route(`${base}/tasks/*/schedule`, route => {
      const request = route.request();
      const id = new URL(request.url()).pathname.split('/').at(-2);
      const body = request.postDataJSON();
      requests.push({ method: request.method(), id, body });
      const task = tasks.find(task => task.id === id)!;
      Object.assign(task, { priority: body.priority, dueAt: body.dueAt, revision: task.revision + 1 });
      return route.fulfill({ json: task });
    });
    const panel = await openTeamPanel(page);
    const [a, b] = tasks.map(task => panel.locator('article').filter({ hasText: task.packetId }));
    for (const card of [a, b]) await card.getByText('Set priority and due date').click();
    await expect(a.getByLabel('Priority')).toHaveValue('61');
    await expect(a.getByLabel('Due')).toHaveValue('2030-01-12T11:15');
    await expect(b.getByLabel('Priority')).toHaveValue('27');
    await expect(b.getByLabel('Due')).toHaveValue('2030-07-10T14:45');
    // The local clock skips from 01:59 to 03:00 on this date.
    await b.getByLabel('Due').fill('2030-03-10T02:30');
    await b.getByRole('button', { name: 'Save schedule' }).click();
    await expect(panel.getByRole('alert')).toContainText('Choose a valid local due date and time.');
    expect(requests).toEqual([]);
    await a.getByLabel('Priority').fill('89');
    await b.getByLabel('Due').fill('2030-07-11T22:30');
    await expect(a.getByLabel('Due')).toHaveValue('2030-01-12T11:15');
    await expect(b.getByLabel('Priority')).toHaveValue('27');
    const save = { name: 'Save schedule' };
    await b.getByRole('button', save).click();
    await expect.poll(() => requests.length).toBe(1);
    await expect(a.getByRole('button', save)).toBeEnabled();
    await expect(a.getByLabel('Priority')).toHaveValue('89');
    await a.getByRole('button', save).click();
    await expect(a).toContainText('priority 89');
    expect(requests).toEqual([
      { method: 'PUT', id: 'second', body: { revision: 4, priority: 27, dueAt: '2030-07-12T02:30:00.000Z' } },
      { method: 'PUT', id: 'first', body: { revision: 7, priority: 89, dueAt: '2030-01-12T16:15:38.1234567Z' } },
    ]);
    await a.getByLabel('Priority').fill('30');
    Object.assign(tasks[0], { revision: 9, priority: 50, dueAt: '2030-07-20T13:30:00Z' });
    await panel.getByRole('button', { name: 'Refresh' }).click();
    await expect(a.getByLabel('Priority')).toHaveValue('50');
    await expect(a.getByLabel('Due')).toHaveValue('2030-07-20T09:30');
    await expect(b.getByLabel('Due')).toHaveValue('2030-07-11T22:30');
  });
});

test('team operations panel claims, renews and releases a durable task and previews safe retention', async ({ page, request }) => {
  const session = await (await request.get('/api/operations-platform/session')).json();
  test.skip(session.mode !== 'local', 'Shared login and authorization are exercised by the isolated OperationsApiTests factory.');
  const accepted = await request.post('/api/packets/demo', { headers: { 'X-paprika': '1' } });
  expect(accepted.ok()).toBeTruthy();
  const packet = await accepted.json();
  await expect.poll(async () => (await (await request.get(`/api/packets/${packet.id}`)).json()).status).toBe('review');
  const panel = await openTeamPanel(page);
  await expect(panel.getByRole('heading', { name: 'Review operations' })).toBeVisible();
  await expect(panel.getByText('local · local', { exact: false })).toBeVisible();
  const card = panel.locator('article').filter({ has: page.getByText(`Packet ${packet.id} · revision`, { exact: false }) });
  await expect(panel.getByText(/Page \d+ · \d+ matching tasks/)).toBeVisible();
  while (await card.count() === 0) {
    const next = panel.getByRole('button', { name: 'Next page' });
    await expect(next).toBeEnabled();
    const current = await panel.getByText(/Page \d+ · \d+ matching tasks/).innerText();
    await next.click();
    await expect(panel.getByText(current, { exact: true })).toHaveCount(0);
  }
  await expect(card).toHaveCount(1);
  await card.getByRole('button', { name: 'Claim', exact: true }).click();
  await expect(card.getByText('Claimed by local until', { exact: false })).toBeVisible();
  await card.getByRole('button', { name: 'Renew lease', exact: true }).click();
  await card.getByRole('button', { name: 'Release', exact: true }).click();
  await expect(card.getByRole('button', { name: 'Claim', exact: true })).toBeEnabled();
  await card.getByText('Task history', { exact: true }).click();
  await expect(card.getByText('· local · renew', { exact: false })).toBeVisible();
  await expect(card.getByText('· local · release', { exact: false })).toBeVisible();
  await panel.getByText('Retention policy and preview', { exact: true }).click();
  await expect(panel.getByText('Minimum age:', { exact: false })).toBeVisible();
  await expect(panel.getByText('Archiving retains originals and history.', { exact: false })).toBeVisible();
  const preview = await (await request.get('/api/operations-platform/retention')).json();
  expect(preview.candidates.find((candidate: { packetId: string }) => candidate.packetId === packet.id).eligible).toBe(false);
  await page.setViewportSize({ width: 390, height: 844 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});
