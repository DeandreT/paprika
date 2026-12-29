# Resume a configured folder import

In **Advanced workspace → Platform tools → References and connections → Configured connectors**, find the `folderIntake` connector. In shared mode this is an administrator operation. The server chooses the approved absolute root. The browser never supplies a path. Use a trusted, access-controlled staging folder separate from application data and exports. Give the service read access and arrange for producers to publish completed, stable files, not write in place.

1. Choose the workflow and **Start folder scan**. This lists files; it does not import them. One scan is active per configured connector, shared by operators. Other operators can see names and results.
2. Check the totals and choose **Import next batch**. Repeat until **remaining** is zero. Each press attempts at most 100 pending files. A 30-second cooperative budget can stop a batch sooner. Slow filesystem calls or a commit can outlast the budget. There is no watcher, scheduled import or automatic retry.
3. **Refresh scan** after disconnecting, restarting or seeing a conflict. A lost response does not mean the packets failed. Look at the saved results before continuing. **Show issues only** filters to unavailable, changed and rejected files. Pages contain at most 50 rows.
4. Restore missing files or access, then **Retry unavailable**. This checks up to 100 unavailable files, prioritizing those attempted least often. Rejected files need correction; ordinary packet validation still applies, including a 20 MiB raw limit per folder file. Files added or changed since observation need a new scan. Unsupported extensions are counted but skipped. See [packet limits](api.md#file-limits-and-retries).
5. Inspect unresolved files before **Finish scan**. Confirming discards the detailed manifest including pending work. It keeps summary counts and the workflow choice until the next scan. **Rescan folder** creates a fresh list. Neither finishing nor rescanning removes originals, undoes imports, or releases packets. Normal review and export controls apply.

## Workflow and duplicate behavior

- **Published default** stores an empty selection. Each newly accepted packet uses the published default at its own acceptance, which may change between files. An existing match keeps its original workflow even if the default changed.
- **Exact published version** takes a workflow ID and version, not a revision. Use this for a consistent workflow across batches.
- **Exact simulation draft** requires a saved simulation workflow ID, version and revision. It creates test runs. A changed draft cannot silently replace the selected revision. Finish and start another scan to choose a new revision.

The existing `POST /api/connectors/{id}/import` remains a separate single-request API with its original array response. Both paths use the same packet intake and key format: connector ID, file name, hash of the actual staged bytes, and workflow request. Use the configured spelling of the ID for legacy callers; scans normalize casing to that spelling. Earlier `/import` calls using different capitalization have distinct keys and are **not automatically deduplicated** by scans. Check those earlier imports before starting a batch. A rename, different bytes or different workflow selection can produce a new packet. A duplicate points to the previous packet, not a second import.

## Observation and recovery boundaries

Start observes top-level files in ordinal name order, not a live directory offset. Subdirectories are not scanned. More than 10,000 top-level entries (including directories and unsupported files), timeout or incomplete enumeration aborts observation before acceptance. File links are not imported; linked roots or ancestors are refused. If the configured folder is offline or the same connector ID points somewhere else, refresh the scan. Only the saved totals and scan tokens remain visible. Imports and retries are blocked. Restore the original binding and access to resume, or choose **Finish scan** and confirm to clear the old list. Finishing only updates the ledger. Once a valid root is available, check the workflow choice and start a separate scan. A removed connector ID must be configured again as folder intake before its scan can be managed.

This is an observed manifest, not an atomic filesystem snapshot. Length and last-write time are checked at processing and after staging, not a hash of each file at start. A replacement preserving both can appear unchanged. Avoid concurrent file replacement and untrusted writers. Only staged content determines idempotency. Missing files are retryable; if restored with different metadata they need a rescan.

The local application database holds the active file names, metadata, outcomes and recovery identifiers. Treat that database and its backups as sensitive. Each attempted row is checkpointed; the staged key and candidate packet ID allow recovery against the intake receipt even if the source disappears after commit. Finished scans drop the row details, not the existing packet and intake retention records. Use local storage supporting exclusive file locks for the application data directory.

## API

`GET /api/connectors/{id}/folder-scan?page=1&errorsOnly=false` returns `scanId`, `generation`, `active`, `selection`, `counts`, `page`, `matches` and `results`. Pages are 1-based (1–200). Counts always cover the whole scan: `total` is the sum of `remaining` (pending), `unavailable`, `changed`, `rejected`, `unsupported`, `duplicate` and `imported`. Each row gives `ordinal`, `name`, `status`, `packetId` and `error`. When `blockedReason` explains why an active scan cannot continue, `selection` and rows are hidden; the current tokens still work with `finish`. A finished scan has no rows.

For a rejected ZIP, **Show issues only** lists up to three failed entries by their 1-based position in the archive directory, including directory entries when counting positions. It shows how many other issues were omitted. Check these positions in the original archive, fix the files and rescan. Member paths, worksheet names and exception details are not stored in these messages. Unknown validation errors use general guidance instead.

`POST` to the same path with JSON and the normal `X-paprika: 1` header. Echo **both** tokens from GET or the last response. For example, the first scan can use:

```json
{"action":"start","scanId":null,"generation":0,"selection":{"workflowId":"general-logistics","workflowVersion":1}}
```

Only `start` accepts `selection`. Omit it for default, or include `testRun:true` and `workflowRevision` alongside ID and version for a draft. Subsequent actions are `next`, `retryUnavailable` and `finish`. Each returns the same status shape with the first unfiltered page. `finish` is explicit even with unresolved files. To rescan, use `start` with the finished scan's tokens. While a batch holds the connector lock, even a status GET can return **409 Conflict** rather than expose partial results with a usable token. On a busy or stale request, wait for the current operation to stop, then **Refresh scan** (GET). Review the latest counts and issues before explicitly confirming finish with the fresh tokens. A cancelled or disconnected batch can advance the generation and leave both saved outcomes and pending files. Do not blindly repeat a POST.
