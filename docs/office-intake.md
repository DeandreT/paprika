# Local DOCX and XLSX intake

Paprika uses a separately provisioned local LibreOffice Writer and Calc for Office intake. Configure both keys on the Paprika process:

- `PacketIntake__LibreOffice__ExecutablePath`: absolute path to the local `program\soffice.com` on Windows, or `soffice` on Linux. On Windows use the console executable.
- `PacketIntake__LibreOffice__Version`: exact four-part release version from `soffice --version`, for example `26.2.7.2`. Paprika checks both `soffice.com` and `soffice.bin` version metadata on Windows, and `soffice --version` on other platforms.

Paprika does not download, install or update LibreOffice. Provision it from [The Document Foundation](https://www.libreoffice.org/download/download-libreoffice/) or a trusted package source. Keep the executable and installation tree under operator control, and provision the fonts used in the documents. A LibreOffice version check identifies the release; the operator is responsible for validating package provenance and protecting its files. LibreOffice and fonts are separate from the Paprika release. The same documents can paginate differently if fonts or rendering environments differ.

## What gets rendered

- **DOCX:** the local Writer layout in physical PDF page order, including explicit page breaks. Text, tables, static headers and footers, and ordinary embedded PNG/JPEG images are supported in Transitional OOXML packages. Dynamic Word fields (including page-number fields), tracked changes, comments, legacy drawing and alternate content are outside this renderer's initial scope.
- **XLSX:** one PDF for each visible worksheet, in workbook tab order. Paprika records the original one-based tab number and name. Each render loads the whole workbook, with only the selected tab visible and only its print definitions enabled. This keeps hidden tabs available as formula dependencies without printing them. Calc uses the selected tab's print area, print titles, paper, scaling and page breaks; Paprika doesn't add a fit-to-one-page override. A visible tab with no printable text or numeric result, including an empty tab or one with data entirely outside its print area, fails the workbook with the worksheet name. Duplicate worksheet names are invalid.
- **XLSX formula and layout scope:** standard worksheets with text/numeric cells, styles, and supported local arithmetic, reference and common functions such as `SUM`, `IF`, `VLOOKUP` and `ROUND`. Named formulas/ranges other than sheet-local print areas or titles, external references, dynamic/add-in functions, charts/drawings, pivots, tables and embedded printer-driver settings aren't supported.

The original attachment and its hash remain the source record. Only the generated PDFs enter the PDF/image review path. PDF formatting is LibreOffice's interpretation of supported OOXML; review the rendered content against the original when a layout matters.

## Rejections and runtime

The intake rejects encrypted or mislabeled files, unsupported Office features, macros, embedded objects, external relationships and unsafe formula constructs before conversion. It reads a bounded OOXML package and rebuilds it in private scratch. Each headless conversion uses a fresh local profile, disables macros and link updates, and has a deadline and monitored scratch limit. The OS temporary directory should be private to the service account and have a short local path, particularly on Windows. These restrictions aren't an operating-system sandbox, disk quota or network policy.

An unsupported or malformed file fails with `400`; input, expansion and rendition limits fail with `413`; a missing, mismatched or temporarily unavailable converter fails with `503` and can be retried after the local dependency is restored.

To opt in to the real-converter tests, set `PAPRIKA_TEST_LIBREOFFICE_PATH` and `PAPRIKA_TEST_LIBREOFFICE_VERSION` to the same values and run the server tests filtered to `OfficePacketRendererTests`. The tests generate synthetic English documents locally and check actual PDF pages, worksheet order, print settings, cross-sheet formula output, and normal HTTP review and approved export.
