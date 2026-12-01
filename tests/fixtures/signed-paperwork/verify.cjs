/* Upload the labeled originals to an isolated Simulation host and check rendered exports. */
const assert = require('node:assert/strict');
const { createHash } = require('node:crypto');
const { mkdir, readFile, writeFile } = require('node:fs/promises');
const { join, resolve } = require('node:path');
const { execFileSync } = require('node:child_process');
const { chromium, request } = require('playwright');

const labels = require('./source-labels.json');
const sha256 = data => createHash('sha256').update(data).digest('hex');

async function ok(response) {
  if (!response.ok()) throw new Error(`${response.status()} ${new URL(response.url()).pathname}: ${await response.text()}`);
  return response;
}

function extractEntries(archive, expected) {
  // Read only named entries through Python's standard library. Never extract paths to disk.
  const code = `
import base64,json,sys
from zipfile import ZipFile
with ZipFile(sys.argv[1]) as archive:
    expected=json.loads(sys.argv[2])
    assert archive.namelist()==expected, archive.namelist()
    print(json.dumps({name:base64.b64encode(archive.read(name)).decode('ascii') for name in expected}))
`;
  return JSON.parse(execFileSync(process.platform === 'win32' ? 'python' : 'python3',
    ['-B', '-c', code, archive, JSON.stringify(expected)], { maxBuffer: 12 * 1024 * 1024, windowsHide: true }));
}

async function getPrediction(api, sources) {
  const form = new FormData();
  form.append('workflowId', 'general-logistics');
  form.append('workflowVersion', '1');
  for (const source of sources)
    form.append('files', new Blob([source.bytes], { type: source.mime }), source.file);
  const accepted = await (await ok(await api.post('/api/packets', { multipart: form }))).json();
  const path = `/api/packets/${accepted.id}`;
  const timeout = Date.now() + 30000;
  while (Date.now() < timeout) {
    const packet = await (await ok(await api.get(path))).json();
    if (packet.status === 'review') return [path, packet];
    assert(['queued', 'processing'].includes(packet.status), packet.error || packet.status);
    await new Promise(done => setTimeout(done, 100));
  }
  throw new Error('Timed out waiting for the Simulation packet.');
}

