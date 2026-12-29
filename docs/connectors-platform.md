# Business references and connected intake/delivery

Use a pinned dataset or HTTP service to check references. Folder connectors import files or write approved ZIPs; HTTP delivery sends a ZIP to a configured receiver. These operations are separate from the delivery simulator.

## Immutable local reference data

`POST /api/references/datasets` takes `{ id, name, synthetic, entries: [{ reference, recordId, label }] }`. It always appends a new immutable version. There is no edit/delete endpoint. At most 10,000 bounded records are accepted. Duplicate references remain ambiguous rather than silently choosing a record. All dataset versions are returned by `GET /api/references/datasets`.

Pin the exact returned ID/version/hash in `capabilities.reference`:

```json
{
  "mode": "local",
  "datasetId": "example-orders",
  "datasetVersion": 1,
  "datasetHash": "<returned SHA-256>",
  "requireVerified": true,
  "autoVerify": false,
  "identifierKinds": ["order"]
}
```

Alternatively, use `{ "mode": "http", "connectorId": "approved-lookup", "requireVerified": true }`. The HTTP endpoint and credential are server-side configuration, never workflow fields.

Startup registers public HTTP lookup profile hashes in `reference_connector_bindings`. Workflow publication/intake freezes the approved `connectorBindingHash` into the reference policy. Credentials are excluded from the hash and never enter the registry. A lookup rejects a changed live destination rather than following a rebound connector ID. Restart after an authorized profile configuration change refreshes the registry; existing snapshots remain pinned and fail closed against the changed profile. Credential rotation alone does not change the public profile hash.

Results bind packet ID, workflow hash, exact revision, document ID/reference, dataset hash, provenance and result hash. Statuses are `candidate`, `verified`, `notFound`, `ambiguous`, and `unavailable`. Reference matching is exact (local matching is case-insensitive), not fuzzy. Multiple extracted identifier candidates stay ambiguous. A single document-local identifier candidate is assigned as the business reference during initial processing only when lookup returns exactly one record. Existing reviewed references are not silently replaced. Manual lookup results can suggest a reference, but saving a changed business reference still goes through review.

The initial inferred business reference and its lookup evidence commit together against the authoritative processing packet. Document evidence additionally binds a hash of type and ordered page IDs. `RestoreDerivedReferences(packet)` can recover only matching same-revision/workflow/document evidence after stable reassembly, so a completed flow block remains resumable without losing its inferred association. Different revisions or document boundaries are never rehydrated from old evidence.

By default, a person selects the exact returned record to verify. Explicit `autoVerify: true` permits exact, unique, non-synthetic matches to become verified automatically. Synthetic datasets are always identified and are never automatically verified; a manual synthetic verification establishes a match only within that example dataset, not operational business acceptance.

Manually reviewed synthetic evidence can support local review exports with explicit `platform.json` provenance. Actual connector delivery rejects current synthetic reference evidence, including manually verified examples. Actual connector ZIPs additionally carry `reference-provenance.json`; transport receipts retain an explicit synthetic-evidence flag (false for authorized operational delivery). Queueing, retry and recovery all recheck current reference verification and the pinned HTTP profile before sending.

`POST /api/references/packets/{packetId}/lookup` takes `{ packetId, revision, documentId? }`. `POST .../verify` takes `{ packetId, revision, documentId, resultHash, recordId }`. The route is authoritative. Human mutations require workflow review permission and, in shared mode, the current review claim checked again inside the mutation transaction. `GET /api/references/packets/{packetId}` returns retained revision results. Global dataset management is administrative.

**Guided review:** Enter or correct the document reference, check it, then verify the intended record by its ID. A candidate or suggested identifier is not a verification. If the selected record is wrong, clear the verification and save the draft, then check the correct ID. In shared mode Guided claims the revision being saved and obtains a new claim before checking the saved revision. If another reviewer takes that claim, Guided shows the conflict and offers a refresh.

