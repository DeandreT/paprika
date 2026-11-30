import { expect, test, type Page, type Route } from '@playwright/test';
import type { Packet } from '../client/src/models';
import { menuAction } from './navigation';

const packet: Packet = {
  id: 'access-fixture', name: 'Synthetic access review', status: 'review', revision: 1,
  testRun: true, parentPacketId: null, runNumber: 1, mode: 'simulation', createdAt: '2026-01-01T00:00:00Z',
  identifierCandidates: [],
  workflow: {
    id: 'access-workflow', name: 'Synthetic workflow', version: 1, releaseId: 'local', releaseVersion: 1,
    hash: 'fixture', mode: 'simulation', providerProfile: 'default', model: 'local-simulation-1', instructions: '',
    defaultSplit: { mode: 'separate', pageCount: 1, pattern: '' },
    identifierKinds: ['shipment'], requiredIdentifierKinds: ['shipment'], types: [],
  },
  pages: [{
    id: 'p1', sourceId: 's1', sourceName: 'fixture.svg', pageNumber: 1, text: '',
    previewUrl: 'data:image/svg+xml,%3Csvg xmlns="http://www.w3.org/2000/svg" width="1" height="1"/%3E',
    predictedType: 'unknown', confidence: 0, startProbability: 1, reviewReasons: [],
  }],
  documents: [{ id: 'd1', type: 'unknown', pageIds: ['p1'], businessReference: '', reviewReasons: [] }],
};

const reviewer = { mode: 'local', authenticated: true, identity: {
  name: 'Synthetic reviewer', roles: ['reviewer'], workflows: [packet.workflow!.id], administrator: false,
} };
const denied = { mode: 'local', authenticated: false, identity: null };

async function openWithPendingAccessReads(page: Page) {
  await page.route('**/api/config', route => route.fulfill({ json: {
    mode: 'simulation', ocrConfigured: false, classifierConfigured: false, documentTypes: [], maxUploadMb: 25,
  } }));
  await page.route('**/api/workflows', route => route.fulfill({ json: { entries: [] } }));
  await page.route('**/api/packets', route => route.fulfill({ json: [packet] }));
  await page.route(`**/api/packets/${packet.id}`, route => route.fulfill({ json: packet }));
  const reads: Route[] = [];
  await page.route('**/api/operations-platform/session', route => { reads.push(route); });

  await page.goto('/');
  await page.getByTestId('existing-packets').click();
  await page.getByRole('button', { name: packet.name, exact: false }).click();
  await expect.poll(() => reads.length).toBe(1);
  await expect(page.getByTestId('shipment-check')).toContainText('Checking review access');
  // Re-enter Guided without fetching another packet. Both checks see the same object and revision.
  await menuAction(page, 'classification-guided');
  await expect.poll(() => reads.length).toBe(2);
  return reads;
}

for (const scenario of [
  { name: 'late 503 leaves the newer reviewer access editable', editable: true,
    latest: { json: reviewer }, stale: { status: 503, json: { error: 'Synthetic session unavailable.' } } },
  { name: 'late reviewer access leaves the newer denial in place', editable: false,
    latest: { json: denied }, stale: { json: reviewer } },
]) {
  test(`Guided access on the same packet: ${scenario.name}`, async ({ page }) => {
    const [first, second] = await openWithPendingAccessReads(page);
    const reference = page.getByTestId('guided-reference');
    const assertLatestAccess = async () => {
      if (scenario.editable) {
        await expect(reference).toBeEditable();
      } else {
        await expect(page.getByTestId('shipment-check')).toContainText('View only');
        await expect(reference).toBeDisabled();
      }
    };

    await second.fulfill(scenario.latest);
    await assertLatestAccess();
    await first.fulfill(scenario.stale);
    const response = await first.request().response();
    expect(await response!.finished()).toBeNull();
    // Remount the controls after the stale response without starting a third access check.
    await page.getByRole('button', { name: 'Open another packet' }).click();
    await page.getByRole('button', { name: 'Back', exact: true }).click();
    await assertLatestAccess();
  });
}
