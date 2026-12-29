# Local OCR with Tesseract

Tesseract is an optional page reader for Paprika. It reads visible English text from PDF pages, PNG and JPEG on the API host. A workflow can use it with local keyword classification in Simulation, or choose Tesseract and a separate classifier in Live. The reader choice and the classifier choice are independent. For a fully local run, use Simulation with local workflow settings. No provider account is needed.

## Prepare the API host

Provision Tesseract and its compatible English `eng.traineddata` before starting Paprika. Use a trusted package; keep the executable, its DLLs or shared libraries, and its language data in an operator-owned location. Paprika does not install the tools or download data.

- **Windows:** Use a trusted native Tesseract distribution, such as the UB Mannheim Windows build listed in WinGet. Keep the packaged DLLs beside `tesseract.exe`. Set the executable and data directory to absolute local paths accessible to the API user.
- **Ubuntu 24.04 container:** Install `tesseract-ocr` and `tesseract-ocr-eng` when building a derived API image, plus the normal Paprika PDFium and Skia dependencies. For the Paprika Ubuntu image this can be an image layer with `USER root` and `RUN apt-get update && apt-get install -y --no-install-recommends tesseract-ocr tesseract-ocr-eng && rm -rf /var/lib/apt/lists/*`, followed by `USER $APP_UID` to return to the application user. Use your package repository and pinned versions to build repeatable images. The base Paprika image does not bundle Tesseract. The Ubuntu package typically installs `/usr/bin/tesseract` and `/usr/share/tesseract-ocr/5/tessdata`; verify the actual paths and version in the image.

On Windows, for example, configure the shell starting the API:

```powershell
$env:paprika__Tesseract__ExecutablePath = 'C:\tools\Tesseract-OCR\tesseract.exe'
$env:paprika__Tesseract__TessdataDirectory = 'C:\tools\Tesseract-OCR\tessdata'
& $env:paprika__Tesseract__ExecutablePath --version
& $env:paprika__Tesseract__ExecutablePath --list-langs --tessdata-dir $env:paprika__Tesseract__TessdataDirectory
$env:paprika__Tesseract__Version = '5.4.0.20240606' # use your reported version, without a leading v
dotnet .\paprika.Api.dll
```

Set the same environment keys in a Linux container using the Linux paths and exact version from its `tesseract --version`. The executable and language paths are host settings, not workflow or upload inputs.

## Select the reader

1. In **Workflows**, create a workflow, clone one, or create a new draft version.
2. In **Documents**, select **Simulation** and set **Page reader** to **Tesseract (English, local)**. Local keyword classification is already selected by Simulation. API clients can set `"pageReader": "tesseract"` in the workflow configuration; keep `"mode": "simulation"`, `"providerProfile": "default"` and `"model": "local-simulation-1"` for local rules.
3. Save the draft and use the sample preview, or publish the version and select it when uploading a packet in the regular workspace. Leave optional connected processing settings off for fully local use.

The reader rasterizes visible PDF pages using Paprika's existing PDFium/Skia route. It does not use a PDF text layer once Tesseract is selected. This lets it attempt to read text added visually to an otherwise text-layer form, but small, rotated, faint or compressed text may still be missed. Default Simulation continues to extract embedded PDF text only and leaves image-only pages for review. The existing comparison sandbox requires the default reader.

Paprika saves the selected reader, version, English language and executable/data fingerprints in the packet workflow snapshot. Retry retains completed pages and the original reader binding; reprocessing from the same snapshot starts fresh from the original bytes with that binding. If the engine, its version or language data is unavailable, the API reports what to restore. To switch runtimes, start a new run using an explicitly selected workflow and the new configuration. The operator should deploy a trusted, immutable runtime directory and its dependent libraries together.

OCR and classification support review. A recognized shipment number is a candidate; confirm digits, leading zeros and the page contents against the source. OCR does not validate handwriting, signatures, timestamps, or field/record matches.

## Run the real OCR tests

Ordinary tests need no OCR installation. To exercise the real engine, use the .NET 10 SDK and Python 3 from the repository root. Set both test-only variables to match your installation, using the exact version without a leading `v`:

```powershell
$env:PAPRIKA_TEST_TESSERACT_DIRECTORY = 'C:\tools\Tesseract-OCR'
$env:PAPRIKA_TEST_TESSERACT_VERSION = '5.4.0.20240606'
python scripts/check-tesseract.py
```

On Ubuntu 24.04, install `tesseract-ocr` and `tesseract-ocr-eng`. Put the executable and English data under one temporary directory for the tests:

```sh
(
  set -e
  runtime=$(mktemp -d)
  trap 'rm -rf "$runtime"' EXIT
  mkdir "$runtime/tessdata"
  cp /usr/bin/tesseract "$runtime/"
  cp /usr/share/tesseract-ocr/5/tessdata/eng.traineddata "$runtime/tessdata/"
  export PAPRIKA_TEST_TESSERACT_DIRECTORY="$runtime"
  export PAPRIKA_TEST_TESSERACT_VERSION=$("$runtime/tesseract" --version | sed -n '1s/^tesseract v\?//p')
  python3 scripts/check-tesseract.py
)
```

The script runs `TesseractWorkflowTests` and `TesseractCanRunOfflineOrFeedOnlyTextToExplicitClaudeClassifier`. It fails on incomplete configuration or a missing or skipped real-engine case. The documents are synthetic and the classifier uses a test transport. No server or credentials are needed.

In GitHub Actions, select **Offline regression → Run workflow** and check **Also run the real English OCR tests** to run the same check on Ubuntu.