Requiring a shipment ID for approval means every classified (non-unknown) document needs a nonblank value. Only workflows with `requireVerified` also need valid verification for every document before export or delivery. Guided reads `GET /api/references/packets/{packetId}/review?revision=N` to show the current checks and release decision. The history endpoint can still contain earlier matches that no longer authorize release.

## Server configuration

Configure `paprika:Connectors:<connector-id>` using the server configuration provider. Configure credentials through approved process-environment/secret tooling; do not put them in a workflow, browser form, repository or investigation notes. Example **non-secret** settings:

```json
{
  "paprika": {
    "Connectors": {
      "approved-inbox": { "Kind": "folderIntake", "Root": "C:/approved-paperwork/inbox" },
      "approved-outbox": { "Kind": "folderExport", "Root": "C:/approved-paperwork/outbox" },
      "approved-lookup": { "Kind": "httpLookup", "Endpoint": "https://approved.example.invalid/reference-lookup" },
      "approved-delivery": { "Kind": "httpDelivery", "Endpoint": "https://approved.example.invalid/delivery", "SupportsIdempotency": true }
    }
  }
}
```

An optional `BearerToken` is read only when sending a request. Catalog responses return IDs/kinds only: no root, URL or credential. Configured HTTPS URLs are limited to 2,048 characters, cannot contain userinfo/fragments, and are not taken from request bodies. HTTP is permitted only for loopback test services. Redirects, cookies and proxies are disabled. Restrict configuration access and network egress to approved services. Endpoint/root changes invalidate queued jobs via a non-secret destination binding hash; credential rotation does not change delivery identity.

## Microsoft Graph shared mailbox intake

[Configure a read-only mailbox, sync a folder and review receipts](graph-mailbox.md). This connector is disabled by default. It uses a server-selected published workflow and requires human review before release.

## Explicit folder intake

In **References and connections → Configured connectors**, use the [folder scan](folder-scans.md) under the intended inbox. Choose the published default, an exact published version or a saved simulation draft before starting. Only the draft creates test runs. Resume the same scan to work through more files, filter for errors and retry unavailable inputs. A packet ID means intake accepted the file, not that review or delivery succeeded. Keep intake and export roots separate so an export cannot become new input.

### One-shot import for existing clients

`POST /api/connectors/{id}/import` takes `{ workflowId?, workflowVersion?, testRun?, workflowRevision? }`. Send `{}` for the published default or specify `workflowId` and `workflowVersion` together for a published version. For a saved simulation draft, send all four fields, for example `{ "workflowId": "paperwork", "workflowVersion": 2, "testRun": true, "workflowRevision": 3 }`. Only draft previews accept a revision. Repeating the same file and selection returns the original packet as `duplicate` even after a draft edit. New files require the current revision.

