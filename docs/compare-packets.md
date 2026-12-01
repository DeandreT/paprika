# Compare two outcomes for the same paperwork

`scripts/compare_packets.py` compares a saved peer baseline with Paprika's **prediction before review** and **latest independently saved document review**. Agreement means both systems recorded the same outcome, not that either is correct. Use the [evaluator](evaluation.md) for independent ground truth. The comparison needs Python 3.9+ and no third-party Python packages.

## Try the saved pair offline

From the repository root, choose a fresh local directory. These commands work without .NET or a server:

```sh
python -B tests/fixtures/comparison/generate.py comparison-example/inputs
python -B scripts/compare_packets.py replay comparison-example/inputs/baseline.json tests/fixtures/comparison/capture.json --out comparison-example/offline
```

The generated PDFs are synthetic. All three are named `sample.pdf`; the second and third even have identical bytes. The checked-in capture is from a real local Simulation run on those files. Expect four pages and three proposed documents. Document 2 differs (`bol` versus `pod`), document 3 agrees, and Paprika has no saved review. Exit `1` is the expected result.

Read `comparison.txt` for ordered pages (`attachment:page`), types, references and differences per document. `comparison.json` (`packet-comparison-report/v1`) includes the input SHA-256 and Paprika source ID per occurrence, overlapping document ordinals, page-level assembled types, per-field checks, missing stages, packet/run/workflow identity and reviewed revision/status. An output directory must be new. Reports and captures for private inputs can contain private text, filenames and references; keep those outside the checkout.

Portable capture v1 assumes one native PDF or image source per attachment. Use the original page trace in the approved manifest for ZIP and Office packets; comparing those packets requires a versioned coordinate format for entries and worksheets.

## Submit the originals locally

Use a trusted [Paprika package](packaging.md) with its complete runtime files and .NET 10 ASP.NET Core runtime. For a real evaluation place the baseline, originals, sandbox and output on approved local storage. Using the synthetic pair above:

```sh
python -B scripts/compare_packets.py local comparison-example/inputs/baseline.json --workflow general-logistics --version 1 --app artifacts/publish-platform/paprika.Api.dll --sandbox comparison-example/sandbox --out comparison-example/initial
```

`local` creates a **new, dedicated data directory**, starts and stops its own loopback server and submits the original bytes in baseline order. It uses an empty configuration root, an environment allowlist, filesystem storage, Simulation mode and a published workflow pinned by ID/version. Intake is permitted only with zero configured connectors/providers and no optional workflow capabilities (including flow, delivery, AI, reference lookup or automated approval). It does not accept a service URL, inherit a running server, follow redirects, invoke review, or submit anything to the baseline system. Treat the trusted package, local user and owned sandbox as the boundary; loopback by itself does not isolate a shared service. Use one host at a time. Default startup and processing waits are each 60 seconds; `--timeout 1..600` changes them.

The key derives from the workflow and ordered source names, hashes and page counts, not baseline labels. Repeat `local` with the **same** sandbox, package, workflow and files, and a **new** `--out` to retry a lost response or a timeout. It reuses the same packet. A fresh sandbox is an independent run. The initial capture survives retries; all reports use the initial artifact, never the current packet as a substitute.

## Capture a later human decision

1. After the initial `local` command, an authorized reviewer on that workstation starts the packaged UI for the retained sandbox:

   ```sh
   python -B scripts/compare_packets.py review --sandbox comparison-example/sandbox --app artifacts/publish-platform/paprika.Api.dll
   ```

   Open the **printed URL**, select the printed packet, inspect the originals and save the actual edits or approval through Paprika. Press Enter in the terminal to stop the host. Local Paprika records the actor as `local`, not an authenticated personal identity.

2. Collect a new portable snapshot and report. This command opens the sandbox database **read-only** and never starts a host:

   ```sh
   python -B scripts/compare_packets.py capture comparison-example/inputs/baseline.json --sandbox comparison-example/sandbox --out comparison-example/after-review
   python -B scripts/compare_packets.py replay comparison-example/inputs/baseline.json comparison-example/after-review/capture.json --out comparison-example/replayed
   ```

   Recapture before any review returns a missing Paprika review stage. A saved, unapproved revision is reported as `review`; an actual approval is `approved`. A reference lookup alone is not a document review.

## Normalized baseline contract

The peer supplies a local JSON object with `"schema": "packet-comparison-baseline/v1"`. `attachments` is the original ordered batch: each entry has an explicit 1-based `ordinal`, original relative `path`, lowercase `sha256` of the **source bytes**, and positive `pageCount`. `prediction` and `review` are independent, optional stages; omit or set to `null` when not available. Record only outcomes from the same batch; do not present separate retries as a single multi-file prediction.

For a stage with proven page lineage, list every document in output order and every original page exactly once. An example document:

```json
{
  "type": "invoice",
  "pages": [{"sourceOrdinal": 1, "pageNumber": 2}, {"sourceOrdinal": 2, "pageNumber": 1}],
  "shipment": {
    "candidates": ["SAMPLE-A"],
    "businessReference": "SAMPLE-A",
    "lookupStatus": "candidate",
    "lookupReference": "SAMPLE-A",
    "recordIds": ["sample-record-1"]
  }
}
```

