# Evaluating paprika

The synthetic demo verifies the workflow. Offline Simulation mode can exercise uploaded PDFs/images without provider access; its local text/rule results are not Jev or Azure OCR results. Neither mode measures provider accuracy. Keep simulation results separate from later live-provider evaluations.

## Sample set

Collect representative PDFs/images from approved sources. Confirm the document-type definitions with reviewers, especially signed BOL versus POD. Start with 100–200 packets if available; this is a useful PoC dataset, not statistical proof of production readiness.

Include multipage documents, adjacent documents of the same type, continuation pages, mixed shipments, poor scans, blank pages, unknown types, and interleaved pages. Separate tuning and evaluation by packet and business transaction to avoid putting near-duplicates in both sets.

Keep private paperwork outside the source tree and OneDrive execution directories. Do not commit sample customer documents.

## Ground truth

For each packet, a reviewer labels:

- Every source file and original page number.
- Ordered pages belonging to each document.
- Document type.
- Business reference, if known (automatic business matching is outside this PoC).
- For field evaluation, the expected scalar values or confirmed absences, labeled from the original pages.

Use original source pages for field labels. An approved manifest can help identify pages, but `fields.json` and correction history contain delivery decisions and must not be used as extraction truth.

## Measures

- **Classification:** precision/recall per document type, plus unknown-type handling.
- **Boundaries:** false splits and false merges; explicitly count adjacent same-type documents.
- **Reconstruction:** whole documents whose page membership and ordering are completely correct.
- **Extraction:** exact scalar-field values and missing/unexpected values on matched documents, alongside document and labeling coverage.
- **Review effort:** measure actual saved corrections and review time separately. A prediction mismatch is not a reviewer action.
- **Confidence:** compare observed correctness at confidence thresholds on held-out examples. Confidence is not a measured accuracy percentage.
- **Latency:** upload to review-ready, with OCR and classification stages separated when available.
- **Cost:** Azure pages billed plus Jev input/output tokens at the account's current rates. Do not use total packet latency as a billing estimate.

All PoC exports require manual approval. Use a separate offline analysis to estimate a possible future auto-approval policy; do not turn it on based only on synthetic examples or a small favorable sample.

## Provider comparison

Reuse cached OCR for repeat classification experiments. Record source hashes, taxonomy version, prompt version, resolved model name, provider settings, and evaluation-set version. Compare candidates against identical source pages and reviewer labels. Preserve previous predictions when reviewing or comparing results.

## Small offline scoring tool

Before making any reviewer edits, save `GET /api/packets/{id}` as a local `prediction.json`. The tool evaluates the **frozen proposed documents** in that snapshot; a snapshot taken after correction would measure the reviewer instead of the model. Capture it when status is `review`, before the first save. Keep OCR-bearing snapshots in your approved local evidence location, not this repository.

The scorer requires `status: "review"` and integer `revision: 1`; approved, corrected, processing and unverifiable snapshots are rejected. Source page numbers must be positive integers. These checks catch accidental reuse of reviewed output; they are not cryptographic proof of independent labels.

Workflow-aware snapshots retain `{ id, version, releaseId, releaseVersion, hash }` in the report, plus the boolean `testRun` marker. The hash identifies the frozen configuration and must be a 64-character SHA-256 hexadecimal value. Add that same five-field `workflow` object to ground truth to require an exact configuration match. Group results by configuration identity and separate draft tests from published runs; do not pool different workflow versions into an unexplained accuracy result. Older snapshots without this metadata remain supported with `workflow: null`.

Create independent `truth.json` labels using source IDs and original page numbers from the snapshot:

```json
{
  "packetId": "the-packet-id",
  "documents": [
    {
      "type": "bol",
      "pages": [
        { "sourceId": "the-source-id", "pageNumber": 1 },
        { "sourceId": "the-source-id", "pageNumber": 2 }
      ]
    }
  ]
}
```

Include every source page exactly once. Run:

```powershell
python scripts/evaluate.py C:/local-evidence/prediction.json C:/local-evidence/truth.json
```

