import { test, expect } from '@playwright/test';
import SwaggerParser from '@apidevtools/swagger-parser';
import { join } from 'node:path';

const apiOrigin = process.env['PAPRIKA_TEST_API_URL'] ?? 'http://127.0.0.1:5080';

test('generated API document is a valid OpenAPI specification with resolvable references', async ({ request }) => {
  const response = await request.get(new URL('/openapi/v1.json', apiOrigin).href);
  expect(response.ok()).toBeTruthy();
  const document = await response.json();
  const validated = await SwaggerParser.validate(document);
  expect(validated.info.title).toBe('paprika API');
  for (const path of ['/api/operations', '/api/messaging', '/api/messaging/deadletters/{id}/replay', '/api/packets/{id}/deliveries', '/api/packets/{id}/reprocess', '/api/packets/{id}/cancel', '/api/workflows', '/api/workflows/catalog', '/api/workflows/default', '/api/workflows/catalog/{kind}/{id}/{version}/publish']) {
    expect(validated.paths).toHaveProperty(path);
  }
  for (const path of ['/api/quality/qa', '/api/training/models', '/api/references/datasets', '/api/extraction/definitions', '/api/recognition/templates', '/api/flows/library', '/api/operations-platform/tasks', '/api/operations-platform/retention']) {
    expect(validated.paths).toHaveProperty(path);
  }
});

test('local API docs browse the running upload schema without executing requests', async ({ page }) => {
  const entry = new URL('/docs', apiOrigin);
  const traffic: { url: string; method: string }[] = [];
  page.on('request', request => traffic.push({ url: request.url(), method: request.method() }));
  await page.route('**/*', route => {
    const request = route.request();
    const url = new URL(request.url());
    return url.origin === entry.origin && ['GET', 'HEAD'].includes(request.method()) ? route.continue() : route.abort();
  });
  await page.setViewportSize({ width: 1280, height: 1050 });
  const specUrl = new URL('/openapi/v1.json', entry).href;
  const specResponse = page.waitForResponse(response => response.url() === specUrl && response.ok());
  await page.goto(entry.href);
  const spec = await (await specResponse).json();
  expect(spec.openapi).toMatch(/^3\.0\./);
  await expect(page).toHaveURL(new URL('/api/docs/index.html', entry).href);
  await expect(page.getByRole('heading', { name: /paprika API/i })).toBeVisible();

  const operation = spec.paths['/api/packets'].post;
  const upload = page.locator('.opblock-post').filter({ hasText: operation.summary });
  await upload.locator('.opblock-summary-control').click();
  await expect(upload.getByText('Idempotency-Key', { exact: true })).toBeVisible();
  await expect(upload.getByText(/PDF, PNG, JPEG, ZIP, DOCX or XLSX/)).toBeVisible();
  const requestBody = upload.locator('.opblock-section-request-body');
  await expect(requestBody).toContainText('multipart/form-data');
  const files = requestBody.locator('tr[data-property-name="files"]');
  await expect(files).toContainText('files');
  await expect(files).toContainText('Binary file contents');
  const schema = operation.requestBody.content['multipart/form-data'].schema;
  expect(schema.required).toContain('files');
  expect(schema.properties.files.items).toMatchObject({ type: 'string', format: 'binary' });
  const success = upload.locator('tr.response[data-code="200"]');
  await expect(success.getByRole('combobox', { name: 'Media Type' })).toHaveValue('application/json');
  await success.getByRole('tab', { name: 'Schema' }).click();
  const responseSchema = success.getByRole('tabpanel', { name: 'Schema' });
  await expect(responseSchema.getByRole('button', { name: 'PacketResponse' })).toBeVisible();
  await expect(responseSchema.getByRole('cell', { name: /^workflowSha256/ })).toBeVisible();
  await expect(page.locator('input[type="file"]')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Try it out', exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Authorize', exact: true })).toHaveCount(0);

  const screenshotDir = process.env['PAPRIKA_DOCS_PROOF_DIR'];
  if (screenshotDir) {
    await requestBody.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(screenshotDir, 'paprika-api-docs.png'), animations: 'disabled' });
  }
  expect(traffic.every(({ url, method }) => {
    const parsed = new URL(url);
    return parsed.origin === entry.origin && ['GET', 'HEAD'].includes(method)
      && (parsed.pathname === '/docs' || parsed.pathname.startsWith('/api/docs/') || parsed.href === specUrl);
  })).toBe(true);
});
