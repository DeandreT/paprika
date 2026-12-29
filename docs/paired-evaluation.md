# Offline paired evaluation

Use a **fixed roster** to compare saved baseline and Paprika results with independent labels. A case still counts when neither side returns evidence. This is a local report, not a submission tool, an approval decision or a live check of another system.

## Try it

From the repository root, with Python 3.10+ and the standard library, choose a **new** directory for the fictional sample:

```sh
python -B tests/fixtures/paired/prepare.py paired-demo
python -B scripts/paired_evaluation.py paired-demo/batch.json
python -B scripts/paired_evaluation.py paired-demo/batch.json --json
python -B -m unittest discover -s tests -p test_paired_evaluation.py
```

Preparation generates the same original files as the [single-packet comparison](compare-packets.md) and copies a saved Simulation capture. Rerun either evaluation command without regenerating anything. No app build, network or account is needed. The evaluator only reads files and writes to stdout. Exit 0 means a report was produced, **not** that results passed. Exit 2 means the batch itself could not be evaluated.

The example has three cases, seven pages and five expected documents. Look for `prediction/type: 7 | 3/4 | 4/4 | 3/4 | 3`. Four pages had paired predictions. Baseline got three types right, Paprika four. They agreed on three. The baseline review corrects the fourth; there is no Paprika review. Neither the timeout nor the blocked case disappears. Both sides report one send, but only one has a business acceptance.

## Prepare a batch

Start with [batch.json](../tests/fixtures/paired/batch.json) (`paired-evaluation/v1`). Freeze `cases` before collecting `observations`. Never derive labels from either output. Save a new batch for each run. Use trusted local directories and opaque, non-sensitive IDs: the report includes case, source and cohort IDs and evidence digests, but not paths or field values.

* Each case needs a unique `caseId`, ordered `sources`, and `expected` documents. Preassign optional `cohort` names for comparable subsets, for example by page count. Untagged cases remain in `total`. Use the same workflow, rules and sampling criteria within a cohort; comparability is not inferred.
* Give every source occurrence a distinct `sourceId` within the case, even for identical copies. Pin the original `name`, lowercase `sha256` and `pageCount`. Label every original page exactly once using one-based `sourceOrdinal` and `pageNumber`. Document order and internal page order matter. Supply a nonblank `type` and optionally the v1 `shipment` fields: `candidates`, `businessReference`, `lookupStatus`, `lookupReference`, `recordIds`. Omit unknown labels rather than supplying null, empty values, `notRun` or `unavailable`. Include status for lookup fields and a single expected record ID for `verified`.
* Record at most one observation per `caseId` and `side` (`baseline` or `paprika`), with `sourceIds` in roster order. `state: complete` requires a relative `file` below the batch directory: a normalized baseline with local originals, or a portable Paprika capture, **not** a comparison report. `blocked` and `timeout` take no file. Omit an observation when unknown. The two readers validate independently against the ordered roster; a lost baseline cannot erase a valid capture. Only the baseline reader re-reads original bytes. A capture alone establishes the saved source receipt, not possession of those files.
* Optional `humanSeconds` is measured nonnegative whole seconds across that side's case, including manual work on blocked attempts. Missing time isn't a measurement of zero: read `effortCases` alongside the sum. `transport` is `sent` or `failed`. For a completed observation, only a distinct `businessReceipt` with `id`, matching `caseId` and `status` (`accepted` or `rejected`) records a business decision. Never infer it from a send, successful processing or approval. These metadata and the baseline are supplied assertions, not authenticated evidence.

An ambiguous roster, malformed truth or unmapped observation prevents reporting. Within each side, the evaluator checks every submitted row for reused business receipt IDs, file digests and capture identities, even in repeated or invalid rows. For example, a missing file still leaves its receipt ID in use. Repeated observations and otherwise valid observations sharing an identity are marked `duplicate` and earn no credit. Missing files, missing rows, invalid evidence and blocked or timed-out attempts keep their own states. The other side is scored independently. `complete` means the supplied file passed validation, not that every stage exists: inspect `scoredStages` and baseline `lineageUnavailable`. Correct the source export or identity mapping and rerun with a new batch; never silently discard a failed case.

## Read the counts

`--json` emits `paired-evaluation-report/v1` with `batchSha256`, ordered `cases`, `total` and named `cohorts`. Prediction and saved review are scored independently against the same labels, never substituted for one another. Review is an outcome after human intervention, not a count of edits. For each metric:

* `expected` counts all labeled units. For each side, divide `Covered` by expected for coverage, `Correct` by covered for observed accuracy, and correct by expected for end-to-end yield. A zero denominator means unknown, not a perfect score.
* `paired` counts units with evidence on both sides. Compare `baselinePairedCorrect` and `paprikaPairedCorrect` on this same subset. `agree` includes shared mistakes; only `bothCorrect` counts joint correctness. Report coverage too: selection effects can make the paired subset misleading.
* `pages` measures presence, `type` scores each original page, and `group` uses each expected document's first page to locate the proposal and compares its ordinal and full ordered page list. The v1 readers reject partial or duplicate page partitions, so invalid stages don't earn partial page credit.
* Fields require the exact ordered pages. Lists compare as sets after v1 validation. Only explicitly labeled fields count. `lookupStatus` alone measures status, not correctness of a selected record. For expected `verified` labels, `verification` requires verified status **and** the expected record identity. A candidate is not verification. Absent, unproven or unavailable evidence earns no credit.

Scope is the native-page v1 comparison contract, not arbitrary extracted fields, historical edit reconstruction or independent proof that evidence is genuine. Hashes detect changed bytes, not all possible re-exports of the same observation. Keep the original roster and review the provenance before drawing conclusions.
