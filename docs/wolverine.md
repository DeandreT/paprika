# Wolverine durable messaging

The backend uses WolverineFx, its SQLite persistence and its Roslyn runtime compiler. Local queues need no separate broker or source-generation step.

## Responsibilities

Wolverine stores messages, retries and dead letters. Paprika owns packet state, originals, OCR checkpoints, review history, approvals, receipts and artifact hashes. The reviewer's inbox lists packets, not messages.

`DurableQueue` enlists `MessageContext` through `DatabaseEnvelopeTransaction`: the business row, generation and command envelope commit together in SQLite. A failed post-commit flush leaves recoverable work and accepted originals intact.

Replay claims the dead letter, resets the failed record and queues a new generation atomically. An old generation cannot execute new work; an interrupted archival cannot replay the claimed letter twice.

Processing, simulated delivery and approval continuation each have a local queue with one concurrent handler. Messages contain IDs; handlers reload state and skip obsolete or completed work. [Folder and HTTP deliveries](connectors-platform.md#actual-delivery-and-receipts) use a separate ledger.

`ContinuePlatformFlow` commits with approval and checks its generation and exact approved revision. A failed continuation leaves approval intact. Replay requires that same approved revision; it resets failed blocks and queues a new generation together. Stable output identities prevent duplicate artifacts. Retention distinguishes terminal records from pending envelopes, active work and replayable failures.

## Failures and replay

- Transient HTTP, I/O and timeout failures receive three scheduled retries after 1, 3 and 10 seconds (four business attempts total). Authentication and other permanent failures go directly to fault finalization. Pending retry messages survive restart.
- Exhausted messages remain in Wolverine's dead-letter storage for inspection and operator replay.
- Business rejection is terminal and does not become a transient transport retry.
- Cancellation and prior approvals are not bypassed by delayed or replayed messages.
- Delivery simulation includes `success`, `transient-once`, `transient-always` and `reject`. The repeated-failure scenario will exhaust again after replay; replay does not change its scenario.

Removing a pending envelope and recording its dead letter share a transaction. If storage fails, the envelope remains recoverable with a terminal-failure marker on the business checkpoint. Finalization retries every three seconds until storage recovers, without another provider call.

`GET /api/messaging` reports mode `durable-local`, processing/delivery/continuation queue counts and up to 100 eligible current-generation dead letters. Counts include ready, in-flight and scheduled inbox rows, excluding handled deduplication receipts. Pagination skips claimed/superseded letters before applying the result limit, then reconciles their deferred archival through Wolverine; stale entries cannot hide current failures. Each dead letter exposes its message ID/type, related packet/delivery IDs, failure timestamp and a safe reason. Continuation entries additionally identify the approved packet revision. Raw envelopes, document content, provider responses and exception stacks are not exposed.

`POST /api/messaging/deadletters/{id}/replay` requires `X-paprika: 1`. A successful response reports `queued`; missing entries return 404 and stale/in-flight/terminal conflicts return 409. The Angular operations panel provides refresh and replay controls. Its counts are snapshots, not a promise that work cannot change immediately afterward.

## Existing data and recovery

Startup imports legacy delivery records without replacing source files, approved history or ZIPs; subsequent starts must not duplicate them. Preserve the stopped data tree, including pending retries and dead letters. Follow the [backup, upgrade and rollback procedure](recovery.md) before changing versions.

## Repeatable checks

Use `scripts/verify.ps1` for backend tests and `scripts/acceptance.ps1 -PackageDirectory <release>` for browser/API retry and replay. The [isolated recovery checks](recovery.md#repeatable-isolated-verification) verify migration and a real pending retry across forced shutdown, restore and replay.

## Wolverine license notice

The MIT License (MIT)

Copyright (c) Jeremy D. Miller and Contributors.

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
