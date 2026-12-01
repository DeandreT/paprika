import { expect, test, type APIRequestContext, type APIResponse, type Locator, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { join } from 'node:path';
import type { CatalogEntry, WorkflowCatalog } from '../client/src/models';
import { menuAction } from './navigation';
import { automaticOpenAiDrafts, oldDocumentAiSplitter, oldOpenAiDestination, retiredOpenAiWorkflow, unresolvedAutomaticWorkflow } from './workflow-provider-models-fixture';

const headers = { 'X-paprika': '1' };
const luna = 'gpt-6-luna';
const terra = 'gpt-6.1-terra';
const sol = 'gpt-6.2-sol';
const hydrogen = 'gemini-4-hydrogen';
const neon = 'gemini-4-neon';
const carbon = 'gemini-4-carbon';
const openAiModels = [luna, terra, sol, 'gpt-6.2-astra'];
const geminiModels = [hydrogen, neon, carbon, 'gemini-4-argon'];
const proof = process.env['PAPRIKA_PROVIDER_MODELS_PROOF_DIR'];

const providerReader = (page: Page) => page.getByTestId('workflow-page-reader');
const providerClassifier = (page: Page) => page.getByTestId('workflow-classifier');
const picker = (page: Page, name: string) => page.getByRole('combobox', { name, exact: true });
const openAiReader = (page: Page) => picker(page, 'OpenAI vision model');
const geminiReader = (page: Page) => picker(page, 'Google Gemini vision model');
const openAiClassifier = (page: Page) => picker(page, 'OpenAI Decisions classifier model');
const geminiClassifier = (page: Page) => picker(page, 'Google Gemini classifier model');
const defaultButton = (page: Page) => page.getByRole('button', { name: 'Set as default workflow', exact: true });

async function json<T>(response: APIResponse): Promise<T> {
  expect(response.ok(), `${response.status()} ${await response.text()}`).toBe(true);
  return response.json();
}

const catalog = async (request: APIRequestContext) => json<WorkflowCatalog>(await request.get('/api/workflows'));
const version = (data: WorkflowCatalog, name: string, number: number) =>
  data.entries.find(entry => entry.kind === 'workflow' && entry.name === name && entry.version === number);

async function expectChoices(select: Locator, choices: string[]) {
  await expect(select).toBeVisible();
  expect(await select.locator('option:not(:disabled)').evaluateAll(options =>
    options.map(option => (option as HTMLOptionElement).value).sort())).toEqual(choices.toSorted());
}

async function openWorkflows(page: Page) {
  await page.goto('/');
  await menuAction(page, 'workflow-manager-toggle');
}

async function openVersion(page: Page, name: string, number: number) {
  await page.getByRole('button', { name: `Edit ${name} version ${number}`, exact: true }).click();
}

async function createLiveWorkflow(page: Page, name: string) {
  await openWorkflows(page);
  await page.getByRole('button', { name: 'New workflow', exact: true }).click();
  await page.getByTestId('catalog-name').fill(name);
  await page.getByTestId('workflow-next').click();
  await picker(page, 'Workflow mode').selectOption('live');
}

async function save(page: Page) {
  await page.getByTestId('catalog-save').click();
  await expect(page.getByText('Draft saved.', { exact: true })).toBeVisible();
}

async function publish(page: Page) {
  const publish = page.getByTestId('catalog-publish');
  await expect(publish).toBeEnabled();
  await publish.click();
  await expect(page.getByRole('status').filter({ hasText: 'Version published.' })).toBeVisible();
}

async function expectDefaultRefused(page: Page, request: APIRequestContext, entry: CatalogEntry) {
  const priorDefault = (await catalog(request)).defaultWorkflow;
  await expect(defaultButton(page)).toBeDisabled();
  const response = await request.put('/api/workflows/default', {
    headers, data: { id: entry.id, version: entry.version },
  });
  expect(response.status()).toBe(400);
  const data = await catalog(request);
  expect(data.defaultWorkflow).toEqual(priorDefault);
  expect(version(data, entry.name, entry.version)).toEqual(entry);
}

test.describe('OpenAI, Gemini and Google Document AI workflow bindings', () => {
  // The isolated fixture host may publish Live definitions, but never submits Live packets.
  test.skip(process.env['PAPRIKA_TEST_PROVIDER_MODELS'] !== '1', 'Requires an isolated API and provider workflow fixtures.');

  test('Guided and Advanced publish independent current OpenAI and Gemini pins', async ({ page, request }) => {
    const data = await catalog(request);
    const openAiReaderInfo = data.pageReaders.find(item => item.id === 'openai');
    const openAiClassifierInfo = data.classifierProviders.find(item => item.id === 'openai');
    const geminiReaderInfo = data.pageReaders.find(item => item.id === 'gemini');
    const geminiClassifierInfo = data.classifierProviders.find(item => item.id === 'gemini');
    expect(openAiReaderInfo).toMatchObject({ configured: true, model: luna });
    expect(openAiReaderInfo?.models?.toSorted()).toEqual(openAiModels.toSorted());
    expect(openAiClassifierInfo).toMatchObject({ configured: true, model: luna, models: [luna] });
    expect(geminiReaderInfo).toMatchObject({ configured: true, model: hydrogen });
    expect(geminiClassifierInfo).toMatchObject({ configured: true, model: hydrogen });
    expect(geminiReaderInfo?.models?.toSorted()).toEqual(geminiModels.toSorted());
    expect(geminiClassifierInfo?.models?.toSorted()).toEqual(geminiModels.toSorted());

    const name = `Synthetic provider models ${randomUUID().slice(0, 8)}`;
    const instructions = 'Synthetic review rule: use the approved labels.';
    await page.setViewportSize({ width: 1120, height: 820 });
    await createLiveWorkflow(page, name);
    await providerReader(page).selectOption('openai');
    await providerClassifier(page).selectOption('openai');
    await expect(openAiReader(page)).toHaveValue(luna);
    await expect(openAiClassifier(page)).toHaveValue(luna);
    await expectChoices(openAiReader(page), openAiModels);
    await expectChoices(openAiClassifier(page), [luna]);
    if (proof) await page.screenshot({ path: join(proof, 'workflow-after-openai-desktop.png'), animations: 'disabled' });

    await openAiReader(page).selectOption(sol);
    await expect(openAiClassifier(page)).toHaveValue(luna);
    await providerClassifier(page).selectOption('gemini');
    await expect(geminiClassifier(page)).toHaveValue(hydrogen);
    await expectChoices(geminiClassifier(page), geminiModels);
    await geminiClassifier(page).selectOption(carbon);
    await expect(openAiReader(page)).toHaveValue(sol);
    if (proof) await page.screenshot({ path: join(proof, 'workflow-after-mixed-desktop.png'), animations: 'disabled' });
    await page.setViewportSize({ width: 390, height: 844 });
    await expect(openAiReader(page)).toBeVisible();
    await expect(geminiClassifier(page)).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    if (proof) await page.screenshot({ path: join(proof, 'workflow-after-mixed-mobile.png'), fullPage: true, animations: 'disabled' });
    await page.setViewportSize({ width: 1120, height: 820 });

    await page.getByTestId('workflow-advanced').click();
    await page.getByLabel('Workflow instructions', { exact: true }).fill(instructions);
    await page.getByTestId('workflow-guided').click();
    await expect(openAiReader(page)).toHaveValue(sol);
    await expect(geminiClassifier(page)).toHaveValue(carbon);
    await save(page);
    await page.getByTestId('workflow-next').click();
    await page.getByTestId('workflow-next').click();
    await publish(page);
    const first = version(await catalog(request), name, 1);
    expect(first).toMatchObject({
      status: 'published', workflow: { pageReader: 'openai', pageReaderModel: sol, providerProfile: 'gemini', model: carbon, instructions },
    });

    await page.getByTestId('catalog-new-version').click();
    await page.getByTestId('workflow-advanced').click();
    await expect(openAiReader(page)).toHaveValue(sol);
    await expect(geminiClassifier(page)).toHaveValue(carbon);
    await providerReader(page).selectOption('gemini');
    await expect(geminiReader(page)).toHaveValue(hydrogen);
    await expectChoices(geminiReader(page), geminiModels);
    await geminiReader(page).selectOption(neon);
    await providerReader(page).selectOption('openai');
    await expect(openAiReader(page)).toHaveValue(sol);
    await providerReader(page).selectOption('gemini');
    await expect(geminiReader(page)).toHaveValue(neon);
    await expect(geminiClassifier(page)).toHaveValue(carbon);
    await providerClassifier(page).selectOption('openai');
    await expect(openAiClassifier(page)).toHaveValue(luna);
    await expect(geminiReader(page)).toHaveValue(neon);
    await save(page);
    await publish(page);
    const versions = await catalog(request);
    expect(version(versions, name, 1)).toEqual(first);
    expect(version(versions, name, 2)).toMatchObject({
      status: 'published', workflow: { pageReader: 'gemini', pageReaderModel: neon, providerProfile: 'openai', model: luna, instructions },
    });
  });

  test('retired OpenAI options are visible only as historical pins until explicitly repaired', async ({ page, request }) => {
    const fixture = retiredOpenAiWorkflow;
    const original = version(await catalog(request), fixture.name, 1);
    expect(original).toMatchObject({
      status: 'published', pageReaderBindingUnavailable: true, classifierBindingUnavailable: true,
      workflow: { pageReader: 'openai', pageReaderModel: fixture.readerModel, providerProfile: 'openai', model: fixture.classifierModel },
    });
    await openWorkflows(page);
    await openVersion(page, fixture.name, 1);
    await expectDefaultRefused(page, request, original!);
    await page.getByTestId('catalog-new-version').click();
    await page.getByTestId('workflow-advanced').click();
    for (const [selection, pin, choices] of [
      [openAiReader(page), fixture.readerModel, openAiModels],
      [openAiClassifier(page), fixture.classifierModel, [luna]],
    ] as const) {
      await expect(selection.locator('option:checked')).toHaveText(`${pin} · Unavailable`);
      await expect(selection.locator('option:checked')).toBeDisabled();
      await expectChoices(selection, choices);
    }
    await openAiReader(page).selectOption(terra);
    await expect(page.getByTestId('catalog-save')).toBeDisabled();
    await openAiClassifier(page).selectOption(luna);
    await expect(openAiReader(page).locator(`option[value="${fixture.readerModel}"]`)).toHaveCount(0);
    await expect(openAiClassifier(page).locator(`option[value="${fixture.classifierModel}"]`)).toHaveCount(0);
    await save(page);
    await publish(page);
    const versions = await catalog(request);
    expect(version(versions, fixture.name, 1)).toEqual(original);
    expect(version(versions, fixture.name, 2)).toMatchObject({
      status: 'published', workflow: { pageReaderModel: terra, model: luna },
    });
  });

  test('a healthy OpenAI model with an old destination requires explicit rebind before promotion', async ({ page, request }) => {
    const fixture = oldOpenAiDestination;
    const data = await catalog(request);
    const original = version(data, fixture.name, 1);
    expect(original).toMatchObject({
      status: 'published', pageReaderBindingUnavailable: true,
      workflow: { pageReader: 'openai', pageReaderModel: luna, providerProfile: 'gemini', model: hydrogen },
    });
    await openWorkflows(page);
    await openVersion(page, fixture.name, 1);
    await expect(defaultButton(page)).toHaveAccessibleDescription(/Pinned endpoint unavailable/);
    await expectDefaultRefused(page, request, original!);
    await page.getByTestId('catalog-new-version').click();

    const draftPath = `/api/workflows/catalog/workflow/${fixture.id}/2`;
    const draft = version(await catalog(request), fixture.name, 2)!;
    expect(draft).toMatchObject({ status: 'draft', pageReaderBindingUnavailable: true });
    expect(original?.workflow).toHaveProperty('pageReaderDestinationHash', expect.any(String));
    for (const [pin, rebind] of [[luna, undefined], [undefined, false]] as const) {
      const refused = await request.put(draftPath, {
        headers,
        data: { ...draft, name: 'Synthetic unrelated rename', rebindPageReader: rebind, workflow: { ...draft.workflow, pageReaderModel: pin } },
      });
      expect(refused.status()).toBe(400);
      expect((await refused.json()).error).toMatch(/openai.*reader.*destination/i);
      const afterRefusal = await catalog(request);
      expect(version(afterRefusal, fixture.name, 2)).toEqual(draft);
      expect(version(afterRefusal, fixture.name, 1)).toEqual(original);
      expect(afterRefusal.defaultWorkflow).toEqual(data.defaultWorkflow);
    }
    const refusedPublish = await request.post(`${draftPath}/publish`, { headers, data: { revision: draft.revision } });
    expect(refusedPublish.ok()).toBe(false);

    await openWorkflows(page);
    await openVersion(page, fixture.name, 2);
    await page.getByTestId('workflow-advanced').click();
    await expect(openAiReader(page)).toHaveValue(luna);
    await expect(page.getByTestId('catalog-save')).toBeDisabled();
    const rebind = page.getByRole('button', { name: 'Use current page reader configuration', exact: true });
    await rebind.click();
    await providerReader(page).selectOption('gemini');
    await providerReader(page).selectOption('openai');
    await expect(rebind).toBeVisible();
    await expect(page.getByTestId('catalog-save')).toBeDisabled();
    await rebind.click();
    await expect(openAiReader(page)).toHaveValue(luna);
    await expect(geminiClassifier(page)).toHaveValue(hydrogen);
    const sent = page.waitForRequest(outgoing => outgoing.method() === 'PUT' && outgoing.url().endsWith(draftPath));
    await save(page);
    expect((await sent).postDataJSON()).toMatchObject({ rebindPageReader: true });
    await publish(page);
    try {
      await defaultButton(page).click();
      await expect(page.getByText('Default workflow updated.', { exact: true })).toBeVisible();
      const published = await catalog(request);
      expect(published.defaultWorkflow).toEqual({ id: fixture.id, version: 2 });
      expect(version(published, fixture.name, 1)).toEqual(original);
      expect(version(published, fixture.name, 2)?.pageReaderBindingUnavailable).toBeFalsy();
    } finally {
      await json(await request.put('/api/workflows/default', { headers, data: data.defaultWorkflow }));
    }
  });

  test('an unrelated edit keeps the saved legacy OpenAI route when the catalog has a newer revision', async ({ page, request }) => {
    const expectedInstructions = 'Synthetic review instructions for legacy automatic routing.';
    for (const fixture of automaticOpenAiDrafts) {
      const draft = version(await catalog(request), fixture.name, 1);
      expect(draft).toMatchObject({
        status: 'draft', resolvedClassifierProvider: 'openai', workflow: { providerProfile: fixture.profile, model: luna },
      });
      await openWorkflows(page);
      await openVersion(page, fixture.name, 1);
      await page.getByTestId('workflow-advanced').click();
      await expect(openAiClassifier(page)).toHaveValue(luna);
      const instructions = page.getByLabel('Workflow instructions', { exact: true });
      await instructions.fill(expectedInstructions);

      // Leave the PUT and real persisted revision untouched. Only the editor's follow-up read
      // sees a concurrent update to this draft, while its provider metadata remains current.
      const concurrentInstructions = 'Synthetic edit from another editor.';
      await page.route(url => url.pathname === '/api/workflows', async route => {
        const response = await route.fetch();
        const refreshed: WorkflowCatalog = await response.json();
        const entry = version(refreshed, fixture.name, 1)!;
        entry.revision++;
        entry.workflow!.instructions = concurrentInstructions;
        delete entry.resolvedClassifierProvider;
        entry.workflow!.providerProfile = 'jev';
        entry.workflow!.model = refreshed.classifierProviders.find(provider => provider.id === 'jev')!.model;
        await route.fulfill({ response, json: refreshed });
      }, { times: 1 });
      const refreshed = page.waitForResponse(response => response.request().method() === 'GET'
        && new URL(response.url()).pathname === '/api/workflows');
      const put = page.waitForResponse(response => response.request().method() === 'PUT'
        && response.url().endsWith(`/api/workflows/catalog/workflow/${fixture.id}/1`));
      await save(page);
      const response = await put;
      const body = response.request().postDataJSON();
      expect(body).not.toHaveProperty('rebindPageReader');
      expect(body.workflow).toMatchObject({ providerProfile: fixture.profile, model: luna });
      const saved = await json<CatalogEntry>(response);
      expect(saved).toMatchObject({
        id: fixture.id, version: 1, revision: draft!.revision + 1, resolvedClassifierProvider: 'openai',
        workflow: { providerProfile: fixture.profile, model: luna, instructions: expectedInstructions },
      });
      expect(version(await (await refreshed).json(), fixture.name, 1)).toMatchObject({
        revision: saved.revision + 1, workflow: { providerProfile: 'jev', instructions: concurrentInstructions },
      });
      await expect(providerClassifier(page)).toHaveValue('openai');
      await expect(openAiClassifier(page)).toHaveValue(luna);
      await expect(instructions).toHaveValue(expectedInstructions);
      await expect(page.getByText(`Saved revision ${saved.revision}`, { exact: true })).toBeVisible();
      await expect(page.getByTestId('catalog-publish')).toBeEnabled();
      expect(version(await catalog(request), fixture.name, 1)).toMatchObject({
        revision: saved.revision, resolvedClassifierProvider: 'openai',
        workflow: { providerProfile: fixture.profile, model: luna, instructions: expectedInstructions },
      });
    }

    const unresolved = unresolvedAutomaticWorkflow;
    const original = version(await catalog(request), unresolved.name, 1);
    expect(original).toMatchObject({
      status: 'published', classifierBindingUnavailable: true, workflow: { providerProfile: 'default' },
    });
    expect(original?.resolvedClassifierProvider).toBeFalsy();
    await openWorkflows(page);
    await openVersion(page, unresolved.name, 1);
    await expect(defaultButton(page)).toHaveAccessibleDescription(/Unresolved classifier/);
    await expectDefaultRefused(page, request, original!);
  });

  test('Google Document AI requires explicit choice with one approved processor and can repair a retired processor', async ({ page, request }) => {
    const data = await catalog(request);
    const provider = data.classifierProviders.find(item => item.id === 'google-document-ai');
    expect(data.pageReaders.some(item => item.id === ('google-document-ai' as string))).toBe(false);
    expect(provider).toMatchObject({ configured: true, model: '' });
    const classifier = provider?.models?.find(value => value.startsWith('classifier:projects/'));
    expect(classifier).toBeDefined();
    expect(provider?.models).toEqual([classifier]);
    expect(provider?.modelLabels?.[classifier!]).toContain('Custom Classifier');

    await page.setViewportSize({ width: 1120, height: 820 });
    await createLiveWorkflow(page, 'Synthetic unbound processor workflow');
    await providerReader(page).selectOption('gemini');
    await providerClassifier(page).selectOption('google-document-ai');
    const processor = picker(page, 'Google Document AI processor');
    await expect(processor).toHaveValue('');
    await expectChoices(processor, [classifier!]);
    await expect(page.getByTestId('workflow-next')).toBeDisabled();
    page.once('dialog', dialog => dialog.accept());
    await page.getByRole('button', { name: 'Back to workflows', exact: true }).click();

    const fixture = oldDocumentAiSplitter;
    const original = version(data, fixture.name, 1);
    expect(original).toMatchObject({
      status: 'published', classifierBindingUnavailable: true,
      workflow: { pageReader: 'gemini', pageReaderModel: hydrogen, providerProfile: 'google-document-ai', model: fixture.model },
    });
    await openVersion(page, fixture.name, 1);
    await expectDefaultRefused(page, request, original!);
    await page.getByTestId('catalog-new-version').click();
    await page.getByTestId('workflow-next').click();
    await expect(processor.locator('option:checked')).toHaveText(`${fixture.model} · Unavailable`);
    await expect(processor.locator('option:checked')).toBeDisabled();
    await expectChoices(processor, [classifier!]);
    await expect(page.getByTestId('catalog-save')).toBeDisabled();
    await processor.selectOption(classifier!);
    await expect(processor.locator('option:checked')).toHaveText(provider!.modelLabels![classifier!]);
    await expect(geminiReader(page)).toHaveValue(hydrogen);
    if (proof) await page.screenshot({ path: join(proof, 'workflow-after-document-ai-desktop.png'), animations: 'disabled' });
    await save(page);
    await page.getByTestId('workflow-next').click();
    await page.getByTestId('workflow-next').click();
    await publish(page);
    const versions = await catalog(request);
    expect(version(versions, fixture.name, 1)).toEqual(original);
    expect(version(versions, fixture.name, 2)).toMatchObject({
      status: 'published',
      workflow: { pageReader: 'gemini', pageReaderModel: hydrogen, providerProfile: 'google-document-ai', model: classifier },
    });
  });
});