The aggregate JSON includes page-type accuracy, per-type precision/recall, exact document reconstruction (including order), fully correct documents (including type), and missed/extra document starts. Null precision/recall means there are no applicable examples, not zero accuracy. Start counts are not a substitute for reconstruction metrics on interleaved documents. Without an extraction run, `extraction` is null. Without review history, `reviewWork` is null. The script does not measure confidence calibration, service cost or elapsed review time.

### Optional grouping labels

To measure proposed grouping, add `"businessReference": "SYNTHETIC-LOAD-1"` (or `null` for unassigned) to **every** ground-truth document. Partial grouping labels are rejected; when none are supplied the report's `grouping` is null. The report measures exact reference assignment per page and precision/recall of linked page pairs. Unassigned pages do not form one common group. Pair metrics measure group structure; exact reference accuracy separately detects a structurally correct group assigned to the wrong reference. Neither validates a reference against systems. Current simulation deliberately leaves business references for manual review, so zero proposed grouping is an expected limitation rather than evidence of automatic matching.

### Optional pre-review extraction

**Freeze two API responses before anyone saves a review or corrects a field.** Save the initial packet from `GET /api/packets/{id}`. From `GET /api/extraction/{id}`, save **one raw object** from `runs` for that packet, revision 1, and its configured extraction definition as `extraction-run.json`. The direct response to `POST /api/extraction/{id}/run` has the same shape if you deliberately run extraction before review. Never use approved `fields.json`, a correction response, a whole history response, or a mix of revisions as the prediction. Keep both captures local: OCR, values, and evidence can be private.

The scorer checks the packet ID, integer revision, and the **top-level `workflowSha256` on both captures**. The server computes this digest from the entire effective workflow using the extraction store's serializer. `workflow.hash` is a different hash; do not substitute it, copy a digest from the run onto an old snapshot, or hash a pretty-printed workflow yourself. The run must contain exactly the definition frozen in `workflow.capabilities.extraction` (including its field kinds and document scope); each result must cite that policy's `sha256`. Older packet responses without the server digest can still be used for classification/grouping. These checks establish consistency between trusted API captures, not tamper-proof evidence for edited files.

Add a `fields` object to the independently labeled documents in `truth.json`, using names from the frozen definition. For example, with the [receiving definition](examples/receiving-fields.json):

```json
{
  "packetId": "synthetic-packet",
  "documents": [{
    "type": "bol",
    "pages": [{"sourceId": "synthetic-source", "pageNumber": 1}],
    "fields": {
      "po": {"kind": "text", "value": "00003003"},
      "delivery_address": {"kind": "text", "value": null}
    }
  }]
}
```

Here the address was **checked and confirmed absent**. An omitted field such as `carrier` is **unlabeled** and cannot earn credit or count as an error. Leaving out `fields` means no scalar labels for that document. Each label needs a supported `kind` (`text`, `number`, `date`, `boolean`) and an explicit `value`. Use nonblank JSON strings in the expected output format, e.g. `"1234.50"`, `"2026-11-13"`, or `"false"`; do not use JSON numeric or boolean values. Matching is exact, without trimming, case folding or numeric conversion: `"00003003"` and `"3003"` differ. Labels on document types outside the definition's scope, unknown names, and duplicate JSON keys are rejected.

```powershell
python -B scripts/evaluate.py C:/local-evidence/prediction.json C:/local-evidence/truth.json --extraction-run C:/local-evidence/extraction-run.json
```

Read `extraction` in this order:

