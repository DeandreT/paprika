# Share a review revision

Open **Menu → Platform tools / sign in → Team access and tasks** or visit `/?queue=reviews` on the web app. Each task has a **View review** link. Copy its address or open it in a new tab. The link identifies one packet and the packet revision the task covers:

```text
/?review=<packet-id>&revision=<packet-revision>
```

Use the packet’s 32 lowercase hexadecimal ID and positive revision, not the task ID or the task revision that changes with a lease. Share only with intended reviewers. The address can appear in browser history and server logs. It carries no access grant, reviewer identity or claim. Never add a sign-in token to it.

## Try it locally

1. [Start the web app and API](development.md#run-in-separate-terminals) in local mode. Choose **Try demo packet** and wait for review.
2. Open the task list, choose **View review**, and reload. The same revision opens. No claim, release, approval or reopen is submitted. The usual [operations queue](operations-platform.md) synchronizes tasks and expires old leases on reads.
3. Select a page in a multi-page document. In **Move page to document**, choose **New document** to split, or another document to merge. Each original page must occur exactly once. **Save draft** closes the task for that revision and leaves the new revision awaiting review.
4. Follow **Open current review** deliberately. Check the grouping and select **Approve packet**. **Back to review queue** shows the completed tasks. Approval is separate from downstream release or delivery.

## Access and recovery

- If the workflow checks references, select a page and use **Check reference** for that saved document. Inspect the matching records before choosing **Verify record**. Saving changed references requires opening the new revision. Approval alone does not satisfy required verification.
- In shared mode, sign in normally at the link. Reloading or signing in keeps the target. Workflow permissions still apply. Viewers cannot edit. Reviewers must **Claim** before editing; **Renew lease** extends an owned claim without discarding a draft, including an open field correction. Renew before expiry; wait for any active save to finish first. Local mode retains its normal optional claims.
- If the claim expires or the revision changes, copy unsaved edits before refreshing. Check the latest status and claim again if appropriate. The app does not retry a save or advance to another task automatically.
- An archived, missing or unauthorized packet may return the same unavailable message so that a link cannot reveal whether a packet exists. A closed task is not reopened by visiting the link. A stale link offers a separate link only if the packet has a newer revision awaiting review.
- To correct an approved packet, select it in the advanced workspace, open Team access and tasks, and explicitly open a review task. Saving a correction clears approval. The new revision needs a separate review and approval. Completing a queue task alone is not packet approval.

## Download an approved revision

An approved revision can still need reference verification. In an explicitly reopened linked review, check the selected document’s reference and verify the matching record for each document. In Advanced, use **References and connections**. If another reviewer verified the records, choose **Refresh release checks**. Downloads become available on the same revision without approving again.

In a linked review and in the Guided and Advanced workspaces, PDF and ZIP links include `?revision=<packet-revision>`. If someone saves a correction, the old links return `409 Conflict` even if a merge removed the document. Reload the review, check the current packet and use its new links after approval. A URL without `revision` requests the current eligible output, not a historical copy.

## Focused checks

Run `dotnet test server.Tests --filter FullyQualifiedName~OperationsPlatformTests` from the repository root. With both local servers running and [browser prerequisites installed](development.md#run-checks), run `bun run test reviewer-links.spec.ts` from `tests/`. Browser checks create synthetic packets; the sign-in view uses a simulated session while the shared authorization checks in `OperationsApiTests` use the server.
