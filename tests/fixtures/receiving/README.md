# Synthetic receiving packet

This fixture is one two-page bill of lading with six labeled fields. All shipment details are invented. Generate the uploadable PDF in an existing output directory using Python 3 (standard library only):

```sh
python tests/fixtures/receiving/generate_pdf.py synthetic-receiving.pdf
```

Keep the filename `synthetic-receiving.pdf` for validation. The script prints the SHA-256 of the file it wrote and checks it against `expected.json`. `ReceivingFieldsDeliveryTests` uses the same `pages.json` with `Pdfs.Synthetic` and checks the same digest.

## Review and compare

1. Upload the PDF in simulation with the [receiving field definition](../../../docs/examples/receiving-fields.json) pinned to the receiving workflow. The test groups both pages as one `bol` and uses no required reference-identifier kinds.
2. Before editing, save the revision-1 packet response as `prediction.json`. From `GET /api/extraction/{packetId}`, save the raw object from `runs` identified by `currentConfiguredRunId` as `run.json`. Copy [`source-labels.json`](source-labels.json) to `truth.json` and replace only `<packetId>` and `<sourceId>` with the packet ID and the two pages' common source ID. The labels describe what was printed, including the carrier typo and the delivery address.
3. Correct `carrier` from `Example Receivng Freight` to `Example Receiving Freight` using **Text read incorrectly**. Use **Omit from delivery** to clear the optional `delivery_address`. Both corrections retain the original extracted evidence span. Keep the PO as text, including its leading zeroes.
4. Approve and download the export ZIP. Save the full `GET /api/extraction/{packetId}` response as `history.json`. From the repository root, run both checks with paths to the saved files:

   ```sh
   python scripts/check-receiving-export.py path/to/approved.zip
   python scripts/evaluate.py path/to/prediction.json path/to/truth.json --extraction-run path/to/run.json --review-history path/to/history.json
   ```

The export checker compares the field and manifest JSON entries only. `ReceivingFieldsDeliveryTests` separately checks all ZIP entries, the two pages of the reconstructed PDF, and the bytes sent to the receiver. The initial run should match all six printed labels, and `reviewWork` should count two saved edits on one document. Correcting spelling and omitting a printed address are delivery decisions; neither changes what was on the source pages. `expected.json` is for the approved download only.

## Fixture contract

`pages.json` is an ordered array of ASCII strings, one per source page, with LF between printed lines. [`expected.json`](expected.json) ([schema](expected.schema.json)) pins the source filename and PDF digest, the approved `fields.json` schema version, and the extraction definition's ID, version and registered digest. `documents[].fields[]` gives the exact expected `name`, `kind`, `status`, `value` and original `evidence[]`. A present JSON `null` value is distinct from a missing `value` property.

Each expected evidence item names a one-based source page and the exact printed substring. The approved export uses references instead of copying that text: resolve `pageId` and `sourceId` through `manifest.json`, then apply the zero-based `offset` and `length` to the **extracted page text**, counting UTF-16 code units. PdfPig uses native line endings, so an export produced on Windows has CRLF where one produced on Linux has LF. The spelling correction and cleared address still point to the printed strings in this PDF.
