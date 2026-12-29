# Quality routing, independent QA and local text training

Manual approval is the default. To automate a subset of packets, train a local multinomial Naive Bayes **text** classifier, evaluate it on independent data, then apply a workflow policy with independent QA. Training does not read images.

## Policy

Example conservative draft settings:

```json
{"mode":"manual","autoApprove":false,"threshold":0.95,"sampleRate":0.1,"sampleSeed":"quality-v1","minimumHeldOut":50,"maximumErrorUpperBound":0.1,"syntheticEvaluation":false,"requireIndependentReviewer":true}
```

`selective` mode lists page/document issues rather than making every raw score authoritative. Enabling `autoApprove` additionally requires:

1. A server-approved embedded model trained exclusively on declared real examples.
2. Held-out evaluation with at least `minimumHeldOut` threshold-qualified examples, a Wilson 95% error upper bound at or below `maximumErrorUpperBound`, and exactly the evaluated routing threshold. This is an aggregate validation gate, not an assertion that individual scores are calibrated probabilities.
3. Independent QA with nonzero sampling and a separate reviewer.
4. Actual matching model checkpoints for every current page, adequate text, known types, complete page membership and no unresolved validation issues.
5. Deterministic `separate` or complete `fixed` splitting. Text classification evaluation does not establish probabilistic document-boundary accuracy.
6. An operational packet, not a test/demo run or deliberate synthetic-evaluation policy. Synthetic artifacts cannot enable automated approval.

Authorized real paperwork processed in Simulation with a trained model can pass these gates. Raw simulation rules cannot. Synthetic evaluation remains manual and cannot authorize operational delivery.

## Choose a training dataset

In **Platform tools → Quality and training**, open **Quality, independent QA and trained text models**. Choose an existing classifier dataset or create one. Import a JSON array of labeled examples into that selection, inspect its members, then choose **Train and evaluate**. Use at least two labels with distinct text. Workflow attachment and publication are separate actions.

Example IDs are immutable **within** a dataset. Identical reimports are safe; conflicting content fails the batch. Other datasets can use the same IDs or texts with different labels. Only the selected dataset is deduplicated, evaluated and trained. The reserved **Legacy** dataset (`default`) holds pre-upgrade examples and is the target of the original routes.

Names are unique ignoring case. On `409` for an existing name or stale rename, refresh the list; repeating a completed rename succeeds. Retraining the same contents, name and threshold creates a new record with the same artifact hash.

