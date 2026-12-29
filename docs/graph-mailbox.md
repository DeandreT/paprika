# Import attachments from a Microsoft 365 shared mailbox

Paprika reads one folder through Microsoft Graph. It doesn't mark mail read, move it, delete it or send replies. Intake is **off by default**. The first sync includes existing mail, even read messages. Start with a dedicated folder containing only paperwork you intend to process. For a trial without a mailbox, [run the offline checks](#check-the-integration-offline).

## Prepare the workflow and mailbox

1. [Publish a workflow](workflows.md) with proof of delivery (`pod`), bill of lading (`bol`), `invoice` and `unknown`. Choose the reader, classifier and any [fields to extract](extraction-platform.md). For load matching, enable shipment identifiers and [pin a reference dataset or configure an HTTP lookup](connectors-platform.md#immutable-local-reference-data). Use `identifierKinds: ["shipment"]`, `requireVerified: true` and `autoVerify: false` in the reference policy for manual verification before release. Record the published workflow ID and version.
2. Have an administrator register a single-tenant app for [app-only access](https://learn.microsoft.com/en-us/graph/auth-v2-service) in the Microsoft public cloud. Register its service principal in Exchange Online and scope **Application Mail.Read** to just the shared mailbox using [Exchange application RBAC](https://learn.microsoft.com/en-us/exchange/permissions-exo/application-rbac). Verify the mailbox is in scope and an unrelated mailbox is out of scope. Check Entra grants separately: permissions add together, so an unrestricted Entra grant defeats that scope. No write or send permission is needed. `Mail.ReadBasic.All` can't read file contents; `Mail.Read.Shared` is delegated. Selecting a folder in Paprika isn't a permission boundary.
3. Get the shared mailbox's **user object ID** and the exact **mailFolder ID** from Graph. Keep the folder ID's case. Don't rely on a UPN or a name like `inbox`: if Graph substitutes another ID in a continuation link, Paprika stops rather than following it. Quoted and slash keys for the same IDs are accepted.

## Enable the server connector

Replace the fictional values in this non-secret server configuration. The mailbox, folder and workflow are never supplied by the sync caller.

```json
{
  "paprika": {
    "Connectors": {
      "paperwork": {
        "Kind": "graphMailbox",
        "Enabled": true,
        "IncludeHistory": true,
        "TenantId": "11111111-1111-1111-1111-111111111111",
        "ClientId": "22222222-2222-2222-2222-222222222222",
        "Mailbox": "33333333-3333-3333-3333-333333333333",
        "Folder": "AAMkAGZpY3Rpb25hbA==",
        "WorkflowId": "freight-documents",
        "WorkflowVersion": 1
      }
    }
  }
}
```

Use the application (client) ID for `ClientId`. Inject `paprika__Connectors__paperwork__ClientSecret` into the API process from a secret manager. Keep the value out of files, command lines, workflows and logs. Protect the server's ASP.NET Core Data Protection keys and preserve them across restarts alongside [store backups](recovery.md). Restart with the settings applied. Both flags must be true; `IncludeHistory: false` isn't a start-from-now mode.

## Sync and inspect progress

In [shared mode](operations-platform.md#access-rules), connector actions and status require `administrator`. Use the [API](api.md) with `X-paprika: 1` on writes. The mailbox POSTs take no body. There is no built-in poller.

1. `GET /api/connectors/paperwork/status` shows `new` before the first run. This checks settings, not Graph access.
2. `POST /api/connectors/paperwork/sync` starts or resumes one [folder delta](https://learn.microsoft.com/en-us/graph/delta-query-messages) page. Repeat while `state` is `more`, even after an empty page. `PageSize` limits messages per call (default 10, range 1–50). `pendingMessages` counts unfinished messages on the staged page, not the whole backlog.
3. `current` means the round finished, not that every attachment succeeded. Schedule the same POST externally for subsequent changes, one call at a time. Inspect `state`, `failure`, `updatedAt` and `receipts` even on HTTP 200. Status returns up to 50 newest receipts; for older ones append `?before=` followed by the smallest returned `sequence`.

### Recover a stalled sync

Paths below are relative to `/api/connectors/paperwork`. After interruption, check status and resume `more` with POST `/sync`. The cursor advances only after the page finishes. If the source is busy (409), let the active run finish.

- `waiting`: wait until `notBefore` before POST `/sync` or `/retry`. Throttling waits at least 60 seconds, other transient failures at least 30 seconds. Manual retry can't bypass a wait.
- `recoveryRequired: true`: the provider's wait couldn't be represented as a deadline. Confirm it's safe to resume. After any `notBefore`, POST `/recover-wait/{acknowledgementId}` using the current `recoveryId`. An early or stale decision returns 409. This only clears the hold locally; it doesn't call Graph or change the sync state. Then POST `/retry` for `blocked` or `/resync` for `resyncRequired`.
- `blocked`: correct the cause, then POST `/retry`. Check credentials and scope for `AccessDenied`, server settings for `Configuration`, the published version for `WorkflowUnavailable`, and canonical IDs and provider responses for `InvalidResponse`. Graph metadata pages are limited to 4 MiB (`TooLarge`) and attachment listings to 1,024 pages per message. Restore the original keys for `CheckpointProtection`.
- `resyncRequired`: POST `/resync` to restart folder history after cursor expiry, then continue with `/sync`. Existing receipts remain. Don't delete checkpoints or change IDs to force a retry.

### Locate missing or rejected mail

An administrator can resolve protected IDs locally without calling Graph. Use `GET /pending/{pendingEventId}/locator` with the current status ID, or `GET /receipts/{sequence}/locator` for a completed event, including rejected or acknowledged missing mail. Both return `Cache-Control: no-store`. Match `messageId` and the `attachmentIds` map (attachment key to observed Graph ID) against the mailbox. Check `missingAttachmentKeys` for known gaps. Keep raw IDs out of logs, reports and ordinary packet output. Stale pending events and receipts tied to archived packets return 404.

A `removed` event can mean moved or deleted; it doesn't retract a packet. For `NotFound`, check the folder, message and files. Paprika saves newly observed attachment IDs as it pages. If a complete retry listing omits one, the message stays pending rather than silently importing a subset. Restore access and POST `/retry` first.

If loss is unavoidable, recheck status and the pending locator. POST `/acknowledge-missing/{acknowledgementId}` with the current **`missingAcknowledgementId`**, not `pendingMessageKey` or `pendingEventId`. This skips the **whole unfinished message event**, records `missingAcknowledged` and resumes the page. The ID is single-use; retry invalidates the old evidence even for the same message. On 409 refresh status and reconcile again.

## Reconcile attachments and repeated mail

New eligible files from one message go into one packet in Graph attachment ID order. Check each attachment outcome, even on `imported` receipts. If a file fails validation, Paprika checks the remaining files again in order without counting the rejected file against packet limits. For example, a ZIP containing a valid 250-page PDF and an unsupported text file is rejected as a whole, but later PDFs can still be imported. This check reuses downloaded bytes and doesn't reset download limits. With no accepted files, look for `ignored` or `rejected`.

- `inline` skips embedded images and other inline parts. `nonDocument` skips attached items and references. Only PDF, PNG, JPEG, ZIP, DOCX and XLSX files are eligible; other formats are `unsupported`. Empty or invalid files can be `rejected`. [Normal packet limits](api.md#file-limits-and-retries) apply, including 250 pages and local Office rendering requirements.
- A **current listing** over 500 distinct attachment IDs, including inline parts, records `attachmentOverflow` and skips the message without a partial import.
- Across interrupted listings and restarts, the protected locator retains the first 1,000 distinct attachment IDs for a pending event. Further observations beyond that bound leave the event blocked with `NotFound` even if the current listing fits. In either overflow case, `evidenceTruncated: true` means the administrator must treat the locator as incomplete. Reconcile against the mailbox before acknowledging any loss or requesting a resend.
- Optional limits are positive integers and default to their maxima. `MaxAttachments` counts up to 50 **download attempts** per message pass, not successful files. A metadata skip costs no attempt; a refusal based on download headers costs one attempt but no body bytes.
- `MaxAttachmentBytes` and `MaxMessageBytes` each default to 26,214,400 bytes (25 MiB). The message budget counts file bytes read, even for rejected or oversized streams, including the extra byte used to detect overflow. `tooLarge` flags the file cap; `limit` flags exhausted attempts or insufficient message budget.

With packet read access, use `GET /api/packets/{packetId}/mailbox-source`. Match `sourceKey`, `messageKey` and `attachmentKey` to the receipt and `attachmentId` to the packet's original filename, SHA-256 and review pages. `recordedAt` is intake time. The keys are hashes; ordinary receipts don't expose Graph IDs, sender or body.

Paprika requests [immutable IDs](https://learn.microsoft.com/en-us/graph/outlook-immutable-id). Replay skips recorded attachment occurrences, including skips and rejections. Submit corrected files as new attachments. Later additions can create another packet. Matching is scoped to tenant, mailbox and folder, not connector name or workflow. Changing source IDs starts separate history.

- **Forward:** identical bytes on another message create a new occurrence. Compare `duplicateOfPacketId` with the first packet and check prior deliveries before approving another copy.
- **Reprocess:** POST `/api/packets/{packetId}/reprocess` with the current `revision` to start a linked run from stored originals, not a mailbox reread. The new run still requires review and retains the original receipt and audit warnings for possible forwards or excluded files (`limit`, `tooLarge`, `rejected`). The receipt's `packetId` identifies the original import, not the new run.
- **Hidden links:** status omits archived packet links. Packet source also hides links outside the reader's workflow access. A missing link doesn't clear a warning; reconcile before release. Receipts, protected locators and content hashes have no automatic expiry. Connector intake keys block permanent purge of the imported packet. [Archive](operations-platform.md) isn't erasure.

## Review and deliver

Open the receipt's `packetId` and [review the packet](classification-guide.md). Mail requires human review. Check page order, boundaries, invoice fields and load IDs against the originals. Keep uncertain matches in review; verify the intended record for **each** document, preserving leading zeros. In shared mode a permitted reviewer needs the current claim. Use the approved revision after all release checks.

- **Local simulator:** `POST /api/packets/{packetId}/deliveries` with `{ "revision": 3 }` (replace 3), then GET the same path to inspect the artifact.
- **Actual destination:** configure a separate `folderExport` or idempotent `httpDelivery` [connector](connectors-platform.md#actual-delivery-and-receipts). As administrator POST `/api/connectors/{destinationId}/packets/{packetId}/deliveries` with `{ "packetId": "<packetId>", "revision": 3 }`. Check `GET /api/connectors/deliveries?packetId={packetId}`. Even a test receiver gets real bytes. Test runs and synthetic reference evidence aren't eligible. Transport success isn't business acceptance.

## Check the integration offline

With [development prerequisites](development.md) and packages already restored, run from the repository root without Graph or provider credentials:

```sh
dotnet test server.Tests --no-restore --filter "FullyQualifiedName~GraphMailboxJourneyTests|FullyQualifiedName~GraphMailboxCoreTests|FullyQualifiedName~GraphMailboxHttpTransportTests"
```

- `GraphMailboxJourneyTests`: check POD/BOL reordering, ambiguous load verification, the approved simulator artifact, restart and forwarded copies. The invoice with shipment `000047` has zero matches (`notFound`): its business reference stays blank and review blocks export and delivery.
- `GraphMailboxCoreTests` includes [GraphMailboxRecoveryTests.cs](../server.Tests/GraphMailboxRecoveryTests.cs) as a partial class. Check access, interruption, waits, missing files, locators and reprocessing. `GraphMailboxHttpTransportTests` checks simulated Graph responses.

These checks don't establish live mailbox permissions, OCR or classifier accuracy, or delivery to a real receiver.
