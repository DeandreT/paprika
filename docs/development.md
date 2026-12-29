# Develop and test paprika

The Angular 22 app is in `client/`; the ASP.NET Core API, processing jobs and provider adapters are in `server/`. Backend regression tests live in `server.Tests/`; Playwright and offline evaluation tests live in `tests/`.

## Run in separate terminals

Use the .NET 10 SDK and Bun 1.4.5 (`bun --version`). Bun installs the frozen dependencies and runs the Angular, TypeScript and Playwright entry points directly, so those tools' `node` shebangs don't select a separate runtime. The [Windows launcher](../README.md#first-run-on-windows) starts both processes. On Linux, or when the API needs a different environment from the frontend, use two terminals. On Arch Linux, install `aspnet-runtime` and `aspnet-targeting-pack` alongside `dotnet-sdk`.

Start the API from the repository root:

```sh
dotnet run --project server/paprika.Api.csproj --no-launch-profile --urls http://127.0.0.1:5080
```

In a second terminal, from the repository root:

```sh
cd client
bun install --frozen-lockfile
bun run start --host 127.0.0.1
```

Open **http://127.0.0.1:4200**. Angular proxies `/api` to port 5080. Stop each process with Ctrl+C. For Live processing, configure [provider credentials](providers.md) only for the backend.

## Run checks

On Windows, use PowerShell 7 and Python 3. Install the client dependencies first (`bun install --frozen-lockfile` from `client/`). From the repository root, `./scripts/verify.ps1` checks CSharpier formatting, runs backend and offline Python tests, then builds Angular. To run individual checks:

```powershell
dotnet tool restore
dotnet csharpier check .   # Use dotnet csharpier format . to apply fixes.
dotnet test server.Tests
python -m unittest discover -s tests -p 'test_*.py'
cd client
bun run typecheck
bun run build
```

For browser/API tests, install Chromium once from `tests/`:

```sh
bun install --frozen-lockfile
bun run playwright install chromium
```

With both servers running, run `bun run test` from `tests/`, or `./scripts/verify.ps1 -Browser` from the repository root. These tests create packets in the running API. For isolation, set `paprika__DataDirectory` to a fresh local directory **before** starting the API. See [data-directory selection](recovery.md#existing-data) for defaults.

## Continuous integration

On pull requests and pushes to `main`, [Offline regression](../.github/workflows/regression.yml) runs the backend suite and Python discovery above, including paired evaluation. It also checks field review with `bun test tests/field-review.test.ts` from the repository root. It builds the production client and Linux API with .NET SDK 10.0.404 and Bun 1.4.5, then serves them together on loopback in local Simulation with disposable data. For the optional [real OCR tests](tesseract-ocr.md#run-the-real-ocr-tests), use a manual workflow run.

To repeat the Chromium selection from `tests/` against your isolated servers, use the command below. For a single published app on port 5080, set `PAPRIKA_TEST_URL=http://127.0.0.1:5080` first. Leave screenshot and existing-packet overrides unset.

```sh
bun run test reviewer-links.spec.ts field-correction-review.spec.ts clarifications.spec.ts classification-wizard.spec.ts page-drag.spec.ts workflow.spec.ts hosting.spec.ts openapi.spec.ts
```

## Check a release

- **Package acceptance:** [Publish the Windows package](packaging.md), install the test dependencies and Chromium as above, then free port 5080 and run `./scripts/acceptance.ps1` from the root. It starts and stops the package in Simulation using disposable data. Pass `-PackageDirectory` for a non-default build.
- **Upgrade and recovery:** `./scripts/recovery-check.ps1 -SeedPackageDirectory <previous-package>` checks an upgrade from a previous package; `./scripts/durability-check.ps1` tests forced-stop recovery. See [backup and recovery](recovery.md) for prerequisites and what each check verifies.
- **Classification regression:** run the [synthetic classification benchmark](evaluation.md#synthetic-regression-suite). Use [independent held-out labels](evaluation.md#ground-truth) to measure real accuracy.

## Prepare a source release

From the repository root, export the reviewed commit using Python 3 and Git with `archive --mtime` support:

```sh
python3 scripts/source-snapshot.py HEAD paprika-source.tar.gz
```

The archive contains the committed tree under `paprika/`, including locks, build scripts and tests. The exporter excludes Git history and untracked files, refuses to overwrite a file, and prints the commit, tree ID and archive SHA-256. In a new directory containing the archive, verify the exported source:

```sh
tar -xzf paprika-source.tar.gz
cd paprika
docker build --platform linux/amd64 -t paprika:source-check .
bash scripts/check-container.sh paprika:source-check
```

Record the release tag, archive checksum and tested image digest together. Distribute corresponding source with each binary release, including the notices and any corresponding source required for bundled dependencies; the application archive alone does not cover third-party binaries.