async function main() {
  assert.equal(process.argv.length, 4, 'Usage: node verify.cjs http://127.0.0.1:<port> <new evidence directory>');
  const origin = new URL(process.argv[2]);
  assert(origin.protocol === 'http:' && origin.hostname === '127.0.0.1' && origin.port
      && !origin.username && !origin.password && origin.href === `${origin.origin}/`, 'Use an isolated IPv4 loopback URL.');
  const output = resolve(process.argv[3]);
  const fixed = Object.fromEntries((await readFile(join(__dirname, 'SHA256SUMS'), 'utf8'))
    .trim().split(/\r?\n/).map(row => row.split('  ').reverse()));
  const sources = await Promise.all(labels.sources.map(async (source, index) => {
    assert.equal(source.occurrence, index + 1);
    const relative = `samples/${source.file}`;
    const bytes = await readFile(join(__dirname, relative));
    assert.equal(sha256(bytes), fixed[relative], `${source.file} differs from the labeled original`);
    return { ...source, bytes, mime: source.file.endsWith('.png') ? 'image/png' : 'image/jpeg' };
  }));
  await mkdir(output);
  const api = await request.newContext({ baseURL: origin.origin, extraHTTPHeaders: { 'X-paprika': '1' }, maxRedirects: 0 });
  const browser = await chromium.launch({ headless: true });
  try {
    const conf = await (await ok(await api.get('/api/config'))).json();
    assert.equal(conf.mode, 'simulation');
    assert.equal(conf.ocrConfigured, false);
    assert.equal(conf.classifierConfigured, false);
    assert.deepEqual(await (await ok(await api.get('/api/connectors/'))).json(), []);
    const catalog = await (await ok(await api.get('/api/workflows'))).json();
    const entry = catalog.entries.find(item => item.kind === 'workflow' && item.id === 'general-logistics' && item.version === 1);
    assert(entry?.status === 'published' && entry.workflow.mode === 'simulation' && !entry.workflow.pageReader
      && !entry.workflow.capabilities, 'Use the unmodified stock Simulation workflow.');

    const [path, prediction] = await getPrediction(api, sources);
    assert.equal(prediction.revision, 1);
    assert.equal(prediction.pages.length, sources.length);
    assert.equal(prediction.documents.length, sources.length);
    assert.deepEqual(prediction.identifierCandidates, []);
    assert.equal((await api.get(`${path}/export`)).status(), 409);
    const documents = [];
    const filenameOrder = [];
    for (const source of sources) {
      const attachment = prediction.attachments[source.occurrence - 1];
      const name = source.file;
      assert.equal(attachment.name, name);
      assert.equal(attachment.occurrence, source.occurrence);
      assert.equal(attachment.sha256, sha256(source.bytes));
      assert(source.bytes.equals(await (await ok(await api.get(attachment.downloadUrl))).body()), name);
      const page = prediction.pages[source.occurrence - 1];
      assert.equal(page.origin.source.attachmentId, attachment.id);
      assert.equal(page.origin.originalPageNumber, 1);
      assert.equal(page.text, '');
      assert.equal(page.predictedType, 'unknown');
      const document = prediction.documents.find(item => item.pageIds.length === 1 && item.pageIds[0] === page.id);
      assert(document);
      const type = source.pages[0].documentType;
      documents.push({ ...document, type, businessReference: '' });
      filenameOrder.push(`${String(source.occurrence).padStart(3, '0')}-${type}.pdf`);
    }
    const reviewed = await (await ok(await api.put(`${path}/review`, {
      data: { revision: prediction.revision, documents, approve: false },
    }))).json();
    assert.equal(reviewed.status, 'review');
    assert.equal(reviewed.revision, 2);

    const view = await browser.newPage({ viewport: { width: 1280, height: 1100 }, deviceScaleFactor: 1,
      colorScheme: 'light', reducedMotion: 'reduce' });
    const pdfModule = require.resolve('pdfjs-dist/build/pdf.mjs', { paths: [join(__dirname, '../../../client')] });
    await view.route('**/*', route => {
      const url = new URL(route.request().url());
      if (url.origin !== origin.origin) return route.abort();
      if (url.pathname === '/proof-pdf.mjs')
        return route.fulfill({ path: pdfModule, contentType: 'text/javascript' });
      return route.continue();
    });
    await view.goto(origin.origin);
    await view.getByTestId('existing-packets').click();
    await view.getByRole('searchbox', { name: 'Search packets' }).fill(prediction.name);
    await view.getByRole('navigation', { name: 'Existing packets' }).getByRole('button')
      .filter({ hasText: prediction.name }).click();
    const first = view.getByTestId('page-origin');
    await first.waitFor({ state: 'visible' });
    assert.match(await first.textContent(), /File 1: 01-pod-signed\.png/);
    const image = view.locator('.large-preview img');
    await image.waitFor({ state: 'visible' });
    await image.evaluate(element => element.decode());
    assert.deepEqual(await image.evaluate(element => [element.naturalWidth, element.naturalHeight]), [900, 1100]);
    await view.screenshot({ path: join(output, 'paprika-signed-pod-review.png'), animations: 'disabled' });

    const approved = await (await ok(await api.put(`${path}/review`, {
      data: { revision: reviewed.revision, documents: reviewed.documents, approve: true },
    }))).json();
    assert.equal(approved.status, 'approved');
    assert.equal(approved.revision, 3);
    const archive = join(output, 'approved.zip');
    await writeFile(archive, await (await ok(await api.get(`${path}/export`))).body());
    const exported = extractEntries(archive, [...filenameOrder, 'manifest.json']);
    const manifest = JSON.parse(Buffer.from(exported['manifest.json'], 'base64'));
    assert.equal(manifest.revision, approved.revision);
    assert.equal(manifest.id, prediction.id);
    assert.deepEqual(manifest.documents.map(doc => doc.file), filenameOrder);
    assert.deepEqual(manifest.attachments.map(item => [item.occurrence, item.name, item.sha256]),
      sources.map(source => [source.occurrence, source.file, sha256(source.bytes)]));
    for (const [index, entry] of manifest.documents.entries()) {
      const page = entry.pages[0];
      assert.equal(entry.pages.length, 1);
      assert.equal(entry.type, sources[index].pages[0].documentType);
      assert.equal(entry.businessReference, '');
      assert.equal(page.pageId, prediction.pages[index].id);
      assert.equal(page.origin.source.attachmentOccurrence, index + 1);
      assert.equal(page.origin.originalPageNumber, 1);
      const individual = await (await ok(await api.get(`${path}/documents/${entry.id}/download`))).body();
      assert(individual.equals(Buffer.from(exported[entry.file], 'base64')));
    }

    const rendered = await view.evaluate(async pairs => {
      const { GlobalWorkerOptions, getDocument } = await import('/proof-pdf.mjs');
      GlobalWorkerOptions.workerSrc = '/assets/pdf.worker.min.mjs';
      const canvas = (width, height) => Object.assign(document.createElement('canvas'), { width, height });
      const sheet = canvas(1110, 1720);
      const context = sheet.getContext('2d');
      context.fillStyle = '#fff';
      context.fillRect(0, 0, sheet.width, sheet.height);
      const stats = [];
      for (const [index, pair] of pairs.entries()) {
        const pdf = await getDocument({ data: Uint8Array.from(atob(pair.pdf), ch => ch.charCodeAt(0)) }).promise;
        if (pdf.numPages !== 1) throw new Error('Expected a one-page export.');
        const exportedPage = await pdf.getPage(1);
        if ((await exportedPage.getTextContent()).items.length) throw new Error('Unexpected extractable text in export.');
        const original = new Image();
        original.src = `data:${pair.mime};base64,${pair.original}`;
        await original.decode();
        const { naturalWidth: width, naturalHeight: height } = original;
        const source = canvas(width, height);
        const output = canvas(width, height);
        const expected = source.getContext('2d', { willReadFrequently: true });
        const actual = output.getContext('2d', { willReadFrequently: true });
        expected.drawImage(original, 0, 0);
        const viewport = exportedPage.getViewport({ scale: width / exportedPage.getViewport({ scale: 1 }).width });
        if (Math.abs(viewport.height - height) > 1) throw new Error('Export aspect ratio differs.');
        await exportedPage.render({ canvasContext: actual, viewport }).promise;
        const signingArea = [55, 658, 760, 338];
        const areas = [{ name: 'wholePage', rect: [0, 0, width, height] },
          { name: 'signingArea', rect: signingArea }];
        const comparisons = areas.map(({ name, rect }) => {
          const left = expected.getImageData(...rect).data;
          const right = actual.getImageData(...rect).data;
          let sum = 0, changed = 0;
          for (let i = 0; i < left.length; i += 4) {
            const deltas = [0, 1, 2].map(c => Math.abs(left[i + c] - right[i + c]));
            sum += deltas[0] + deltas[1] + deltas[2];
            if (Math.max(...deltas) > 16) changed++;
          }
          return { region: name, meanChannelError: sum / (left.length * .75),
            pixelFractionOver16: changed / (left.length / 4) };
        });
        stats.push({ file: pair.name, width, height, comparisons });
        const y = 35 + index * 282;
        context.font = 'bold 19px Arial';
        context.fillStyle = '#17313e';
        context.fillText(pair.name, 20, y);
        context.font = '15px Arial';
        context.fillText('Original', 20, y + 23);
        context.fillText('Approved PDF, rendered', 570, y + 23);
        for (const [image, x] of [[source, 20], [output, 570]])
          context.drawImage(image, ...signingArea, x, y + 29, 516, 230);
        await pdf.destroy();
      }
      return { stats, png: sheet.toDataURL().split(',')[1] };
    }, sources.map((source, index) => ({
      name: source.file, mime: source.mime, original: source.bytes.toString('base64'), pdf: exported[filenameOrder[index]],
    })));
    for (const item of rendered.stats)
      for (const region of item.comparisons) {
        assert(region.meanChannelError < 2 && region.pixelFractionOver16 < .012,
          `Rendered page materially changed: ${item.file} ${JSON.stringify(region)}`);
      }
    await writeFile(join(output, 'original-vs-approved-signing-areas.png'), Buffer.from(rendered.png, 'base64'));
    await writeFile(join(output, 'report.json'), JSON.stringify({
      mode: 'simulation', initialRevision: prediction.revision, unknownRasterPages: sources.length,
      approvedRevision: approved.revision, approvedDocuments: manifest.documents.map(doc => doc.type),
      sourceHashes: Object.fromEntries(sources.map(source => [source.file, sha256(source.bytes)])),
      orderedOutputFilenames: filenameOrder, approvedZipSha256: sha256(await readFile(archive)),
      visualReadback: rendered.stats, signatureLabelsScoredAutomatically: false,
    }, null, 2) + '\n');
    console.log(`Verified six originals and rendered approved pages: ${output}`);
  } finally {
    await browser.close();
    await api.dispose();
  }
}

main().catch(error => { console.error(error.message); process.exitCode = 1; });
