import { basename } from 'node:path';
import type { CatalogEntry, ClassifierId, PageReaderId, WorkflowCatalog } from '../client/src/models';

export interface WorkflowFixture {
  id: string;
  name: string;
  reader?: PageReaderId;
  classifier: ClassifierId;
  model?: string;
}

export interface HistoricalWorkflowFixture extends WorkflowFixture {
  reader: PageReaderId;
  readerModel: string;
  classifierModel: string;
}

export const legacyClaudeWorkflow = {
  id: 'synthetic-legacy-claude-pins',
  name: 'Synthetic legacy Claude workflow',
  reader: 'claude',
  classifier: 'claude',
  readerModel: 'claude-sonnet-4-6',
  classifierModel: 'claude-haiku-4-5-20251001',
} satisfies HistoricalWorkflowFixture;

const description = 'Disposable browser fixture for historical workflow bindings';

export async function createWorkflowFixture(origin: string, fixture: WorkflowFixture, publish = true) {
  const url = new URL(origin);
  if (url.protocol !== 'http:' || url.hostname !== '127.0.0.1' || url.href !== `${url.origin}/`) {
    throw new Error('The legacy fixture requires a local loopback origin.');
  }
  async function request<T>(path: string, body?: object): Promise<T> {
    const response = await fetch(`${url.origin}${path}`, body && {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-paprika': '1' },
      body: JSON.stringify(body),
    });
    if (!response.ok) throw new Error(`Unable to create legacy fixture: ${response.status} ${await response.text()}`);
    return response.json();
  }
  const catalog = await request<WorkflowCatalog>('/api/workflows');
  const defaultRef = catalog.defaultWorkflow;
  const defaultWorkflow = catalog.entries.find(entry => entry.kind === 'workflow' && entry.status === 'published'
    && entry.id === defaultRef?.id && entry.version === defaultRef.version);
  if (defaultWorkflow?.workflow?.mode !== 'simulation') throw new Error('Use a fresh isolated Simulation host.');

  const { id, name, reader, classifier, model } = fixture;
  const draft = await request<CatalogEntry>('/api/workflows/catalog', {
    kind: 'workflow', id, name, description,
    workflow: {
      release: defaultWorkflow.workflow.release,
      mode: 'live', providerProfile: classifier, pageReader: reader, model,
      instructions: '', defaultSplit: { mode: 'classifier', pageCount: 1, pattern: '' },
      identifierKinds: [], requiredIdentifierKinds: [],
    },
  });
  if (publish) {
    await request<CatalogEntry>(`/api/workflows/catalog/workflow/${id}/1/publish`, { revision: draft.revision });
  }
}

export async function restoreHistoricalFixture(path: string, fixture: HistoricalWorkflowFixture) {
  if (basename(path) !== 'jobs.sqlite') throw new Error('Supply the fresh isolated fixture store file.');
  const { Database } = await import('bun:sqlite');
  const database = new Database(path, { create: false });
  try {
    const restore = database.transaction(() => {
      const { id, reader, classifier, readerModel, classifierModel } = fixture;
      const unchangedFields = database.query<{ revision: number; definition: string }, { $id: string }>(`
        SELECT revision, json_remove(json, '$.workflow.pageReaderModel', '$.workflow.model') AS definition
        FROM workflow_catalog
        WHERE id = $id AND kind = 'workflow' AND version = 1
      `);
      const original = unchangedFields.get({ $id: id });
      // The catalog stores the definition and revision. Per-packet snapshot hashes are separate.
      // Update only the two pins on this published fixture; no packets or workflow metadata are changed.
      const update = database.query(`
        UPDATE workflow_catalog
        SET json = json_set(json, '$.workflow.pageReaderModel', $reader, '$.workflow.model', $classifier)
        WHERE id = $id AND kind = 'workflow' AND version = 1 AND revision = 2
          AND json_extract(json, '$.description') = $description
          AND json_extract(json, '$.status') = 'published'
          AND json_extract(json, '$.workflow.pageReader') = $readerProvider
          AND json_extract(json, '$.workflow.providerProfile') = $classifierProvider
          AND NOT EXISTS (SELECT 1 FROM packets)
      `).run({
        $id: id, $description: description, $reader: readerModel, $classifier: classifierModel,
        $readerProvider: reader, $classifierProvider: classifier,
      });
      if (update.changes !== 1) throw new Error('Could not restore exactly one isolated historical fixture.');
      const restored = unchangedFields.get({ $id: id });
      if (original?.revision !== restored?.revision || original?.definition !== restored?.definition) {
        throw new Error('Restoring the historical pins changed other fixture fields.');
      }
    });
    restore.immediate();
  } finally {
    database.close();
  }
}

if (import.meta.main) {
  const [action, target] = process.argv.slice(2);
  // Create and publish through the API. Stop that host before restoring historical data in the same fresh store.
  const run = action === 'create' ? createWorkflowFixture : action === 'restore-offline' ? restoreHistoricalFixture : null;
  if (!run || !target) throw new Error('Use create <loopback origin> or restore-offline <isolated jobs.sqlite>.');
  void run(target, legacyClaudeWorkflow).catch(error => { console.error(error); process.exitCode = 1; });
}