`type` is the normalized document type; `"unknown"` is an observed type, whereas omitted/null means no type evidence. Shipment fields are independent. `candidates` lists visible shipment identifier values scoped to the document's pages. `businessReference` is the assigned document reference, not proof of a shipment match. `lookupStatus` may be `notRun`, `candidate`, `verified`, `ambiguous`, `notFound` or `unavailable`; `recordIds` identifies matched/selected records. `[]` and `null` mean **known empty** lists and references respectively; omit a field if unknown. The runner reads actual revision/document-bound reference results, including their provenance and synthetic flag. A generic lookup without evidence of shipment scope does not become a shipment verification. `unavailable` is incomplete evidence, not a negative match. The first-cut local workflow has no lookup capability and reports `notRun`.

In Paprika results, `referenceEvidence` preserves the recorded lookup even when shipment parity is unscored. Its `shipmentBasis` identifies document candidate evidence, support for an already populated required field, an empty shipment lookup, or a reviewer-assigned shipment. An order-only policy cannot establish a shipment match. With mixed allowed kinds, the same reference on an order and a shipment is still ambiguous as to kind. A manual assignment can establish a shipment in a shipment-required workflow but never adds to the extracted `candidates`.

`documents` is nested under each stage; see the generated `inputs/baseline.json` for the complete example. Supply the recorded review `status` separately: `review` (saved only) and `approved` are comparable dispositions. If absent or unmapped, the report keeps any document comparisons and marks disposition `missingEvidence`. A matching type or assembly cannot establish approval parity.

If only document types/final status are known, preserve them without claiming a page match:

```json
{
  "prediction": null,
  "review": {"lineage": "unavailable", "status": "approved", "documents": [{"type": "pod"}]}
}
```

This stage fragment goes beside `schema` and `attachments`. `lineage: "unavailable"` preserves documents/counts but disables all original-page and document pairing for that stage. Never infer occurrence or page membership from final PDFs, names, coincident identifiers, document position or identical bytes. With known lineage, splits/regroups are reported via page overlap; shipment fields and order are compared only for the same page set. Page order and document order are separate checks.

## Portable capture and exit codes

`local` and `capture` export `capture.json` (`paprika-comparison-capture/v1`). The storage adapter reads one SQLite transaction **only in a runner-owned sandbox**. `intake_keys` binds the retry key to the packet. The single immutable `artifacts` row `predicted-*` holds revision 1, including its ordered `sources` (the identity used by the export manifest), `pages`, `documents` and frozen workflow. Missing or incompatible storage fails explicitly. Recapture reads `packets`/`revisions` for the latest actor-attributed document save and selects only that revision's reference rows.

Each stage carries the exact server `packetJson`, its UTF-8 `sha256`, and an array of original `referenceJson` strings. Replay checks the catalog `workflow.hash` (empty hash field for its preimage) and the API's `workflowSha256` (entire frozen workflow). It uses exact JSON value bytes from the server, including escaping, to check reference assembly, lookup, carried-selection and, where applicable, HTTP match digests. `reference-capture.json` in the synthetic fixture exercises a real escaped workflow and local reference results. A stored HTTP `notFound` with no identifier, no matches and `unavailable` provenance is `notRun`, not a connector-confirmed negative. A narrowed reviewer selection can retain an original lookup hash whose full match list no longer exists. For that case and a carried selection alone, the recorded selection is visible in `referenceEvidence`; original verification parity is unscored.

Older reference rows omit `reviewedReference`; newer rows can set it after a saved document reference change. Both producers use **the same lookup hash** over the packet/revision/document, reference, provenance, dataset or match digest, full ordered matches, candidate references, document hash, and workflow hash. Neither hashes the reviewed marker. A one-match explicit verification retains that lookup hash; a selection from multiple matches retains the original hash but discards the other matches. Carrying a verified row through a later document save creates a different digest over the new revision and selected matches. The runner checks those specific forms, preserves the recorded selection separately, and does not infer its original candidate set or a shipment kind from `verifiedBy`.

For a native example, replay `tests/fixtures/comparison/manual-reference-capture.json` against the same generated baseline. It freezes one packet at its initial prediction and third (saved, unapproved) revision. An independent test client made two saves using only a local synthetic reference dataset. The reviewed documents contain an ordinary one-match lookup on a manually changed field, a selected match narrowed from two records, and an earlier selection carried across the next save. Only the first lookup has its full original evidence. The regression checks actual escaped server bytes and rejects both a modified record ID and an invented hash wrapper.

The envelope's `captureSha256` covers every other member, including review and reference evidence, as UTF-8 JSON with recursively sorted keys, ASCII escaping and no spaces (Python `json.dumps` defaults for ASCII strings). The report also includes SHA-256 of the **exact files** used for the baseline and portable capture. These checks detect inconsistency and identify replay inputs. They neither authenticate user-supplied captures or baseline lineage nor prove independent human identity in local mode.

All offline comparisons operate on the portable capture and originals with no database or service access. Keep an unchanged initial capture even after later review. The runner measures differences, not accuracy, time savings, external delivery or downstream acceptance.

| Exit | Meaning |
| --- | --- |
| 0 | All compared stages and required dimensions agree. |
| 1 | At least one difference; inspect missing evidence separately. |
| 2 | Invalid inputs, inconsistent provenance, intake/storage failure or timeout; no valid report. |
| 3 | No observed difference, but an entire stage, page lineage or required dimension is missing. |

Run `python -B -m unittest discover -s tests -p test_compare_packets.py -v` for the portable regressions. Set `PAPRIKA_COMPARISON_APP` to the package's `paprika.Api.dll` to also run real isolated intake, idempotent retry, UI host, independent test-client edit, recapture and offline replay.
