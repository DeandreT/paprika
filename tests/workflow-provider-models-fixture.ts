import { basename } from 'node:path';
import { createWorkflowFixture, legacyClaudeWorkflow, restoreHistoricalFixture, type HistoricalWorkflowFixture, type WorkflowFixture } from './workflow-claude-legacy-fixture';

export const retiredOpenAiWorkflow = {
  id: 'synthetic-retired-openai-pins',
  name: 'Synthetic retired OpenAI workflow',
  reader: 'openai',
  classifier: 'openai',
  readerModel: 'gpt-4o',
  classifierModel: 'gpt-4.1',
} satisfies HistoricalWorkflowFixture;

export const oldOpenAiDestination = {
  id: 'synthetic-old-openai-destination',
  name: 'Synthetic workflow with old OpenAI destination',
  reader: 'openai',
  classifier: 'gemini',
} satisfies WorkflowFixture;

export const automaticOpenAiDrafts = [{
  id: 'synthetic-automatic-openai-draft',
  name: 'Synthetic automatic OpenAI draft',
  classifier: 'openai',
  profile: 'default',
}, {
  id: 'synthetic-null-openai-draft',
  name: 'Synthetic null OpenAI draft',
  classifier: 'openai',
  profile: null,
}] as const satisfies readonly (WorkflowFixture & { profile: 'default' | null })[];

export const oldDocumentAiSplitter = {
  id: 'synthetic-retired-document-ai-processor',
  name: 'Synthetic retired Document AI processor',
  reader: 'gemini',
  classifier: 'google-document-ai',
  model: 'splitter:projects/paprika-ui-test/locations/us/processors/fedcba9876543210/processorVersions/v2',
} satisfies WorkflowFixture;

export const unresolvedAutomaticWorkflow = {
  id: 'synthetic-unresolved-automatic-workflow',
  name: 'Synthetic unresolved automatic workflow',
  classifier: 'openai',
} satisfies WorkflowFixture;

async function restoreAutomaticProfile(path: string) {
  if (basename(path) !== 'jobs.sqlite') throw new Error('Supply the fresh isolated fixture store file.');
  const { Database } = await import('bun:sqlite');
  const database = new Database(path, { create: false });
  try {
    const restore = database.transaction(() => {
      const setProfile = database.query(`
        UPDATE workflow_catalog
        SET json = json_set(json, '$.workflow.providerProfile', $profile)
        WHERE id = $id AND kind = 'workflow' AND version = 1 AND revision = 1
          AND json_extract(json, '$.status') = 'draft'
          AND json_extract(json, '$.workflow.providerProfile') = 'openai'
          AND NOT EXISTS (SELECT 1 FROM packets)
      `);
      for (const fixture of automaticOpenAiDrafts) {
        const update = setProfile.run({ $id: fixture.id, $profile: fixture.profile });
        if (update.changes !== 1) throw new Error('Could not restore the isolated automatic routing fixture.');
      }
      const unresolved = database.query(`
        UPDATE workflow_catalog
        SET json = json_set(json, '$.workflow.providerProfile', 'default', '$.workflow.model', 'unknown-legacy-binding')
        WHERE id = $id AND kind = 'workflow' AND version = 1 AND revision = 2
          AND json_extract(json, '$.status') = 'published'
          AND json_extract(json, '$.workflow.providerProfile') = 'openai'
          AND NOT EXISTS (SELECT 1 FROM packets)
      `).run({ $id: unresolvedAutomaticWorkflow.id });
      if (unresolved.changes !== 1) throw new Error('Could not restore the isolated unresolved legacy fixture.');
    });
    restore.immediate();
  } finally {
    database.close();
  }
}

if (import.meta.main) {
  const [action, target] = process.argv.slice(2);
  if (!target || (action !== 'create' && action !== 'restore-offline')) {
    throw new Error('Use create <loopback origin> or restore-offline <isolated jobs.sqlite>.');
  }
  if (action === 'create') {
    await createWorkflowFixture(target, legacyClaudeWorkflow);
    await createWorkflowFixture(target, retiredOpenAiWorkflow);
    await createWorkflowFixture(target, oldOpenAiDestination);
    await createWorkflowFixture(target, oldDocumentAiSplitter);
    await createWorkflowFixture(target, unresolvedAutomaticWorkflow);
    for (const fixture of automaticOpenAiDrafts) await createWorkflowFixture(target, fixture, false);
  } else {
    await restoreHistoricalFixture(target, legacyClaudeWorkflow);
    await restoreHistoricalFixture(target, retiredOpenAiWorkflow);
    await restoreAutomaticProfile(target);
  }
}
