# Use the packet API

Start the [development API](development.md#run-in-separate-terminals) or the [packaged app](packaging.md), then open [the API docs](http://127.0.0.1:5080/docs) on the API server. The page shows operations, parameters, schemas and file types from the running server. In [shared mode](operations-platform.md), sign in to Paprika before opening the docs.

To use an OpenAPI client, import `/openapi/v1.json` from the same server. The server generates this OpenAPI 3.0 document from its routes and public DTOs.

For packet API writes, send `X-paprika: 1`. This is a request marker, not authentication. The legacy `X-PaperworkClassifier: 1` is also accepted. [Shared mode](operations-platform.md) additionally requires an authenticated identity with access to the workflow.

## Upload, review and download

The packet response exposes a read-only `workflowSha256`, the digest of the entire frozen workflow. Match it to `workflowSha256` on the extraction run when evaluating initial predictions. `workflow.hash` is the catalog identity and is not interchangeable with this digest.

1. `POST /api/packets` as `multipart/form-data` with one `files` part per PDF, PNG, JPEG, ZIP, DOCX or XLSX attachment. Supply an `Idempotency-Key` and reuse it for the same upload if the response is lost. The response contains the queued packet.
2. Poll `GET /api/packets/{id}` until processing completes. Use the returned revision and page IDs for review.
3. `PUT /api/packets/{id}/review` to save or approve. Send the current revision and assign every page to exactly one nonempty document. If approval returns `409` with `reason: "extractionIncomplete"` and the submitted `revision`, the changes rolled back. Save the grouping as a draft, correct the required fields and approve again. For other conflicts, reload the packet before deciding whether to resubmit. Editing an approved packet clears approval; approve the new revision separately.
4. After approval and any configured release checks, `GET /api/packets/{id}/export` for a ZIP containing document PDFs and the JSON manifest, or `GET /api/packets/{id}/documents/{documentId}/download` for one PDF. When the workflow configures extraction, read [`fields.json`](approved-fields.md) for the final approved field values.

The packet API uses the same operations as [guided classification](classification-guide.md).

### File limits and retries

- Submit at most 50 files and 25 MiB of original bytes. Multipart framing has its own 26 MiB request limit. Images may contain at most 80 megapixels and PDFs must be readable without a password.
- ZIP entries follow central-directory order. A packet may include at most 250 entries, including directory entries, across its ZIP attachments. Each file entry must be a supported PDF, image or Office document. Duplicate paths and identical files are separate occurrences. Nested ZIPs, archive links, unsafe paths, encrypted entries, split ZIPs and ZIP64 are rejected.
- The packet may contain at most 250 reviewable pages, and an individual expanded or rendered review file at most 64 MiB. A shared 100 MiB expansion budget covers ZIP file bytes, inspected Office package parts and rendered PDFs. Multipart reading and normalization each have a two-minute deadline. Archive reads and local conversion check the deadline during processing; in-process PDF and image validation check it between files.
- Office rendering requires [a configured local LibreOffice installation](office-intake.md). A supported `.docx` becomes PDF pages in print order. A supported `.xlsx` is rendered in visible worksheet tab order, with its original tab numbers preserved.

An incomplete multipart submission is rejected as a unit. The `files` in an intake error identify each available original occurrence, with `entries` for inspected ZIPs. `validatedNotAccepted` means the input was usable but nothing was queued. `notChecked` means the request stopped before validation reached it. A whole-request rejection, such as an oversized multipart body, may not have a parsed file list. `413` identifies a size or count limit; `503` indicates a local processing or storage problem. If the same packet includes both invalid and temporarily unavailable files, the `400` response identifies both problems individually. Configured folder intake treats each file as its own submission and returns that file's outcome, including ZIP entry failures.

For an accepted request, reusing its key with the same names, bytes, order and workflow selection returns the existing packet without converting it again. Changed bytes or selection conflict with an accepted key (`409`). A rejected attempt creates no packet or key binding. After a lost response, keep retrying the same submission and key until the earlier attempt is reconciled: a retry that fails before lookup says nothing about that earlier attempt. If storage fails at commit and its outcome cannot be checked, `accepted` is `null`.

### Trace and retrieve source files

`attachments` describe the unchanged submissions, in upload order, with their SHA-256 hashes and download URLs. `reviewSources` describes the PDFs and images used for review. A source's `origin` identifies its attachment occurrence and, when applicable, the ZIP entry occurrence, path and SHA-256 or the worksheet ordinal, name and renderer. `/api/packets/{id}/sources/{sourceId}` serves the previewable bytes; the attachment `downloadUrl` serves the exact submitted bytes. Existing native-file packets continue to serve their originals from their source URLs.

Each review page and approved manifest page retains `sourceId`, `sourceName` and one-based `pageNumber` within the reviewable source. `origin.originalPageNumber` gives the page in a native PDF or image, including an archive member. `origin.renderedPageNumber` gives the page in an Office render, within the individual worksheet for spreadsheets. Office documents do not have a separate native PDF page number. The approved manifest lists original attachments and source hashes so a page can be traced even after it is regrouped.

## Operator worklist

Use `GET /api/operations-platform/worklist?view=active&sort=priority&page=1&pageSize=20` for a page of tasks visible to the signed-in user. Views: `active`, `history`, `mine`, `available`, `overdue`, `clarification`. Filter by `workflow`, `documentType` or `owner`, or sort by `deadline`. Use `items`, `total`, `counts` and the returned filter choices to build a [team worklist](operations-platform.md). Listing tasks does not claim them.

## Connector operations

Use `GET /api/connectors/` for configured IDs. Supply IDs, never paths or destinations. In shared mode, use an administrator for scan and ledger operations. Send `X-paprika: 1` on writes.

- `GET /api/connectors/{id}/folder-scan?page=1&errorsOnly=false` reads a page of up to 50 outcomes. `POST` to the same path with `{action, scanId, generation, selection?}`. Use `start` to list files with an optional workflow selection. Omit the selection for `next` (process a batch), `retryUnavailable` or `finish` (discard remaining work and individual results, retaining counts). Echo the current scan ID and generation (initially `null` and `0`). Even a read can return `409` while another operation holds the scan lock. After a conflict or lost response, wait and reload before acting. If `blockedReason` reports an unavailable or changed root, only counts and scan tokens remain visible. Restore the original root to resume, or explicitly `finish` with the current tokens. See [folder scans](folder-scans.md). The one-shot `POST /api/connectors/{id}/import` remains available.
- `GET /api/connectors/deliveries?packetId=...` lists delivery jobs. For one job, `GET /api/connectors/deliveries/{id}/history?limit=25` returns `delivery`, newest-first `events`, `nextBefore`, `legacy` and `nextAttemptAt`. Use `limit` from 1 to 100. Pass `nextBefore` as the exclusive `before` sequence for older events; stop when null. Do not infer business acceptance from a transport acknowledgement. See [delivery event types and legacy history](delivery-history.md#reading-history-by-api) and [queueing, retries and receipts](connectors-platform.md#actual-delivery-and-receipts).

## Local page-type classifier datasets

Training administration requires administrator access in shared mode. Use `GET /api/training/datasets` to list `{id, name}` pairs. Create a collection with `POST /api/training/datasets` and `{"name":"Synthetic invoices"}`. Use its returned **ID**, not the display name, in subsequent URLs.

| Operation | Route | Request |
| --- | --- | --- |
| List manually labeled members (IDs, labels and synthetic flags) | `GET /api/training/datasets/{datasetId}/examples/summary` | |
| List manually labeled members, including text | `GET /api/training/datasets/{datasetId}/examples` | |
| Import immutable members | `POST /api/training/datasets/{datasetId}/examples` | `{"examples":[{"id":"sample-1","text":"Synthetic invoice payment due","label":"invoice","synthetic":true,"provenance":"Handwritten test fixture"}]}` |
| Train and evaluate on these members | `POST /api/training/datasets/{datasetId}/models` | `{"name":"Invoice desk model","threshold":0.95}` |
| Rename a named dataset | `PUT /api/training/datasets/{datasetId}` | `{"expectedName":"Synthetic invoices","name":"Invoice desk examples"}` |
| Import original saved provider decisions as candidates | `POST /api/training/datasets/{datasetId}/candidates/import` | `{"packetIds":["<packet-id>"]}` |
| Inspect candidate groups, text, teacher evidence and latest review | `GET /api/training/datasets/{datasetId}/candidates` | |
| Save a batch of candidate decisions | `POST /api/training/datasets/{datasetId}/candidates/review` | `{"decisions":[{"id":"<candidate-id>","version":"<from GET>","decision":"accepted","label":"invoice"}]}` |
| Download reviewed examples, including training text | `GET /api/training/datasets/{datasetId}/export` | JSON attachment, [format and split rules](quality-platform.md#portable-reviewed-label-export) |
| List retained models across datasets | `GET /api/training/models` | |
| Read one model's evaluation, held-out counts when available and observed outcomes | `GET /api/training/models/{id}/performance` | Use the retained model ID, not the dataset ID. |

The dataset ID belongs in the URL. A `datasetId` query parameter, a conflicting ID in an import/train request, or an unknown target fails the request. Omit the dataset path **only** for the original `GET/POST /api/training/examples` and `POST /api/training/models` compatibility operations: these always target the collection with ID `default` (display name **Legacy**). An import into another dataset never becomes a legacy example.

Model responses include the dataset at training time in `artifact.dataset`; a pre-dataset artifact lacks that property and belongs to Legacy. For workflow review collection, set `workflow.capabilities.reviewCollection` on a draft to `{"datasetId":"<target ID>"}`. See [Quality and local training](quality-platform.md#choose-a-training-dataset) for review defaults, provenance and publication.