This compatibility call reads only the configured root (no request path, no recursion), examines at most 101 files and imports at most 100. Repeating it does not advance a scan cursor. Each supported file has a 20 MiB raw limit and goes through normal [packet validation](api.md#file-limits-and-retries). Reparse roots/ancestors and reparse files are rejected. Imports copy accepted original bytes into packet storage and reuse the normal `Store.Accept`/processing pipeline. Content/name/workflow-selection fingerprints provide durable intake deduplication. Inputs are not moved or deleted. Invalid files produce a rejected item; successful items return packet IDs.

## Actual delivery and receipts

Select the packet and check its revision and destination before choosing **Queue real delivery of current approved revision**. This can write a real ZIP even when classification used Simulation. Refresh the ledger and inspect the matching job's history before retrying. If a retry is already scheduled, allow the worker to run. For a failed job, check the destination and approval first. If the outcome is unclear, reconcile the original delivery with the receiver rather than sending another copy. Older jobs may lack historical events; missing history does not mean nothing was sent.

Use the [delivery history guide](delivery-history.md) to interpret events and decide when to retry or record a receipt. See the [history API](api.md#connector-operations) for paging through events. A retry is a new attempt at the same delivery, not a new approval or a business receipt.

`POST /api/connectors/{id}/packets/{packetId}/deliveries` takes `{ packetId, revision }`. Only the exact currently approved revision can be queued; test runs cannot use actual delivery. `requireVerified` additionally requires current reference verification. ZIP bytes, content SHA-256, workflow hash, destination binding hash and a stable idempotency key are committed together to `connector_jobs` in `jobs.sqlite`. Connector IDs are case-insensitive: `output` and `Output` return the same job and key for that packet revision, even after restart. Existing jobs keep their original ID spelling and destination binding. If older installations already recorded multiple keys differing only in connector ID casing, queueing, dispatch and retry for that combination stop. Check the ledger and receiver for prior deliveries before reconciling; Paprika does not merge or delete those records. Payloads are bounded to 50 MiB.

`ConnectorWorker` recovers queued jobs automatically. A SQLite write transaction serializes attempts and prevents approval/revision changes through the bounded external side effect. If the process stops after a receiver accepts but before the ledger commits, the same bytes/key are replayed. HTTP delivery therefore requires an explicitly configured receiver that honors `Idempotency-Key`. Set `SupportsIdempotency` to JSON `true` or a case-insensitive string `"true"` before queueing and keep the setting unchanged for dispatch. Missing, false or invalid values are refused; exactly-once behavior cannot be promised without that receiver contract. Folder delivery writes a temporary file in the destination, flushes it and atomically renames it. Replayed existing final files must match length/hash. Existing different output is never overwritten.

HTTP delivery POSTs `application/zip` with `Idempotency-Key` and `X-Content-SHA256`. Any 2xx acknowledges **transport only**; bounded response bodies are discarded, never interpreted as business acceptance. Lookup POSTs `{ reference }` and expects an array of `{ reference, recordId, label }`, maximum 100 matches/256 KiB. Delivery response limit is 64 KiB. Neither follows redirects. A single 20-second deadline covers sending the request, receiving headers and reading the bounded body. A delivery timeout counts as a transient failure, not a transport acknowledgement. Shutdown cancellation leaves the attempt uncommitted. Both paths preserve the original bytes and key for replay. A lookup timeout makes the check unavailable. No real downstream behavior or receipt format is inferred.

When the workflow configures extraction, consume the final approved values from [`fields.json`](approved-fields.md) inside the ZIP. Retries use the original queued ZIP and do not regenerate this projection.

Transient delivery failures retry with bounded backoff, up to five attempts. Approval/configuration/content conflicts become failed jobs. `POST /api/connectors/deliveries/{id}/retry` retries failed jobs using original bytes/key after checking approval again. `GET /api/connectors/deliveries?packetId=...` lists the ledger. These operational/global routes remain administrative by default.

Business acknowledgement is independent: `POST /api/connectors/deliveries/{id}/receipt` takes `{ businessStatus: "accepted" | "rejected", receiptId }`. An operator records an independently obtained business receipt only after transport ACK. The recorded receipt is immutable and attributed to the server-resolved actor. This is not an automatic receiver callback or proof that a downstream business system accepted the ZIP contents.

## Integration

- Register `AddReferencePlatform()` and `AddConnectorPlatform()`; map `MapReferencePlatform()` and `MapConnectorPlatform()`. `ReferencePanelComponent` accepts `packetId` and `revision` and emits `refreshed`; without a packet it manages global datasets/connectors.
- Run `ReferenceService.ProcessAsync` after assembly and identifier extraction, before saving. Inside the review transaction, `ReferenceService.OnReview` carries verification only for the same workflow hash, document ID/type, ordered pages and business reference.
- `ReferencePolicies.Validate(policy)` checks shape; its transactional overload checks the dataset version/hash. `Freeze` returns a detached policy or throws `WorkflowException`. Use the supplied transaction; `Initialize(connection, transaction?)` supports startup.
- Register retention participants for owned tables. Delivery jobs, external copies and intake idempotency keys block privacy purge pending reconciliation.