1. **Document coverage.** Only exact **ordered** source-page sequences with matching document type and applicable scope are eligible. `unmatchedExpectedDocuments` and `unmatchedProposedDocuments` count in-scope documents on each side of splits, merges or page-order errors; they do not count field misses. `matchedPagesButWrongTypeDocuments` counts exact sequences with a type error when either side is in scope. `proposedDocumentsWithoutResult` counts in-scope proposals with no result, even if the proposal was unmatched. An unchecked result (e.g. still waiting for AI) is not a prediction of absence.
2. **Field coverage and errors.** `byField` and `totals` count `expectedValue`, `expectedNull` and `unlabeled` on eligible document pairs. A supported but different label kind is `kindMismatch`, distinct from a wrong value. A compatible label without a document result is `unchecked`. A present result missing a field entry or its `value` member is malformed and rejected. Among evaluated labels, `correct` is an exact value or an explicit `missing` against expected null; `wrong` is a different populated value; `missing` is an explicit `missing` against an expected value; `unexpected` is a populated value against expected null. `unresolved` covers `ambiguous`, `invalid`, or an extracted blank and never earns correct-absence credit. `exactAccuracy` is `correct / evaluatedLabels`, including unresolved attempts in the denominator. It is null if there are no evaluated labels. Report coverage with this conditional accuracy.
3. **Run statuses and evidence.** `runStatusCounts` counts all raw scalar statuses, even on unmatched or unlabeled documents. Those totals need not equal `evaluatedLabels`. Only known pre-review statuses are accepted; any `corrected` value invalidates the run, including in unscored table cells. Each supplied span must match the original document page, UTF-16 offsets, exact text and UTF-8 page digest. An extracted scalar needs evidence that normalizes to its value. Table cells and grounding quality are not scored.
4. **Measured errors versus actual work.** `documentsWithMeasuredValueError` and `packetHasMeasuredValueError` only flag observed `wrong`, `missing`, or `unexpected` values. The packet flag is null without a resolved comparison. False means no such error was observed, not that all fields were checked or that the packet needed no review. The report includes configuration identity, schema field names, kinds and counts, not raw values, OCR or evidence.

### Optional actual field correction counts

After review, save the **complete** `GET /api/extraction/{id}` response as `history.json`, with both `runs` and `corrections`. Keep the initial packet, independent labels and raw pre-review run unchanged. Add the history to the same command:

```powershell
python -B scripts/evaluate.py C:/local-evidence/prediction.json C:/local-evidence/truth.json --extraction-run C:/local-evidence/extraction-run.json --review-history C:/local-evidence/history.json
```

`reviewWork` counts explicit field correction events for this packet, workflow and exact definition. The scorer follows the event's `previousRunId`, nested `correction.runId`, `revision`, and `resultId` to the recorded field on the next revision. It counts each saved edit (including a repeat or a clear), once. Automatically carrying a previously corrected field through review, approval or a retry adds no edit. A correction on a reconstructed document after review still counts as work even if that document had no scorable initial field prediction.

The [two-page receiving example](../tests/fixtures/receiving/README.md) includes independent printed labels and separate approved-download expectations. It exercises both checks on the same packet.

The section reports `explicitFieldCorrections` overall and per field, `documentsWithFieldCorrections` (distinct document IDs), and `packetHasFieldCorrections`. Without a history capture this measure is null; zero means the supplied history recorded no matching edit **as of capture**. An unlinked run containing corrected fields also gives null: an incomplete capture or a legacy rerun without recorded links cannot establish an edit count. Contradictory links, submitted values or effective evidence are rejected. `--review-history` can also be used without `--extraction-run`: it requires an initial run in the history to bind the packet and policy, but does not score any prediction from that history. When both files are supplied, history must include the supplied immutable initial run. The tool never outputs reviewed values, reasons or actor identities. A count of saved edits does not measure time spent reading, checking, splitting or approving paperwork.

### Synthetic regression suite

`scripts/benchmark.ps1` exercises independently labeled synthetic PDFs against the packaged Simulation API, scores initial proposals, and checks that manual correction can reconstruct the approved output. See `docs/benchmark.md` for cases, results and commands. This provides repeatable local regression evidence while sample evaluation remains deferred; its scores must not be reported as customer or live-provider accuracy.

## Graduation criteria

Agree on acceptable error rates, review rate, turnaround, cost, and supported document types with the workflow owner. A production rollout additionally needs shared authentication/authorization, customer access boundaries, retention, monitoring, durable shared storage, operational recovery, and downstream delivery controls.
