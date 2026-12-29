# Workflow implementation contract

Follow one packet through the server, then use the catalog and intake contracts below to implement a client. JSON uses camelCase; catalog references use exact versions.

## Packet processing path

The three panels follow the same packet ID. Intake queues the work; clients can poll while the worker runs. After review, downloading a ZIP, downloading one PDF, and queuing connector delivery are independent requests.

**1. Intake and asynchronous processing**

```mermaid
flowchart TD
    upload["POST /api/packets"] -->|ordered original attachments| normalize["Check retry key, then validate and normalize sources"]
    normalize --> accept["Store.Accept: recheck key and freeze workflow"]
    folder["POST /api/connectors/{id}/import"] -->|optional configured folder: one packet per file| accept
    accept -->|publish original bytes| originals[("Filesystem or Azure Blob")]
    accept -->|after originals are stored| queued[("jobs.sqlite: packet and ProcessPacket message")]
    queued -.->|read status and revision at any time| poll["GET /api/packets/{id}"]
    queued --> worker["Wolverine: ProcessPacketHandler calls PacketProcessor"]
    worker -->|Simulation| sim["Embedded PDF text and local rules"]
    worker -->|Live| live["Providers.Ocr then Providers.ClassifyPage"]
    sim --> assemble["WorkflowAssembly.Assemble: group pages"]
    live --> assemble
    assemble --> enrich["Find identifiers; run configured extraction and lookup"]
    enrich --> complete["Store.CompleteProcessing"]
    complete --> prediction[("artifacts: immutable prediction")]
    complete --> current[("packets: current packet JSON")]
```

**2. Review and reference checks** — use the current saved revision. A lookup can run before a review save or after it; if the document or reference changed, check it again on the new revision.

```mermaid
flowchart TD
    current[("packets: current saved revision")] -->|save draft or approve| put["PUT /api/packets/{id}/review"]
    put --> review["Store.Review: validate revision, claim and page assignments"]
    review -->|snapshot prior state| history[("revisions: immutable history")]
    review -->|save next revision and approval status| current
    current -->|optional document lookup| lookup["POST /api/references/packets/{packetId}/lookup"]
    lookup -->|select a returned record if needed| verify["POST /api/references/packets/{packetId}/verify"]
    verify --> evidence[("Reference evidence for this revision and document")]
    lookup -->|store lookup result| evidence
    current -.->|read release verdict| verdict["GET /api/references/packets/{packetId}/review?revision=N"]
    evidence -.->|current results if any| verdict
```

**3. Request approved output** — each route checks the current approval and configured release gates. The delivery POST also checks the requested revision and connector eligibility; downloading does not queue a delivery.

```mermaid
flowchart TD
    pdf["GET /api/packets/{id}/documents/{documentId}/download"] -->|direct PDF request| gate["Current approval and PlatformReleaseGate"]
    zip["GET /api/packets/{id}/export"] -->|direct ZIP request| gate
    post["POST /api/connectors/{id}/packets/{packetId}/deliveries"] -->|separate authorized delivery request| gate
    gate -->|PDF request| doc["Pdfs.ApprovedDocument: return application/pdf"]
    gate -->|ZIP or delivery request| bundle["Pdfs.ApprovedExport: ordered PDFs and manifest"]
    bundle -->|ZIP request| download["Return application/zip"]
    bundle -->|delivery request| job[("connector_jobs: frozen ZIP and retry key")]
    job --> send["ConnectorWorker: write to folder or POST over HTTP"]
```

