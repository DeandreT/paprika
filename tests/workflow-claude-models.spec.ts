import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import type { CatalogEntry, WorkflowCatalog } from '../client/src/models';
import { menuAction } from './navigation';
import { legacyClaudeWorkflow } from './workflow-claude-legacy-fixture';

const headers = { 'X-paprika': '1' };
const haiku = 'claude-haiku-5-5';
const sonnet = 'claude-sonnet-5-5';
const opus = 'claude-opus-5-5';
const currentModels = [haiku, sonnet, opus];
const name = (label: string) => `Synthetic ${label} ${randomUUID().slice(0, 8)}`;
const readerModel = (page: Page) => page.getByRole('combobox', { name: 'Claude vision model', exact: true });
const classifierModel = (page: Page) => page.getByRole('combobox', { name: 'Claude classifier model', exact: true });
const proofDir = process.env['PAPRIKA_CLAUDE_MODELS_PROOF_DIR'];

async function json<T>(response: APIResponse): Promise<T> {
  expect(response.ok(), `${response.status()} ${await response.text()}`).toBe(true);
  return response.json();
}

const catalog = async (request: APIRequestContext) => json<WorkflowCatalog>(await request.get('/api/workflows'));
const workflowEntry = (data: WorkflowCatalog, workflowName: string, version: number) =>
  data.entries.find(entry => entry.kind === 'workflow' && entry.name === workflowName && entry.version === version);

function claudeOptions(data: WorkflowCatalog) {
  const reader = data.pageReaders.find(provider => provider.id === 'claude');
  const classifier = data.classifierProviders.find(provider => provider.id === 'claude');
  expect(reader?.configured, 'Use an isolated API with synthetic Claude reader readiness.').toBe(true);
  expect(classifier?.configured, 'Use an isolated API with synthetic Claude classifier readiness.').toBe(true);
  expect(reader?.models?.toSorted()).toEqual(currentModels.toSorted());
  expect(classifier?.models?.toSorted()).toEqual(currentModels.toSorted());
  expect(reader?.model).toBe(haiku);
  expect(classifier?.model).toBe(sonnet);
  return { reader: reader!, classifier: classifier! };
}

async function openWorkflows(page: Page) {
  await page.goto('/');
  await menuAction(page, 'workflow-manager-toggle');
}

async function openDocuments(page: Page) {
  await page.getByTestId('workflow-next').click();
  await expect(page.getByTestId('workflow-step')).toContainText('Documents');
}

async function publish(page: Page) {
  await page.getByTestId('workflow-next').click();
  await page.getByTestId('workflow-next').click();
  const publishButton = page.getByTestId('catalog-publish');
  await expect(publishButton).toBeEnabled();
  await publishButton.click();
  await expect(page.getByRole('status').filter({ hasText: 'Version published.' })).toBeVisible();
}

async function createClaudeDraft(request: APIRequestContext, data: WorkflowCatalog, workflowName: string) {
  const release = data.entries.find(entry => entry.kind === 'release' && entry.status === 'published');
  expect(release).toBeDefined();
  return json<CatalogEntry>(await request.post('/api/workflows/catalog', {
    headers,
    data: {
      kind: 'workflow',
      name: workflowName,
      description: '',
      workflow: {
        mode: 'live', pageReader: 'claude', providerProfile: 'claude',
        release: { id: release!.id, version: release!.version },
        instructions: '', defaultSplit: { mode: 'classifier', pageCount: 1, pattern: '' },
        identifierKinds: [], requiredIdentifierKinds: [],
      },
    },
  }));
}

async function excludeReaderModelInEditor(page: Page, workflowId: string, excludedModel: string) {
  // Simulate a changed allowlist without restarting the host. Catalog writes still use the real API.
  await page.route('**/api/workflows', async route => {
    const response = await route.fetch();
    const projected: WorkflowCatalog = await response.json();
    const reader = projected.pageReaders.find(provider => provider.id === 'claude')!;
    reader.models = reader.models!.filter(model => model !== excludedModel);
    for (const entry of projected.entries) {
      if (entry.id === workflowId && entry.workflow?.pageReaderModel === excludedModel) entry.pageReaderBindingUnavailable = true;
    }
    await route.fulfill({ response, json: projected });
  });
}

