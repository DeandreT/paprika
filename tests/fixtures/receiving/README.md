# Synthetic receiving packet

This fixture is one two-page bill of lading with six labeled fields. All shipment details are invented. From the repository root, generate the uploadable PDF using Python 3 (standard library only). If supplying an output directory, use an existing one:

```sh
python tests/fixtures/receiving/generate_pdf.py synthetic-receiving.pdf
```

Keep the filename `synthetic-receiving.pdf` for validation. The script prints the SHA-256 of the file it wrote and checks it against `expected.json`. `ReceivingFieldsDeliveryTests` uses the same `pages.json` with `Pdfs.Synthetic` and checks the same digest.

## Review and compare

Follow [Verify the synthetic handoff](../../../docs/approved-fields.md#verify-the-synthetic-handoff) for the workflow, pre-review captures, two reviewer edits and expected results. Use the [receiving definition](../../../docs/examples/receiving-fields.json) and [`source-labels.json`](source-labels.json) for the printed truth. To check the approved ZIP, run the first command; to score the original prediction and count the saved edits, also run the second. Substitute paths to the files saved during the walkthrough:

```sh
python scripts/check-receiving-export.py path/to/approved.zip
python scripts/evaluate.py path/to/prediction.json path/to/truth.json --extraction-run path/to/run.json --review-history path/to/history.json
```

## Fixture contract

`pages.json` is an ordered array of ASCII strings, one per source page, with LF between printed lines. [`expected.json`](expected.json) ([schema](expected.schema.json)) pins the source filename and PDF digest, the approved `fields.json` schema version, and the extraction definition's ID, version and registered digest. `documents[].fields[]` gives the exact expected `name`, `kind`, `status`, `value` and original `evidence[]`. A present JSON `null` value is distinct from a missing `value` property.

Each expected evidence item names a one-based source page and the exact printed substring. The approved export uses references instead of copying that text: resolve `pageId` and `sourceId` through `manifest.json`, then apply the zero-based `offset` and `length` to the **extracted page text**, counting UTF-16 code units. PdfPig uses native line endings, so an export produced on Windows has CRLF where one produced on Linux has LF. The spelling correction and cleared address still point to the printed strings in this PDF.