Artifacts retain the training-time dataset ID and name. `datasetExampleCount` and `datasetSnapshotHash` cover **all** members, IDs and provenance; `datasetHash` covers unique labeled texts used for splitting. Later imports or renames cannot change an artifact. Older artifacts lack the new provenance fields. See the [training API](api.md#local-page-type-classifier-datasets).

### Collect human-approved page labels

Choose a **review collection** on the saved draft. Its ID is frozen at publication, independently of the training dataset. Renames cannot redirect labels; empty or unknown IDs are rejected. Only human approvals contribute labels. Test/demo ancestry stays synthetic even on live reprocessing. Listing, exporting and training treat older examples with missing or cyclic ancestry as synthetic.

Without a target, workflows with no model, a historical model or a Legacy model collect into Legacy; workflows with a **named** dataset model collect **nothing**. Collecting labels does not retrain or publish a model or change an accepted packet.

## Data, evaluation and approval

### Review predictions as teacher labels

Select a dataset and open **Create candidate labels from predictions**. Choose a source packet in the inbox, then import its saved predictions. Repeat for other runs you want to compare. This reads existing evidence only; opening the queue, importing, reviewing, training and downloading never dispatch another provider request. Local mode uses the local administrator; in shared mode these operations require administrator access.

The review queue shows the original proposed type, source file and page, packet/revision, text, provider, requested model and reported model when recorded. New captures bind the provider response to the page **before** a trained classifier or recognition override can change the displayed type. An older completed live snapshot can supply an unattributed proposal when no overlay obscured it. If an overlay was used and its original provider prediction cannot be recovered, that page is skipped. Simulation rules, demo labels and later packet-review edits do not supply teacher predictions.

Disagreements come first. Independently recorded teachers are compared only across different packet runs with matching source bytes, page number, current and previous page text, released taxonomy, instructions and test/source status. A second run of the same teacher, a matching file name or similar text is insufficient. Two different providers, or distinct **reported** models from the same provider, can support a comparison. Legacy evidence lacking the comparison key stays unpaired. Filter by comparison or review status, sample an agreement, or inspect any row's text and all proposals.

Stage **Accept** with an allowed proposed type, **Correct** with another type from the original taxonomy, or **Reject** without a label. `unknown` is reviewable but cannot become the training target. Save up to 100 decisions together. The server checks the evidence membership and review version of every row in one transaction; on conflict refresh before submitting again. Adding new evidence to a reviewed group makes it pending until reviewed again. Edits replace that group's current decision; repeated import does not add votes or examples.

Only accepted or corrected decisions enter the selected dataset's next fit or export. They stay separate from immutable labeled imports, including when the reviewer corrects the teacher. Saving a review does not train, approve or publish a model. Model source dependencies remain attached to all contributing packets even if the label is subsequently changed or rejected. An archived packet is excluded from future candidate reads, fits and downloads; a physical purge removes packet-bound observations and any dependent review, subject to the existing retention checks.

### Portable reviewed-label export

**Download JSON with training text** saves a UTF-8 `application/json` attachment locally. It contains source text and reviewer provenance. There is no external trainer URL, upload, or automatic model import. Example reader for a local trainer:

```python
import json
from pathlib import Path

data = json.loads(Path("paprika-default-reviewed.json").read_text(encoding="utf-8"))
assert data["format"] == "paprika.reviewed-page-labels.v1"
train = [(r["example"]["text"], r["example"]["label"])
         for r in data["examples"] if r["split"] == "train"]
held_out = [r for r in data["examples"] if r["split"] == "held-out"]
```

- `dataset` contains the selected ID and current name. `examples[]` contains manual labeled members and reviewed teachers. `example` has `id`, `text`, `label`, `synthetic`, `provenance` and optional source/approval fields. `origin` is `labeled-example` or `reviewed-teacher`. For a teacher, `teacherReview` preserves the original proposals (`predictions[]`), source hashes, identifiers, attribution, reviewer, reviewed label, decision, version and time. `example.label` is the reviewer's target. A missing reported `model` stays null even when `requestedModel` is known. A teacher-derived example cannot be re-imported under its `teacher:` ID as independent ground truth.
- `groupId` and `split` are the partition the local fit uses. With teacher inputs, whole related source groups (including all contributing packets, file hashes and detected near-copies) stay together. Teacher-linked groups are never independent evaluation data, even if an independently supplied label is preferred for an overlapping page. Only `train` is fit data; only `held-out` is an independent evaluation representative. `held-out-related` is withheld, without another vote. `duplicate`, `superseded` and `conflict` rows are available for provenance, never for fitting; resolve conflicts before training. Do not pool splits across separate exports or assume differently worded sources are independent without checking their origin.
- `fieldFeedback[]` is **separate evidence**, never a page-type target. It includes explicit field corrections tied to grounded suggestions on reviewed candidate page versions. Each record identifies the packet, document, synthetic status, extraction definition/version/hash, field and kind. `suggestion` retains provider/model attribution, answer key, original value and quote, and verbatim source evidence (page ID, UTF-16 offset and length, text and full-page text hash). `review` retains the actor, timestamp, revision, prior/result run IDs, category, submitted value and effective `before`/`after` values and spans. Only the latest explicit wrong-selection or transcription can carry a normalized `extractionTarget`. A business omission, an uncategorized edit or a superseded edit has **no target property**. Ungrounded, unreviewed or unverifiable suggestions are not extraction targets. Paprika does not fit a field-value model from this file.

The format can represent an empty dataset or a dataset too small to evaluate. Exporting is not an accuracy claim.

Example imports accept `{ examples: [{ id, text, label, synthetic, provenance, packetId?, revision? }] }`. Synthetic defaults true. Only mark examples real when they are authorized independently labeled paperwork. Declared provenance is not independent proof of dataset suitability. Dataset coverage, drift and business acceptance remain responsibilities of the workflow owner.

Training accepts `{ name, threshold }`. Each normalized identical-text group occurs on only one side of a deterministic per-label 80/20 split. Conflicting labels for identical text in this dataset are rejected. Labels with fewer than five distinct texts have no test allocation. Only known predictions with a finite score at or above the routing threshold count toward the sample, accuracy and error bound. An `unknown` prediction always needs review, even at high confidence. A known prediction on a page labeled `unknown` counts as an error. Zero qualifying predictions means `not evaluated`, with no accuracy or bound. A smaller sample than the policy minimum cannot enable automation. The model is trained on the training split only; it is not silently refit on held-out data after evaluation. A trained model does not update accepted packets.

`POST /api/training/models/{id}/approve` accepts `{ hash }` and records the server-resolved approver. Synthetic or unevaluated artifacts cannot be approved. Approval is separate from meeting a particular quality policy's minimum samples/error bound. `POST /api/training/freeze` embeds the exact retained artifact; `POST /api/quality/validate` validates/freeze-checks a proposed policy/model pair. GET examples/models is administrative because text and token weights can contain sensitive business information.

**Upgrading a model trained with `unknown`:** Older evaluations may include predictions that always go to review. Existing frozen models still work for manual classification, but those with `unknown` in `labels` and no `evaluation.routableOnly: true` cannot authorize automated approval. For an otherwise valid published workflow, both default and explicit intake keep the original frozen model, policy and workflow hash. If that policy enabled automated approval, new and in-flight packets that reach routing go to human review with a retraining notice. Existing approvals are unchanged.

Use **New version** or **Clone** to create an editable draft. The copy keeps the affected model but switches off `autoApprove`. You can publish it for manual approval, or train again on the selected dataset, verify the new sample and error bound, approve the new hash, attach that model to the draft and re-enable automation. Publish the draft and select it as the default or update the version selected at intake. Publishing alone does not redirect older selections. Models without an `unknown` label need no migration: they only return `unknown` at score zero.

Set mode, threshold, sampling, evaluation and reviewer controls on the saved draft. JSON editing is optional; publish from the workflow manager.

## Compare model performance

Under **Platform tools → Quality and training**, expand **Model performance**. Choose a retained model version, then optionally **Compare with** a second version. **Refresh results** reloads operational evidence. Local mode uses the local administrator; shared mode requires administrator access. Viewing a report does not upload documents, contact a provider, train, approve or publish anything.

### Held-out evaluation

New fits retain counts from the same independent held-out representatives and predictions used during training. Each representative counts once. Related withheld pages, duplicates and teacher-linked examples do not supply extra votes. Read the two samples separately:

- **All held-out accuracy** is exact type matches / all held-out pages, including `unknown`. In the confusion matrix, rows are actual labels and columns are predictions. The diagonal counts matches. Per-type recall is matches / actual pages of that type; precision is matches / predictions of that type. For more than 16 types, the table lists only observed pairs.
- **Eligible held-out pages** is known predictions meeting the evaluated threshold / all held-out pages. It measures page coverage, not packet approval. Eligible accuracy and the Wilson error bound use only that subset. For example, if none of six predictions qualifies, coverage is 0/6 and eligible accuracy is unavailable, not 0%.

An empty denominator has no rate. Fewer than 30 evaluated pages triggers a caution, not a new approval rule. Inspect individual type counts even for a large sample. Synthetic data, changed thresholds and different or missing dataset snapshots limit comparisons. The two reports are not a paired experiment or a forecast. Historical versions show their recorded evaluation only when detailed counts are absent. Paprika never reconstructs them from a changed dataset. Legacy evaluations that may count `unknown` require retraining for automation.

### Operational outcomes

Each report checks up to the last 50 packet records inserted for that model ID, before exclusions. Runs count separately, including reprocessing. Archived and purged packets contribute no outcomes. Test/demo ancestry and synthetic evaluation policies are excluded. Missing, cyclic or unresolved ancestry beyond 32 records, unfinished runs, ambiguous original snapshots and missing or mismatched checkpoints cannot establish model attribution. The original completed snapshot must match the model ID and hash and every saved page prediction. A synthetic-trained model is identified separately from whether the packet was a test.

- **Automatic routes** counts original automatic decisions / verified routing decisions where automation was enabled. Disabled policies and missing decisions are separate. Later approvals and QA reopens do not change the original route.
- **Type corrections** counts distinct pages whose assigned document type changed during a saved human review / distinct pages in those human-reviewed packets, once per run. A human approval with unchanged types adds reviewed pages but no corrections. Repeated edits count once. Regrouping without a type change, field edits, automatic approvals and QA verdicts are not type corrections. A missing before/after revision, missing human attribution or more than 20 review actions excludes the packet from this rate. Review activity is not independent ground truth.

`GET /api/training/models/{id}/performance` returns aggregate counts, version and cohort identifiers, type labels and evaluation metadata, never documents, token weights, field values or reviewer identities. `heldOut: null` means unavailable; `heldOut.total: 0` means the fit had no held-out pages. Each sparse `cells` entry contains `actual`, `predicted`, `count` and the `eligible` subset. `outcomes` is computed from retained evidence at read time. Identical artifact hashes can belong to different model records; their runs are not pooled.

## Independent QA

Sampling hashes the configured seed, workflow hash and packet ID into a stable uniform fraction. It is independent of classification confidence and review routing. Each sampled approved revision has a separate immutable packet snapshot and revision-checked QA result. Default policy prohibits the primary reviewer from completing their own QA task. Automated primary actor is `automation`.

`GET /api/quality/packets/{packetId}` returns the latest routing result and QA snapshots. `GET /api/quality/qa?packetId=...` lists authorized samples. `POST /api/quality/qa/{id}/complete` accepts `{ revision, verdict: "pass"|"fail", note }`; actor comes only from server identity. A failed sample reopens only the exact currently approved packet revision, saving its old snapshot first. Later packet revisions are not overwritten. QA cannot retract bytes already delivered; existing immutable artifacts remain historical evidence.

Routing results can be recomputed for the same processing revision; QA snapshots and completed results cannot be overwritten. The processing caller must serialize packet finalization with the existing coordinator and ensure no delivery races ahead of a required QA gate. Sampling is monitoring, not mandatory pre-delivery QA for every packet.

## Storage and retention

Owned tables in `jobs.sqlite`: `quality_decisions`, `quality_qa`, `training_datasets`, `training_examples`, `training_models`, `training_model_performance`, `training_predictions`. New held-out aggregates are stored with their model ID and hash in the training transaction, outside the frozen payload. No artifact or workflow hash changes are required. `QualityRetentionParticipant` registers them for retention. Packet-bound routing/QA/checkpoints and untrained examples can be purged transactionally. If retained models coexist with examples linked to a packet, physical purge is conservatively blocked: trained token weights and frozen model snapshots require privacy review, not merely deleting original text. Global models/examples without packet links remain separate explicitly managed records. No background deletion is enabled.

## Integration

- Register `AddQualityPlatform()`, map `MapQualityPlatform()` and initialize `QualityStore` before catalog writes. `QualityPanelComponent` accepts `packetId` and `revision`, emits `refreshed` and supports global actions without a packet.
- In the catalog transaction, use `QualityPolicy.Validate`, `TrainingPlatform.Validate`, `TrainingPlatform.Freeze` and `QualityValidation.Validate`. Freeze the retained ID, hash, parameters, evaluation and **server** approval in `TrainingModelRef`; runtime uses that verified snapshot. Preserve null capabilities and historical hashes.
- After reading and classifying pages, call `TrainingStore.Apply` before assembly. It checkpoints the replacement types/scores, removing obsolete heuristic warnings but retaining missing-text warnings.
- After extraction, references and flow validation, pass all unresolved blockers to `QualityStore.Route`. Apply its `AutoApprove` decision and call `OnProcessed` inside packet finalization to persist routing and sample the approved snapshot. `OnReview` records eligible human labels and samples QA inside the review transaction using the server actor.
