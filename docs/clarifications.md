# Packet clarifications

A reviewer can pause a packet without changing a document just to signal a problem. A hold covers **the entire saved packet**, so moving pages, replacing a document or correcting a field cannot silently clear it. It is a manual control, not an automatic review requirement or a way to recall material already released.

## Enable and use

In a new workflow draft, select **Allow packet clarification holds** under **Processing capabilities**, or set `workflow.capabilities.clarifications` to `true` alongside any existing capabilities. Publish that version and select it for a new packet. The option defaults to off. Existing packets retain their frozen workflow; enabling the option does not change automatic approval policies. For a manual checkpoint, use a workflow that routes to review.

1. In **Advanced workspace** or a [focused review](reviewer-links.md), save any corrections. In shared mode, claim the current review task first.
2. Expand **Request clarification**, enter a short reason such as “Confirm the page order”, then choose **Place on hold**. The packet stays in `review` and any previous approval is invalidated. Approval, reprocessing and release are blocked. A queued delivery for an earlier revision cannot deliver that revision after the hold commits.
3. Reopen the current revision and claim its task if needed. Corrections remain available. After checking the evidence and saving any changes, enter a resolution and choose **Resolve clarification**. This records an answer, not an approval.
4. Review and approve the new revision separately. All existing extraction and reference requirements still apply. Queue a new delivery if needed.

While a reason or resolution is unsaved, submit it or choose **Cancel clarification draft** before making other changes. If a save fails, the text stays in the form. Copy it before leaving or refreshing if you want to keep it.

## Review contract

Use the normal reviewer session, not a processor principal. Send `PUT /api/packets/{id}/review` with `X-paprika: 1`, the current `revision`, unchanged `documents` from the packet, `approve: false` and one additional property:

```json
{ "clarification": { "action": "hold", "reason": "Confirm the page order" } }
```

Use `action: "resolve"` with a new reason to answer the pending question. Each decision increments the packet revision. The returned packet's `clarification.hold` and optional `clarification.resolution` include `reason`, `revision`, `actor` and `at`. The latest pair is visible to readers of the packet. Earlier decisions stay in saved revision snapshots; audit entries record the actions. Keep reasons to one nonblank line of at most 500 characters, without sensitive details. They follow the packet's retention policy.

Only one hold can be pending. Omit `clarification` for normal edits. Invalid reasons, combined edits or combined approvals are rejected. A stale revision, missing claim, conflicting decision or disabled policy returns 409. After an interrupted request, fetch the packet again and check the saved decision before acting. A closed [review link](reviewer-links.md) does not transfer a claim to the next revision.

## Reference evidence

`GET /api/references/packets/{packetId}/review?revision={revision}` returns the current verdict and results. A pending hold reports `releaseBlocker: "clarification"` even if all references are verified. `candidate` is a suggestion, `ambiguous` means multiple possibilities, `notFound` means no match, `unavailable` means the check could not establish a result, and `stale` indicates evidence that no longer applies. Only `verified` satisfies `reference.requireVerified`. Resolving a hold never selects a record. Check changed data again; only eligible unchanged verifications can carry forward. Synthetic evidence does not authorize real connector delivery.

## Local proof

From the repository root run `dotnet test server.Tests --filter FullyQualifiedName~ClarificationTests`. These tests exercise the shared review route, claim renewal across revisions, workflow isolation, invalid decisions, stale approval, queued folder delivery and required reference evidence without an external service.

For the browser proof, use [the local development setup](development.md#run-checks) with simulation, a fresh data directory and both servers running. From `tests/` run `bun run test clarifications.spec.ts platform-reference.spec.ts`. The tests publish synthetic workflows and upload generated PDFs. Check that a correction preserves the hold, resolution alone cannot export, and only fresh approval with the required evidence permits export.
