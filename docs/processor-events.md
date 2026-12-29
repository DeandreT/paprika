# Processor events and optional notifications (v1)

Use the event log to resume after a disconnect or reconcile an uncertain callback. These are **packet state changes**, not business receipts. Neither an event nor an HTTP acknowledgement grants approval, confirms downstream processing or replaces a current revision check.

## Run locally

From the repository root with the .NET 10 SDK:

```sh
dotnet test server.Tests/paprika.Tests.csproj --filter FullyQualifiedName~ProcessorEventTests
```

The tests use temporary SQLite storage, simulation mode, a controllable clock and an in-memory HTTP receiver. They need no live endpoint. The receiver accepts an event, loses the acknowledgement and recognizes the same ID after a retry.

## Follow one submission

Use the machine authorization and `packetId` from [processor submissions](processor-submissions.md). For a new submission, start at zero:

```text
GET /api/processor/v1/submissions/{packetId}/events?after=0&limit=50
```

`after` is an exclusive, nonnegative **packet-local** sequence. `limit` defaults to 50, range 1–100. A response might start with:

```json
{
  "items": [
    {
      "event": {
        "eventId": "0123456789abcdef0123456789abcdef:1",
        "packetId": "0123456789abcdef0123456789abcdef",
        "sequence": 1,
        "revision": 1,
        "kind": "accepted",
        "status": "queued",
        "stage": null,
        "occurredAt": "2026-01-01T12:00:00+00:00",
        "reviewUrl": null
      },
      "delivery": "off",
      "attempts": 0
    }
  ],
  "nextAfter": 1,
  "hasMore": false
}
```

Persist `nextAfter` only after consuming the page. Read again immediately if `hasMore`, otherwise poll later with backoff. Empty pages preserve the supplied cursor. Sort by sequence, not timestamps or revision. Delivery status can change without advancing the cursor; reread the page to reconcile it.

- `accepted` commits with the packet. Repeating the original submission does not append another acceptance. Only submissions accepted with this feature record history. There is no retrospective reconstruction. If you disable the processor API, existing submissions still record review edits for replay when you re-enable it. Callback delivery pauses while the API is disabled.
- `progress` includes processing transitions such as `reading`, `classifying` or `simulating`. Unchanged checkpoints don't add events. A `failed` attempt may be `requeued`.
- `reviewRequired`, `corrected`, `held` and `resolved` identify review revisions. `reviewUrl` is a [human link](reviewer-links.md) to that revision, never a credential. Only the decision revisions emit `held` and `resolved`. Editing pages or references during a hold emits `corrected` and leaves the hold in place. Resolution still requires a separate approval before release. A correction can invalidate prior approval.
- `approved` or `cancelled` describes that packet revision. Recheck the current submission before acting on any historical notice.

Invalid paging returns 400. Machine authentication, owner and current workflow access are required. Missing authentication returns 401 when enabled. Out-of-scope, unknown, archived and disabled submissions return 404. A live notification lease blocks archive. Archived work is excluded from delivery; authorized permanent purge removes all event and retry rows, even with notifications disabled.

## Opt in to callbacks

Polling requires no callback configuration. To notify one client, configure the following **server-side** before submission and restart. The client cannot supply an endpoint or a secret.

| Setting | Value |
| --- | --- |
| `paprika:Processor:NotificationsEnabled` | `true` (default off) |
| `paprika:Processor:Clients:0:NotificationConnector` | `events` for the intended submitting client |
| `paprika:Connectors:events:Kind` | `processorNotification` |
| `paprika:Connectors:events:Endpoint` | Approved HTTPS receiver URL, no user info, fragment or query. HTTP only for loopback tests. |
| `paprika:Connectors:events:SupportsIdempotency` | `true` after verifying receiver deduplication |
| `paprika:Connectors:events:BearerToken` | Optional separate receiver credential from protected runtime configuration |

Use an endpoint dedicated to the intended recipient. Redirects, proxies and cookies are disabled. Connector identity and destination are pinned at acceptance; credentials are read at send time. Turning notifications on does not enroll past polling-only submissions. Turning them off pauses delivery. Restoring settings and restarting resumes eligible pending attempts. A missing or changed binding, revoked scope or invalid connector fails closed. Restore the original configuration before retrying. If no valid destination was pinned, use polling instead.

The receiver gets an HTTP POST containing just the `event` object above and `Idempotency-Key` equal to `eventId`. No originals, OCR, context, names, raw errors, review reasons or receiver response bodies enter the event log. Atomically record the ID with the receiver's work and return 2xx for both new and already accepted IDs. Delivery can repeat or arrive out of order. Fill gaps using the cursor API.

`delivery` is `off`, `pending`, `sending`, `delivered` or `failed`. The worker takes the oldest eligible event first so new submissions cannot crowd out due retries or expired leases. It reserves an attempt with a 60-second lease before sending (20-second transport timeout). An interrupted attempt can resume after lease expiry. Network errors, timeouts, 408, 429 and 5xx retry after 5, 10, 20 and 40 seconds, up to five attempts per cycle. Other non-2xx responses fail immediately. These outcomes do not alter the packet.

After resolving a failure, the owning client can send `POST /api/processor/v1/submissions/{packetId}/events/{sequence}/retry` with `X-paprika: 1` and no body. A 202 queues a fresh attempt cycle for the **same event ID and original destination**. A missing or non-failed sequence on an accessible packet returns 409. Confirm delivery by rereading from `after=sequence-1`; the receiver may already have accepted a timed-out request.
