# Read processor results (v1)

A result is a **complete replacement set** for one [submission](processor-submissions.md), not a stream of document edits. Only the submitting machine client with current access to that workflow can read it. Use the same `Processor` authorization header on every request, including downloads. Links contain no credentials. They don't grant browser access, review rights, original downloads, packet history or a ZIP export.

## Try it locally

From the repository root with the .NET 10 SDK:

```sh
dotnet test server.Tests/paprika.Tests.csproj --filter FullyQualifiedName~ProcessorResultTests
```

These tests seed synthetic submissions in temporary storage and call the registered result routes. Two identical images start as separate cards. A review merges them in reverse order, invalidating approval. After reapproval the new set contains one PDF with two distinct input occurrences. No live service is needed.

## Reconcile a submission

1. Read `GET /api/processor/v1/submissions/{packetId}`. A notification is a reason to check, not permission to release data.
2. Use its `revision` in `GET /api/processor/v1/submissions/{packetId}/results/{revision}`. Check `state` even on HTTP 200.
3. Only for `approved`, fetch each `documents[].pdfUrl` with GET on the same server. Stage the set under `(packetId, revision, resultId)`. Recheck the result before publishing. Replace the prior set together, removing documents no longer present. Don't append or match by filename, page hash, document ID alone or array position across revisions.

| State | Meaning and recovery |
| --- | --- |
| `current` | Queued or processing. Poll with backoff. |
| `blocked` | Review or release checks are outstanding. An approved packet can still be blocked by extraction or required verification. Wait for the normal workflow. |
| `failed` | Failed or cancelled. Check submission status; the result API doesn't retry or disclose diagnostics. |
| `superseded` | HTTP 409. The revision or projected result no longer matches. Discard partial downloads and restart at the receipt. |
| `approved` | HTTP 200. This is the authoritative document set at the time of the read. |

The response has `packetId`, current `revision`, `state`, `resultId` and `documents`. Only approved responses have a result ID and nonempty documents. A download returns `application/pdf` or an error, never a newer revision's bytes. Loss of approval or a release block on a download returns 409. Missing authentication returns 401 when enabled. Disabled routes, missing or archived packets, out-of-scope callers and unknown document ordinals return 404. On storage failure (503), retry the same link with backoff; don't fall back to a preview. If the source is unavailable on the first download, no export receipt is recorded. Once storage recovers, the same link works if the result is still eligible.

## What the set contains

- `documentId`, `type`, `typeName` and `typeVersion` identify each reviewed group and its pinned workflow type. A reviewer can reuse a group ID while changing its pages.
- `pages` is in PDF order. Join `attachmentId` and `attachmentOccurrence` to the receipt's originals. `pageId`, `sourceId` and `pageNumber` identify the normalized source page. `memberOccurrence` and `worksheetOrdinal` distinguish archive members and sheets where applicable. `originalPageNumber` or `renderedPageNumber` distinguishes native and rendered pages. Member paths, OCR text, review notes and provider details aren't returned.
- `fields` is empty by default. Set `paprika:Processor:Clients:0:ResultFields:0` to an exact configured extraction field name such as `color`. Add indexed entries for more names. This allowlist applies across that client's workflows; use separate clients for different scopes. Only matching fields from the current approved export are projected as `{ name, kind, value, status }`. Values are normalized strings or null, not raw evidence. For example: `{"name":"color","kind":"text","value":"Green","status":"corrected"}`. Field filtering does **not** redact the visible pages of a PDF.
- `pdfUrl` includes the revision, result ID and one-based document position. Follow the returned URL rather than constructing it.

The result ID binds the packet revision, workflow hash and visible document projection. A changed visible field can invalidate old links even without a revision increment. It isn't a PDF checksum. Reads check current approval and release evidence even for stored PDFs. Downloads reuse the same integrity-checked document receipts as approved exports; a replay returns the same bytes or fails. No separate machine archive is created. Existing retention rules apply. Archive stops access; purge removes retained artifacts under normal retention checks. Revocation can't recall bytes already delivered, so consumers must reconcile later changes and apply their own retention policy.
