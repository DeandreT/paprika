# English mixed paperwork qualification

This is a synthetic, seven-page training packet. Its independent [`source-labels.json`](source-labels.json) references occurrences in upload order and original one-based page numbers. [`pages.json`](pages.json) contains the printed English source text. The PNG uses locally generated bitmap lettering and has no text layer. The two POD uploads are separate occurrences of the same file name and bytes.

| Upload | Original pages | Approved order |
| --- | --- | --- |
| `mixed.pdf` | BOL page 2, invoice, BOL page 1, rate confirmation | BOL `1:3, 1:1`; invoice `1:2`; rate confirmation `1:4` |
| `2/sample.pdf` | Proof of delivery | POD `2:1` |
| `3/sample.pdf` | The same proof of delivery | POD `3:1` |
| `receipt.png` | Warehouse receipt | Receipt `4:1` |

The BOL and PODs share shipment `000023`. The printed `EAST GATE` and `WEST GATE` select different record IDs in the pinned dataset. The invoice includes `Order: 000099`, a decoy that must not become a shipment candidate even though the dataset contains a matching string. The receipt's shipment and document number are visible in pixels and deliberately unavailable to Simulation. An explicit null field label means inspected and absent; the omitted receipt `dock` label is unscored.

## Generate and run

From the repository root, use a new local output directory. The generator uses Python's standard library and no downloads.

```powershell
python -B tests/fixtures/local-paperwork/generate.py <new-input-directory>
```

Run the .NET tests in the repository's ordinary test lane. The first test hosts Paprika with isolated temporary data and calls the public multipart, review, extraction, verification, download and delivery API routes. The second is the separate, existing eligible loopback transport regression.

```powershell
dotnet test server.Tests/paprika.Tests.csproj --filter 'FullyQualifiedName~LocalPaperworkTests|FullyQualifiedName~ReceivingFieldsDeliveryTests'
```

For portable scoring, set `PAPRIKA_LOCAL_PAPERWORK_EVIDENCE` to a **new** local directory before running the same tests. Then run:

```powershell
python -B tests/fixtures/local-paperwork/score.py $env:PAPRIKA_LOCAL_PAPERWORK_EVIDENCE <new-score-directory>
```

`scores.json` reports the immutable revision-1 prediction with the existing evaluator and separately scores the approved review against the same independent labels. Exact membership **and page order** are required for document-level field and shipment scoring. An extracted candidate is not a verified record. The report counts unscored fields separately from known absences. The comparison `replay` subcommand validates the native packet's two portable stages and reports `missingEvidence` (exit `3`) because no peer was run; comparison agreement is not ground-truth accuracy. The comparison runner's guarded `local` command does not accept this workflow's reference and extraction capabilities.

## What the run checks

1. Simulation freezes seven initial one-page predictions. The test checks their types and source coordinates before making review edits. It saves the correctly ordered two-page BOL, retypes the unknown raster page to receipt, and records the receipt number from the original image.
2. The workflow pins a local synthetic dataset with `requireVerified: true` and `autoVerify: false`. Approval alone still gives HTTP 409 for both ZIP and PDF. Explicit selection on the approved revision unlocks download.
3. The approved ZIP's six PDFs have the expected content and order, including pixel-identical receipt artwork with no text layer. Manifest lineage distinguishes the equal-byte uploads. `fields.json` binds to the approved revision, reports the labeled values and absences, and has no invented text evidence for the image correction.
4. The actual connector rejects the synthetic reference evidence specifically and queues no job. The simulator's real worker writes its ZIP, then the test causes a local status-commit failure. The public retry reconciles the same ZIP byte for byte. The fixture neither supplies a replacement ZIP nor rewrites the job state. `ReceivingFieldsDeliveryTests` independently checks two byte-identical sends to a loopback receiver with the same idempotency key on a separate eligible packet.

Captures and ZIPs are optional local output. The test tears down its isolated app and temporary state automatically. This small fixture qualifies local behavior, not OCR or customer accuracy.

## Order-only negative control

Generate the separate one-page invoice with `python -B tests/fixtures/local-paperwork/generate.py <new-input-directory> --order-only`. Its [independent labels](order-only/source-labels.json) declare that no shipment was assigned. The invoice prints `Order: 000099`; the same value exists in the local dataset as a decoy. The test confirms the order is recognized, no shipment is inferred, and the shipment-required workflow refuses approval and export. This control does not change the seven-page scoring set.
