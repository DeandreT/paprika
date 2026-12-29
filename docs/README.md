# paprika documentation

## Get running

Start with the [Windows source launcher](../README.md#first-run-on-windows) or [run the API and client in separate terminals](development.md#run-in-separate-terminals). To run a single-process installation, use the [Windows package](packaging.md) or the [Linux container](container.md).

## Process paperwork

For reviewers: [upload, review, approve and export a packet](classification-guide.md). During review you can [correct a field against its source](extraction-platform.md#review-a-field), [check a shipment or business reference](classification-guide.md#check-a-reference), or [move pages between documents](classification-guide.md#reorganize-pages).

[Share an exact review revision](reviewer-links.md) or [put a packet on hold for clarification](clarifications.md).

## Configure a workflow

- [Define document types and splitting rules](workflows.md), preview a draft and publish it. For Live processing, [choose the page reader and classifier](providers.md).
- [Extract fields and tables, apply visual templates or configure outputs](extraction-platform.md). For independent QA or trained classification, [choose a dataset and review policy](quality-platform.md).
- [Group separate submissions into cases](flows-platform.md#cases) or [define a flow](flows-platform.md#typed-flow-definitions) that runs configured steps on a packet.

## Integrate a client

- [Submit a packet as a scoped machine client](processor-submissions.md), [replay status events or configure notifications](processor-events.md) and [retrieve approved results](processor-results.md).
- [Use the packet API and OpenAPI](api.md) for upload, polling, review and download. To manage workflow definitions, use the [catalog API](workflows-contract.md#catalog).
- [Import attachments from a Microsoft 365 shared mailbox](graph-mailbox.md), check sync progress and reconcile repeated files.
- [Configure reference lookups, folder imports and deliveries](connectors-platform.md). When receiving an approved ZIP, [read the field contract and try the synthetic handoff](approved-fields.md).
- [Implement the self-hosted classifier HTTP contract](providers.md#version-1-http-contract) to serve page predictions from your own model.

## Operate and maintain

- [Configure shared access, reviewer claims and retention](operations-platform.md). For pending or failed work, [inspect durable jobs and replay eligible failures](wolverine.md#failures-and-replay).
- [Choose filesystem or Azure Blob storage](storage.md) and [back up and restore both packet data and artifacts](recovery.md).
- [Upgrade a legacy installation](recovery.md#upgrade-from-paperworkclassifier) or [install and roll back a PDF preview renderer](preview-engine.md).

## Develop and evaluate

- [Compare two runs on one fixed offline batch](paired-evaluation.md).
- [Packet processing diagram: from intake to approved output](workflows-contract.md#packet-processing-path). Follow the server calls, queues and saved revisions through review, download and connector delivery.
- [Implement a workflow capability](platform-contract.md) alongside the frozen workflow, packet state, authorization and retention contracts.
- [Build, format and test](development.md), [check a packaged release](development.md#check-a-release), or [prepare a source release](development.md#prepare-a-source-release).
- [Measure predictions against independent labels](evaluation.md), [compare two systems on the same files](compare-packets.md), or [run the synthetic classification benchmark](evaluation.md#synthetic-regression-suite).

## Release evidence

See the [deployment acceptance criteria](requirements.md). For results tied to a specific release, see the [platform verification record](platform-verification.md) or the [earlier workflow release record](completion.md).