- **Intake and storage.** The [upload route](../server/Program.cs) validates files in multipart order and records each source's ID, name, page count and SHA-256. [`Store.Accept`](../server/Store.cs) returns the original packet for a matching `Idempotency-Key`; a different ordered file fingerprint or conflicting workflow selection returns `409`. It publishes original bytes before committing the frozen packet, optional key and [durable Wolverine message](wolverine.md#responsibilities) together in SQLite. The message carries IDs, not files. See the [storage contract](storage.md#operating-contract).
- **Worker and algorithms.** `ProcessPacketHandler.Handle` calls `PacketProcessor.Process`, which reloads the packet. [`ProcessPending`](../server/PacketProcessor.cs) checkpoints progress. Simulation uses embedded text and keyword/continuation rules; pages without usable text remain unknown. Live uses Azure Document Intelligence or the OpenAI reader, then the workflow's pinned classifier predicts type and document start from the current and previous same-source page text. The start prediction is an input to the [split policy](workflows.md#splitting-policies). [`PlatformPipeline`](../server/PlatformPipeline.cs) applies trained or visual overrides before assembly only when configured. After assembly, `Identifiers.Extract` finds candidates. Configured fields use labels/regex or, for Live AI fields, a model answer grounded in an exact source quote. See [provider selection](providers.md#choose-providers) and [field extraction](extraction-platform.md#field-and-table-extraction).
- **Review and release.** `Store.CompleteProcessing` saves the initial packet in an immutable `artifacts` row named `predicted-*`, separately from the current `packets` row. `PUT /api/packets/{id}/review` calls `Store.Review`, which validates that every page belongs to exactly one document, saves the prior revision, and advances the current packet. Editing an approved packet clears approval. [Shared review](operations-platform.md#access-rules) requires an unexpired claim for the current revision. If shipment IDs are required, approval needs a nonblank reference on each classified document. An entered ID or extracted candidate is not a verified match: when `requireVerified` is set, [reference verification](connectors-platform.md#immutable-local-reference-data) must cover every document at release. Human review is the default; only a separately configured [quality policy](quality-platform.md#policy) can approve automatically.
- **Incomplete extraction.** If approval returns `409` with `reason: "extractionIncomplete"` and the submitted `revision`, the proposed review and extraction rolled back. Save the grouping as a draft, correct the fields, then approve. Other conflicts or an unconfirmed response can mean the revision changed; check the current packet before retrying.
- **Consecutive field corrections.** Each saved correction ends the claim for that revision. Guided review acquires the current claim on save in shared mode. If another reviewer claims it first, keep the draft open and use **Refresh review access** once they release it. A linked review instead closes after a save; deliberately open the new revision to continue.
- **Output bytes.** [`Pdfs.ApprovedExport`](../server/Pdfs.cs) renders each PDF in reviewed page order. `manifest.json` maps every output page to its reviewable source and [original attachment, ZIP entry or worksheet](api.md#trace-and-retrieve-source-files). The ZIP also contains [`fields.json`](approved-fields.md) when extraction is configured. Individual PDF downloads use the same approved PDF bytes. A [connector delivery](connectors-platform.md#actual-delivery-and-receipts) queues the ZIP with any connector-specific reference provenance; retries reuse the queued bytes and key. An HTTP success acknowledges transport. Business acceptance is recorded separately.

## Catalog

`GET /api/workflows` includes `classifierProviders` and `pageReaders` alongside `entries`, `defaultWorkflow`, `policies`, `providerProfiles`, `liveModel`, and `stats`. Provider rows include `id`, `model` and `configured`. The Claude, OpenAI, and Gemini rows also have `models: string[]`, the exact choices approved for that stage. `model` is the configured default; select it only when it is in `models`. The Google Document AI classifier has explicit processor versions in `models`, with display names in `modelLabels` and no default. `configured` reports local stage configuration, not a remote access check. `liveModel` is retained for older clients. Simulation uses `local-simulation-1`.

`canUpload` describes the current caller's permission. In shared mode a non-administrator sees only classifier rows used by the published workflows they can read. A live legacy entry may include `resolvedClassifierProvider`; if it is absent on an entry with profile `default` or `null`, the UI must not guess from the visible rows. An ambiguous or obsolete workflow can be copied into a draft for repair. Select a valid classifier and save that draft before publishing it.

- `VersionRef`: `{ id: string, version: number }`
- `SplitPolicy`: `{ mode: 'inherit'|'classifier'|'separate'|'consecutive'|'manual'|'fixed'|'first'|'last'|'identifier', pageCount: number, pattern: string }`. Type definitions may inherit; workflow defaults must be explicit. Fixed uses pageCount; marker modes use a bounded .NET regex; identifier uses the first captured group. Source boundaries always split. Missing/conflicting evidence yields review reasons. Unknown pages remain preserved.
- `CatalogEntry`: `{ kind: 'type'|'release'|'workflow', id, version, revision, status: 'draft'|'published'|'archived', name, description, documentType?: TypeConfig, release?: ReleaseConfig, workflow?: WorkflowConfig }`.
- `TypeConfig`: `{ keywords: string[], instructions: string, split: SplitPolicy }`. The entry ID is the stable classification type ID.
- `ReleaseConfig`: `{ types: VersionRef[] }`. Must include the `unknown` type.
- `WorkflowConfig`: `{ release: VersionRef, mode: 'simulation'|'live', providerProfile: 'default'|'jev'|'openai'|'custom', model: string, instructions: string, defaultSplit: SplitPolicy, identifierKinds: string[], requiredIdentifierKinds: string[] }`. Use `default` for simulation and an explicit classifier for live. Legacy `default` resolves only to Jev/OpenAI. For `custom`, the server adds a `classifierBindingHash` on saved definitions and accepted snapshots. Endpoint/model changes make older versions unavailable for new intake; the catalog exposes `classifierBindingUnavailable` without disclosing the URL. Supported identifier kinds: load, shipment, order, bol, receipt.
- **Claude stage models:** choose `pageReader: 'claude'` with `pageReaderModel`, or `providerProfile: 'claude'` with `model`, or both. On draft writes an omitted or `null` Claude model uses that stage's configured default if allowed; otherwise a model choice is required. An explicitly supplied ID must be in the stage's `models` list. Saved and published values are exact model IDs. If a saved pin is retired or no longer allowed, the catalog keeps the pin and exposes `pageReaderBindingUnavailable: true` or `classifierBindingUnavailable: true` for the affected stage. See [Claude configuration](claude.md).
- `WorkflowStats`: `{ id, version, packets: number, review: number, failed: number, approved: number, corrections: number }` (test runs excluded).

Mutations use the `X-paprika: 1` header and return the saved `CatalogEntry`, except setting the default returns `VersionRef`:

- `POST /api/workflows/catalog`: create draft; body `{ kind, id?, name, description, documentType?, release?, workflow? }`.
- `PUT /api/workflows/catalog/{kind}/{id}/{version}`: edit draft; body is full entry including expected `revision`. If the server's OpenAI reader destination changed, saving the same pinned reader and model returns `400` without changing the draft. Include the request-only field `rebindPageReader: true` to deliberately adopt the current server destination; the server computes the binding and ignores a supplied hash. Publish the repaired draft to use it for new work.
- `POST /api/workflows/catalog/{kind}/{id}/{version}/publish`: `{ revision }`.
- `POST /api/workflows/catalog/{kind}/{id}/{version}/archive`: `{ revision }`.
- `POST /api/workflows/catalog/{kind}/{id}/{version}/versions`: `{ revision }`; create new draft version copied from this entry.
- `POST /api/workflows/catalog/{kind}/{id}/{version}/clone`: `{ revision, name }`; create a new identity/draft version 1.
- `PUT /api/workflows/default`: `{ id, version }`; published workflow required.

Errors use `{ error: string }` and 400/404/409. Publish resolves and validates referenced published type/release versions. Archived versions remain available for historical lookup. Archiving the current default is rejected until another default is selected.

## Intake and runs

`POST /api/packets` retains multipart `files` and adds optional `workflowId`, `workflowVersion`, `testRun` (`true` for a draft preview), and `workflowRevision` (required for draft preview). Omitting workflow selects the current default; idempotent replay resolves the original selection before default/readiness changes. An explicitly changed selector with the same key conflicts. Registry resolution, non-secret snapshot and packet/message acceptance commit atomically.

Preview accepts an exact saved draft workflow revision; referenced release/type versions may be drafts and are frozen into the snapshot. Preview is simulation-only in this release, clearly marked `testRun: true`, and uses the same classification/splitting implementation as published simulation. It supports review and preview/export with explicit test provenance; simulated delivery rejects test runs. Publishing uses only published dependencies. An unsaved editor must be saved before preview.

`POST /api/packets/{id}/reprocess` accepts `{ revision, workflowId?, workflowVersion? }`. Omission retains the parent snapshot and its test status. Selecting a published workflow starts a new linked **non-test** run even when the parent was a preview. That run can be delivered once release checks pass. Training still treats descendants of a preview as synthetic. A legacy parent retains legacy behavior. Retries/replay never re-resolve the registry.

`PacketResponse` exposes `workflow: WorkflowSnapshot`, `testRun: boolean`, and a read-only `workflowSha256` string. This lowercase SHA-256 digest covers the entire effective snapshot and matches `ExtractionRun.workflowSha256`; `workflow.hash` remains the catalog identity. Legacy packets expose a deterministic legacy snapshot without rewriting history or artifacts. `WorkflowSnapshot` includes `{ id, name, version, releaseId, releaseVersion, hash, mode, providerProfile, model, instructions, defaultSplit, identifierKinds, requiredIdentifierKinds, types: SnapshotType[] }`, with `pageReader` and `pageReaderModel` when selected. `SnapshotType` is `{ id, version, name, description, keywords, instructions, split }`.

Packet/history context, newly produced manifests and delivery artifacts expose workflow identity/version/hash. Existing artifact bytes remain unchanged. `/api/config.classifierConfigured` reports whether **any** classifier credential is configured; that alone is not sufficient to admit a packet for a specific workflow. No credentials appear in catalog/snapshot responses.
