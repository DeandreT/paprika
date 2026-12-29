# Processor submissions (v1)

Use these endpoints to submit one ordered packet and check its persisted state. The same client can [replay events](processor-events.md) and [retrieve released documents](processor-results.md) for its own submissions. Machine access doesn't grant entry to the human queue, original downloads, review actions or the general export API.

## Try it locally

From the repository root with the .NET 10 SDK:

```sh
dotnet test server.Tests/paprika.Tests.csproj --filter FullyQualifiedName~ProcessorSubmissionTests
```

The tests create temporary simulation data, generate credentials in memory and submit three generated PNGs. For a single end-to-end example, filter on `RegisteredJourneyFromRetryThroughClaimedCorrectionAndRelease`. It publishes a simulation workflow, repeats a submission, then uses a separate reviewer to claim the task, hold the packet, correct the page order, resolve the hold and approve. The caller replays events and downloads the PDF twice. A subsequent correction invalidates the link. No live provider or permanent configuration is needed.

## Configure a client

The server must run in **shared** Operations mode. Local mode trusts local human requests and is not an isolation boundary. Don't expose it to machine clients. Configure a separate human reviewer with access to the target workflow. In server configuration set:

| Setting | Value |
| --- | --- |
| `paprika:Operations:Mode` | `shared` |
| `paprika:Processor:Enabled` | `true` (off by default) |
| `paprika:Processor:Clients:0:Id` | A unique stable client ID, e.g. `source-a` |
| `paprika:Processor:Clients:0:Workflows:0` | Exact published workflow ID from the catalog, e.g. `page-review` if configured |
| `paprika:Processor:Clients:0:Token` | A unique random token from protected runtime configuration, 32–512 visible ASCII characters excluding comma |

For an offline setup use `paprika:Mode=simulation`, a fresh `paprika:DataDirectory` and loopback hosting. Configure a [separate reviewer](operations-platform.md) with `paprika:Operations:Users:0:Name=reviewer`, `Roles:0=reviewer`, `Workflows:0` matching the machine's workflow ID and a different `Token` from protected configuration under that same user entry. Use a published simulation workflow with manual review. Optionally [enable clarification holds](clarifications.md) on a new workflow version.

Restart after configuration changes. Use a different indexed entry per client. Keep IDs stable through token rotation and never reassign them: the ID owns the submission history. Use distinct tokens from Operations users, TLS outside loopback and a confidential caller. Don't put tokens in URLs, logs, examples, workflow definitions or browser code. Authentication uses the `Processor` scheme in the HTTP `Authorization` header on every call, not a session cookie or Operations bearer token.

## Submit

`POST /api/processor/v1/submissions` as `multipart/form-data`. Include `X-paprika: 1` and one `Idempotency-Key` header, e.g. `scan-17`. Choose a unique opaque key for each intended occurrence, not each transmission. Keys are case sensitive, 1–128 visible ASCII characters excluding comma and whitespace. Keep keys, display names and optional context free of secrets.

| Part | Example | Rules |
| --- | --- | --- |
| `workflowId` | `page-review` | Exact allowlisted ID; no implicit default |
| `workflowVersion` | `1` | Positive integer, published version only |
| `context` | `series-1` | Optional, one opaque string of 1–2048 UTF-8 bytes without control characters. Compared exactly, not interpreted, echoed or passed to processing. |
| `files` | `sheet.png` | One part per original, repeated in order. Equal names and bytes are allowed. |

Only these parts are accepted. Use normal packet formats (PDF, PNG, JPEG, DOCX, XLSX or ZIP) and limits: 1–50 originals, 25 MiB raw, 26 MiB request, 250 review pages. Office inputs require the existing local renderer. Intake validates the whole packet before acceptance. The selected workflow supplies processing settings and existing approval policies. No client-selected provider, draft preview or approval override is available.

## Read and reconcile

`GET /api/processor/v1/submissions/{packetId}` returns the same response shape as a successful POST (HTTP 200):

- `packetId`, `occurrenceKey`, `workflowId`, `workflowVersion`, `createdAt` identify the accepted run.
- `originals` is an ordered array of `{ occurrence, attachmentId, name, sizeBytes, sha256 }`. Each original has a one-based ordinal and distinct immutable ID. Names are basenames. ZIP entries and rendered pages don't replace the originals.
- `status` and `revision` are current packet values, not an approval or downstream delivery guarantee. Poll with backoff. `reviewUrl` is a root-relative human link only during review (`/?review={packetId}&revision={revision}`). It grants no access; the reviewer must sign in separately and satisfy the normal claim and revision checks. See [reviewer links](reviewer-links.md) for browser support.

After a timeout, lost acknowledgement or transient failure, repeat **the same POST with the same key**, even after restart. The client/key reservation commits with the packet and queue entry. Matching retries return the original identifiers and current state; a different workflow, version, context, ordered basename or byte sequence conflicts (409). Other clients have separate key spaces. A validation failure doesn't consume a fresh key. Use a new key only for a distinct intended submission.

Missing or invalid machine authentication returns 401 when enabled. An unauthorized workflow or missing POST marker returns 403. Disabled/local processor routes and unknown, out-of-scope or archived lookups return 404. Invalid input can return 400, 413 or 415; an unavailable workflow may return 404 or 409. Retry transient server failures with the original key, not a replacement. Archive prevents replay; permanent deletion follows normal retention checks and erases submission metadata, leaving only a digest of the client/key pair to prevent accidental recreation. A retired key returns 409. Treat the digest as pseudonymous data and use high-entropy keys.