test.describe('Claude workflow models against the real catalog', () => {
  // Use a fresh Simulation host with synthetic readiness, Haiku reader / Sonnet classifier defaults,
  // and the isolated workflow-claude-legacy-fixture.ts fixture. No Live packets are submitted.
  test.skip(process.env['PAPRIKA_TEST_CLAUDE_MODELS'] !== '1', 'Requires an isolated API with synthetic Claude readiness.');

  test('publishes and reopens independent pins, preserving the first version when one model changes', async ({ page, request }) => {
    const { reader, classifier } = claudeOptions(await catalog(request));
    const initialReader = sonnet;
    const initialClassifier = haiku;
    const changedReader = opus;
    const workflowName = name('Claude workflow');

    await page.setViewportSize({ width: 1120, height: 820 });
    await openWorkflows(page);
    await page.getByRole('button', { name: 'New workflow', exact: true }).click();
    await page.getByTestId('catalog-name').fill(workflowName);
    await openDocuments(page);
    const mode = page.getByRole('combobox', { name: 'Workflow mode' });
    await mode.selectOption('live');
    await page.getByTestId('workflow-page-reader').selectOption('claude');
    await expect(readerModel(page)).toHaveValue(reader.model!);
    await expect(classifierModel(page)).toHaveCount(0);
    await readerModel(page).selectOption(initialReader);
    await page.getByTestId('workflow-classifier').selectOption('claude');
    await expect(classifierModel(page)).toHaveValue(classifier.model);
    await expect(readerModel(page)).toHaveValue(initialReader);
    for (const [picker, choice] of [[readerModel(page), reader], [classifierModel(page), classifier]] as const) {
      expect(await picker.locator('option').evaluateAll(options => options.map(option => (option as HTMLOptionElement).value)))
        .toEqual(choice.models);
    }
    await classifierModel(page).selectOption(initialClassifier);
    await mode.selectOption('simulation');
    await expect(readerModel(page)).toHaveCount(0);
    await expect(classifierModel(page)).toHaveCount(0);
    await mode.selectOption('live');
    await expect(readerModel(page)).toHaveValue(initialReader);
    await expect(classifierModel(page)).toHaveValue(initialClassifier);
    if (proofDir) await page.screenshot({ path: join(proofDir, 'workflow-model-pickers-desktop.png'), animations: 'disabled' });
    await page.setViewportSize({ width: 390, height: 844 });
    await expect(readerModel(page)).toBeVisible();
    await expect(classifierModel(page)).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    if (proofDir) await page.screenshot({ path: join(proofDir, 'workflow-model-pickers-mobile.png'), fullPage: true, animations: 'disabled' });

    await page.getByTestId('catalog-save').click();
    await expect(page.getByText('Draft saved.', { exact: true })).toBeVisible();
    await publish(page);
    const summary = page.getByRole('region', { name: 'Workflow summary' });
    await expect(summary).toContainText(initialReader);
    await expect(summary).toContainText(initialClassifier);
    const firstPin = { pageReader: 'claude', pageReaderModel: initialReader, providerProfile: 'claude', model: initialClassifier };
    expect(workflowEntry(await catalog(request), workflowName, 1)).toMatchObject({ status: 'published', workflow: firstPin });

    await page.setViewportSize({ width: 1120, height: 820 });
    await openWorkflows(page);
    await page.getByRole('button', { name: `Edit ${workflowName} version 1`, exact: true }).click();
    await expect(summary).toContainText(initialReader);
    await expect(summary).toContainText(initialClassifier);
    await page.getByTestId('catalog-new-version').click();
    await openDocuments(page);
    await expect(readerModel(page)).toHaveValue(initialReader);
    await expect(classifierModel(page)).toHaveValue(initialClassifier);
    await readerModel(page).selectOption(changedReader);
    await expect(classifierModel(page)).toHaveValue(initialClassifier);
    await page.getByTestId('workflow-advanced').click();
    await expect(readerModel(page)).toHaveValue(changedReader);
    await expect(classifierModel(page)).toHaveValue(initialClassifier);
    await page.getByTestId('workflow-guided').click();
    await page.getByTestId('catalog-save').click();
    await expect(page.getByText('Draft saved.', { exact: true })).toBeVisible();
    await publish(page);

    const secondPin = { ...firstPin, pageReaderModel: changedReader };
    const published = await catalog(request);
    expect(workflowEntry(published, workflowName, 1)).toMatchObject({ status: 'published', workflow: firstPin });
    expect(workflowEntry(published, workflowName, 2)).toMatchObject({ status: 'published', workflow: secondPin });
    await page.getByText('Clone workflow or definition', { exact: true }).click();
    const cloneName = name('Claude copy');
    await page.getByLabel('Clone name', { exact: true }).fill(cloneName);
    await page.getByTestId('catalog-clone').click();
    await expect(page.getByText('Draft cloned.', { exact: true })).toBeVisible();
    expect(workflowEntry(await catalog(request), cloneName, 1)).toMatchObject({ status: 'draft', workflow: secondPin });
  });

  test('omitted Claude pins resolve the stage defaults and switching the reader leaves a classifier-only picker', async ({ page, request }) => {
    const data = await catalog(request);
    const { reader, classifier } = claudeOptions(data);
    const workflowName = name('Claude default pins');
    const draft = await createClaudeDraft(request, data, workflowName);
    expect(draft.workflow).toMatchObject({ pageReaderModel: reader.model, model: classifier.model });

    await openWorkflows(page);
    await page.getByRole('button', { name: `Edit ${workflowName} version 1`, exact: true }).click();
    await openDocuments(page);
    await expect(readerModel(page)).toHaveValue(reader.model!);
    await expect(classifierModel(page)).toHaveValue(classifier.model);
    await page.getByTestId('workflow-page-reader').selectOption('');
    await expect(readerModel(page)).toHaveCount(0);
    await expect(classifierModel(page)).toHaveValue(classifier.model);
    await page.getByTestId('catalog-save').click();
    await expect(page.getByText('Draft saved.', { exact: true })).toBeVisible();
    await publish(page);
    const mixed = workflowEntry(await catalog(request), workflowName, 1);
    expect(mixed).toMatchObject({ status: 'published', workflow: { providerProfile: 'claude', model: classifier.model } });
    expect(mixed?.workflow?.pageReader).toBeFalsy();
    expect(mixed?.workflow?.pageReaderModel).toBeFalsy();
  });

  test('distinguishes an excluded default from an unavailable saved pin and repairs only that stage', async ({ page, request }) => {
    const data = await catalog(request);
    const { reader, classifier } = claudeOptions(data);
    const workflowName = name('Claude model repair');
    const draft = await createClaudeDraft(request, data, workflowName);
    const replacement = reader.models!.find(model => model !== reader.model)!;

    await excludeReaderModelInEditor(page, draft.id, reader.model!);

    await openWorkflows(page);
    await page.getByRole('button', { name: 'New workflow', exact: true }).click();
    await page.getByTestId('catalog-name').fill('Synthetic new Claude choice');
    await openDocuments(page);
    await page.getByRole('combobox', { name: 'Workflow mode' }).selectOption('live');
    await page.getByTestId('workflow-page-reader').selectOption('claude');
    await expect(readerModel(page)).toHaveValue('');
    await expect(readerModel(page).locator('option:checked')).toHaveText('Choose a model');
    page.once('dialog', dialog => dialog.accept());
    await page.getByRole('button', { name: 'Back to workflows' }).click();

    await page.getByRole('button', { name: `Edit ${workflowName} version 1`, exact: true }).click();
    await openDocuments(page);
    await expect(readerModel(page)).toHaveValue(reader.model!);
    await expect(readerModel(page).locator('option:checked')).toHaveText(`${reader.model} · Unavailable`);
    await expect(readerModel(page).locator('option:checked')).toBeDisabled();
    await expect(classifierModel(page)).toHaveValue(classifier.model);
    await expect(page.getByTestId('workflow-next')).toBeDisabled();
    await expect(page.getByTestId('catalog-save')).toBeDisabled();

    await readerModel(page).selectOption(replacement);
    await expect(classifierModel(page)).toHaveValue(classifier.model);
    await expect(page.getByTestId('workflow-next')).toBeEnabled();
    await page.getByTestId('catalog-save').click();
    await expect(page.getByText('Draft saved.', { exact: true })).toBeVisible();
    await publish(page);
    expect(workflowEntry(await catalog(request), workflowName, 1)).toMatchObject({
      status: 'published', workflow: { pageReaderModel: replacement, model: classifier.model },
    });
  });

  test('retired pins block the default action until both stages are repaired in a new version', async ({ page, request }) => {
    const data = await catalog(request);
    claudeOptions(data);
    const fixture = legacyClaudeWorkflow;
    const original = workflowEntry(data, fixture.name, 1);
    expect(original, 'Seed the disposable store using workflow-claude-legacy-fixture.ts.').toMatchObject({
      id: fixture.id, status: 'published', pageReaderBindingUnavailable: true, classifierBindingUnavailable: true,
      workflow: { pageReader: 'claude', pageReaderModel: fixture.readerModel, providerProfile: 'claude', model: fixture.classifierModel },
    });

    const originalVersion = page.getByRole('button', { name: `Edit ${fixture.name} version 1`, exact: true });
    const editDocuments = page.getByRole('button', { name: 'Edit documents', exact: true });
    const next = page.getByTestId('workflow-next');
    const save = page.getByTestId('catalog-save');
    const makeDefault = page.getByRole('button', { name: 'Set as default workflow', exact: true });
    const priorDefault = data.defaultWorkflow!;
    const pickers = [[readerModel(page), fixture.readerModel], [classifierModel(page), fixture.classifierModel]] as const;
    await openWorkflows(page);
    await originalVersion.click();
    await expect(makeDefault).toBeDisabled();
    await expect(makeDefault).toHaveAccessibleDescription(`This version can't be set as default. Claude vision · ${fixture.readerModel} · Pinned model unavailable. Claude · ${fixture.classifierModel} · Pinned model unavailable.`);
    const rejectedDefault = await request.put('/api/workflows/default', { headers, data: { id: fixture.id, version: 1 } });
    expect(rejectedDefault.status()).toBe(400);
    const afterRejection = await catalog(request);
    expect(afterRejection.defaultWorkflow).toEqual(priorDefault);
    expect(workflowEntry(afterRejection, fixture.name, 1)).toEqual(original);
    await editDocuments.click();
    for (const [picker, pin] of pickers) {
      await expect(picker).toBeDisabled();
      await expect(picker.locator('option:checked')).toHaveText(`${pin} · Unavailable`);
    }
    await next.click();
    await expect(page.getByTestId('workflow-step')).toContainText('Review rules');
    await next.click();
    await page.getByTestId('catalog-new-version').click();

    await openDocuments(page);
    for (const [picker, pin] of pickers) {
      await expect(picker).toBeEnabled();
      const savedPin = picker.locator('option:checked');
      await expect(savedPin).toHaveText(`${pin} · Unavailable`);
      await expect(savedPin).toBeDisabled();
      const choices = await picker.locator('option:not(:disabled)').evaluateAll(options =>
        options.map(option => (option as HTMLOptionElement).value).sort());
      expect(choices).toEqual(currentModels.toSorted());
    }
    await expect(next).toBeDisabled();
    await readerModel(page).selectOption(opus);
    await expect(classifierModel(page)).toHaveValue(fixture.classifierModel);
    await expect(save).toBeDisabled();
    await classifierModel(page).selectOption(haiku);
    await expect(readerModel(page)).toHaveValue(opus);
    for (const [picker, pin] of pickers) {
      await expect(picker.locator(`option[value="${pin}"]`)).toHaveCount(0);
    }
    await save.click();
    await expect(page.getByText('Draft saved.', { exact: true })).toBeVisible();
    await publish(page);

    try {
      await expect(makeDefault).toBeEnabled();
      await makeDefault.click();
      await expect(page.getByText('Default workflow updated.', { exact: true })).toBeVisible();
      const versions = await catalog(request);
      expect(versions.defaultWorkflow).toEqual({ id: fixture.id, version: 2 });
      expect(workflowEntry(versions, fixture.name, 1)).toEqual(original);
      expect(workflowEntry(versions, fixture.name, 2)).toMatchObject({
        status: 'published', workflow: { pageReaderModel: opus, model: haiku },
      });
    } finally {
      await json(await request.put('/api/workflows/default', { headers, data: priorDefault }));
    }
    await openWorkflows(page);
    await originalVersion.click();
    await editDocuments.click();
    for (const [picker, pin] of pickers) {
      await expect(picker.locator('option:checked')).toHaveText(`${pin} · Unavailable`);
    }
  });
});
