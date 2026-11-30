# Deployment acceptance criteria

A [local package check](development.md#check-a-release) exercises Paprika on synthetic data. Before using a workflow on operational paperwork, agree on these criteria with the people who own intake, review and delivery:

1. **Scope.** Identify the owner, intake channels, document types (including signed BOL versus POD), required fields, splitting rules and existing responsibilities. Record which uncertain results need human review.
2. **Quality.** Set error, review-rate, turnaround and cost limits. [Evaluate held-out, independently labeled paperwork](evaluation.md) from the intended sources, including poor scans, with the approved providers.
3. **Handoff.** Verify authentication, field mapping, idempotent replay and business acknowledgement with the consuming system. A downloaded ZIP or HTTP `2xx` alone does not confirm that the receiver saved the right data. The [receiving example](approved-fields.md#verify-the-synthetic-handoff) illustrates the distinction.
4. **Operations.** Confirm workload and volume, hosting, tenant boundaries, workflow roles, retention and [recovery](recovery.md). Assign responsibility for queue failures, data access and restore checks.
5. **Cutover.** Define how to reconcile a pilot, who accepts it and who can authorize rollout, fallback or retirement of the previous workflow.
