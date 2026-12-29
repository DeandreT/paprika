import { test, expect } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { lstat, readdir, readFile, writeFile } from 'node:fs/promises';
import { dirname, isAbsolute, join, resolve } from 'node:path';
import { textPdf } from './fixtures';
import { menuAction } from './navigation';

test('configured folder scan resumes after reload and rescans without another packet', async ({ page, request }) => {
  test.setTimeout(120_000);
  const inbox = process.env['PAPRIKA_TEST_FOLDER_INBOX'];
  test.skip(inbox === undefined, 'Requires the isolated runner inbox described in docs/development.md.');
  if (!inbox || !isAbsolute(inbox) || inbox.split(/[\\/]/).includes('..')) {
    throw new Error('Expected an absolute throwaway folder fixture.');
  }
  for (let path = resolve(inbox); ; path = dirname(path)) {
    const info = await lstat(path);
    if (!info.isDirectory() || info.isSymbolicLink()) throw new Error('Fixture must be a directory without links.');
    if (dirname(path) === path) break;
  }
  if ((await readdir(inbox)).length !== 0) throw new Error('The dedicated runner inbox must be empty.');
  const status = await request.get('/api/connectors/sample-inbox/folder-scan');
  expect(status.ok()).toBe(true);
  expect((await status.json()).scanId).toBeNull();
  const id = randomUUID();
  const pdf = textPdf(['ARTIFICIAL invoice for simulated folder scan']);
  const source = join(inbox, `${id}-source.pdf`);
  await writeFile(source, pdf, { flag: 'wx' });
  await writeFile(join(inbox, `${id}-empty.pdf`), '', { flag: 'wx' });
  for (let i = 0; i < 102; i++) {
    await writeFile(join(inbox, `${id}-${i}.txt`), 'Synthetic unsupported file', { flag: 'wx' });
  }

  const scan = page.getByRole('region', { name: 'Folder scan for sample-inbox' });
  const button = (name: string) => scan.getByRole('button', { name, exact: true });
  async function open() {
    await menuAction(page, 'classification-advanced');
    await menuAction(page, 'platform-toggle');
    await page.getByRole('button', { name: 'References and connections', exact: true }).click();
    await page.getByText('Configured connectors', { exact: true }).click();
    await expect(scan).toBeVisible();
  }
  async function selectWorkflow() {
    await scan.getByLabel('Selection').selectOption('published');
    await scan.getByLabel('Workflow ID').fill('general-logistics');
    await scan.getByLabel('Workflow version').fill('1');
  }
  await page.goto('/');
  await open();
  await selectWorkflow();
  await button('Start folder scan').click();
  await expect(scan).toContainText('104 files · 2 remaining');
  await expect(scan).toContainText('102 unsupported');
  await button('Next files').click();
  await expect(scan).toContainText('Page 2');
  await page.reload();
  await open();
  await expect(scan).toContainText('Published workflow: general-logistics v1');
  await button('Import next batch').click();
  await expect(scan).toContainText('1 imported · 0 duplicate · 1 rejected');
  await button('Show issues only').click();
  await expect(scan.getByRole('listitem')).toHaveCount(1);
  await expect(scan.getByRole('listitem')).toContainText(`${id}-empty.pdf`);
  await expect(scan.getByRole('listitem')).toContainText('This file is empty.');
  await button('Finish scan').click();
  await expect(scan.getByRole('alert')).toContainText('1 rejected');
  await button('Confirm finish').click();
  await expect(scan).toContainText('Finished scan');
  await selectWorkflow();
  await button('Rescan folder').click();
  await button('Import next batch').click();
  await expect(scan).toContainText('0 imported · 1 duplicate · 1 rejected');
  const response = await request.get('/api/connectors/sample-inbox/folder-scan?page=3');
  expect(response.ok()).toBe(true);
  const packetId = (await response.json()).results.find((r: { status: string }) => r.status === 'duplicate').packetId;
  expect((await request.get(`/api/packets/${packetId}`)).ok()).toBe(true);
  expect(await readFile(source)).toEqual(pdf);
});
