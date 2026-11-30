# Evaluating paprika

Score the original prediction against independent labels. Keep synthetic demo, local Simulation and Live provider results separate.

## Sample set

Confirm document types with reviewers, especially signed BOL versus POD. A first sample of 100–200 authorized, representative packets can reveal failure modes; it does not establish production readiness.

Include multipage documents, adjacent documents of the same type, continuation pages, mixed shipments, poor scans, blank pages, unknown types, and interleaved pages. Separate tuning and evaluation by packet and business transaction to avoid putting near-duplicates in both sets.

Keep private paperwork and OCR captures on approved local storage outside the checkout.

## Ground truth

For each packet, a reviewer labels:

- Every source file and original page number.
- Ordered pages belonging to each document.
- Document type.
- Business reference, if known. Assignment and [verification against a record](connectors-platform.md#immutable-local-reference-data) are different outcomes.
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
- **Cost:** use billed pages and input/output tokens at the chosen providers' account rates. Latency does not measure cost.

Evaluate with human approval. Synthetic results or a small favorable sample do not qualify a workflow for [automated approval](quality-platform.md#policy).

## Provider comparison

To compare two recorded systems on the same original files, use the [paired comparison runner](compare-packets.md). It keeps pre-review and reviewed outcomes separate and does not require either system to be ground truth.

Reuse cached OCR for repeat classification experiments. Record source hashes, taxonomy version, prompt version, resolved model name, provider settings, and evaluation-set version. Compare candidates against identical source pages and reviewer labels. Preserve previous predictions when reviewing or comparing results.

## Small offline scoring tool

Save `GET /api/packets/{id}` as `prediction.json` at `status: "review"`, integer `revision: 1`, **before the first edit**. The scorer rejects processing, approved, corrected or unverifiable snapshots. Source page numbers must be positive integers.

The report retains `workflow: { id, version, releaseId, releaseVersion, hash }` and `testRun`. Add that five-field object to the truth labels to require an exact configuration match (64 hex digits for the SHA-256). Compare results by configuration and separate draft tests from published runs. Older snapshots report `workflow: null`.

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

Include every source page exactly once. Run from the repository root, substituting the paths to your saved files:

```powershell
python scripts/evaluate.py path/to/prediction.json path/to/truth.json
```

The aggregate JSON includes page-type accuracy, per-type precision/recall, exact document reconstruction (including order), fully correct documents (including type), and missed/extra document starts. Null precision/recall means there are no applicable examples, not zero accuracy. Start counts are not a substitute for reconstruction metrics on interleaved documents. Without an extraction run, `extraction` is null. Without review history, `reviewWork` is null. The script does not measure confidence calibration, service cost or elapsed review time.

### Optional grouping labels

Add `"businessReference": "SYNTHETIC-LOAD-1"` (or `null` for unassigned) to every ground-truth document or to none. Partial labels are rejected; no labels yields `grouping: null`. Linked-page precision/recall measures group membership; exact assignment per page detects a correct group with the wrong reference. Unassigned pages do not form a group. Neither metric verifies a reference against another system.

### Optional pre-review extraction

Alongside the revision-1 packet, save **one raw object** from `GET /api/extraction/{id}` → `runs` for that packet, revision and configured definition as `extraction-run.json`. A pre-review `POST /api/extraction/{id}/run` response has the same shape. Do not substitute a whole history response, a correction or approved `fields.json`.

Both captures must agree on packet ID, integer revision and the server's **top-level `workflowSha256`**. Do not substitute `workflow.hash`, recompute a digest or copy one onto an older snapshot. The run must match the definition, kinds and scope in `workflow.capabilities.extraction`; each result cites its `sha256`. Older responses lacking the digest still support classification/grouping. Consistency checks do not authenticate edited files.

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

`null` means **checked and absent**. An omitted field is **unlabeled**; omitting `fields` leaves the document unscored for scalars. Supply a `kind` (`text`, `number`, `date`, `boolean`) and explicit `value`. Non-null values must be nonblank strings, e.g. `"1234.50"`, `"2026-11-13"` or `"false"`. Matching is exact: `"00003003"` and `"3003"` differ. Unknown names, out-of-scope types and duplicate JSON keys are rejected.

```powershell
python -B scripts/evaluate.py path/to/prediction.json path/to/truth.json --extraction-run path/to/extraction-run.json
```

Read `extraction` in this order:

1. **Document coverage.** Only exact **ordered** source-page sequences with matching document type and applicable scope are eligible. `unmatchedExpectedDocuments` and `unmatchedProposedDocuments` count in-scope documents on each side of splits, merges or page-order errors; they do not count field misses. `matchedPagesButWrongTypeDocuments` counts exact sequences with a type error when either side is in scope. `proposedDocumentsWithoutResult` counts in-scope proposals with no result, even if the proposal was unmatched. An unchecked result (e.g. still waiting for AI) is not a prediction of absence.
2. **Field coverage and errors.** `byField` and `totals` count `expectedValue`, `expectedNull` and `unlabeled` on eligible document pairs. A supported but different label kind is `kindMismatch`, distinct from a wrong value. A compatible label without a document result is `unchecked`. A present result missing a field entry or its `value` member is malformed and rejected. Among evaluated labels, `correct` is an exact value or an explicit `missing` against expected null; `wrong` is a different populated value; `missing` is an explicit `missing` against an expected value; `unexpected` is a populated value against expected null. `unresolved` covers `ambiguous`, `invalid`, or an extracted blank and never earns correct-absence credit. `exactAccuracy` is `correct / evaluatedLabels`, including unresolved attempts in the denominator. It is null if there are no evaluated labels. Report coverage with this conditional accuracy.
3. **Run statuses and evidence.** `runStatusCounts` counts all raw scalar statuses, even on unmatched or unlabeled documents. Those totals need not equal `evaluatedLabels`. Only known pre-review statuses are accepted; any `corrected` value invalidates the run, including in unscored table cells. Each supplied span must match the original document page, UTF-16 offsets, exact text and UTF-8 page digest. An extracted scalar needs evidence that normalizes to its value. Table cells and grounding quality are not scored.
4. **Measured errors versus actual work.** `documentsWithMeasuredValueError` and `packetHasMeasuredValueError` only flag observed `wrong`, `missing`, or `unexpected` values. The packet flag is null without a resolved comparison. False means no such error was observed, not that all fields were checked or that the packet needed no review. The report includes configuration identity, schema field names, kinds and counts, not raw values, OCR or evidence.

### Optional actual field correction counts

After review, save the **complete** `GET /api/extraction/{id}` response as `history.json`, with both `runs` and `corrections`. Keep the initial packet, independent labels and raw pre-review run unchanged. Add the history to the same command:

```powershell
python -B scripts/evaluate.py path/to/prediction.json path/to/truth.json --extraction-run path/to/extraction-run.json --review-history path/to/history.json
```

`reviewWork` counts each saved edit, including repeats, clears and edits on regrouped documents. It follows `previousRunId`, `correction.runId`, `revision` and `resultId` to the next revision's field under the same packet, workflow and definition. Carry-forward, approval and retry add no edit.

The [two-page receiving example](../tests/fixtures/receiving/README.md) includes independent printed labels and separate approved-download expectations. It exercises both checks on the same packet.

Read `explicitFieldCorrections` (overall and per field), `documentsWithFieldCorrections` (distinct IDs) and `packetHasFieldCorrections`. Zero means no matching edit **as of capture**. No history, or a corrected run without recorded links, yields null; contradictory links, values or evidence are rejected. `--review-history` alone needs an initial run to bind the packet and policy but scores no predictions. With both flags, history must include the supplied initial run. Reports omit reviewed values, reasons and actor identities. Counts do not measure review time.

## Synthetic regression suite

Use the packaged Simulation API for repeatable classification and export checks. [Publish the application](packaging.md), install test dependencies with `bun install --frozen-lockfile` in `tests/` (Bun 1.4.5), and free port 5080. From the repository root:

```powershell
pwsh -File scripts/benchmark.ps1
# Optional: -PackageDirectory <published-folder> -ReportPath <new-json-path> -Python <python-executable>
```

Run without provider credentials in either the shell or the package configuration. The harness forces Simulation; the benchmark checks at startup that the API reports no configured OCR provider or classifier.

The harness stops its isolated package and removes its private data. It needs .NET, Bun and Python, but no browser download. Its default report is `artifacts/benchmark-report.json`; later runs choose a new name. An explicit output path must not already exist. Reports contain counts, metrics and review requirements per synthetic case, without runtime packet IDs, timestamps or document text.

[Ten fixed PDF cases](../tests/benchmark-cases.ts) cover five clear types, adjacent same-type documents, continuations, source boundaries, conflicting references, blank or ambiguous pages, interleaving and reversed order. The suite scores each revision-1 prediction against independent labels, sums counts before computing aggregate ratios, then applies the labels through review. It checks approved PDFs and ordered manifest membership, original predictions, candidates and history. Business-reference grouping is unlabeled (`grouping: null`); the conflicting-reference case checks that candidates survive without automatic assignment.

Passing means preservation and correction checks succeeded. There is no accuracy pass threshold. Scores describe this default workflow on text-only synthetic PDFs, not live OCR, customer accuracy or other splitting policies. Keep workflow/version and test-run identity with each result. `tests/benchmark.config.ts` selects `*.benchmark.ts`; ordinary acceptance runs select `*.spec.ts`.

## Graduation criteria

Agree on thresholds with the workflow owner and verify the [deployment acceptance criteria](requirements.md), including operational recovery and downstream acceptance.
