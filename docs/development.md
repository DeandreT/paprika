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

[Windows package and recovery](../.github/workflows/windows-recovery.yml) runs on pull requests and pushes to `main` on `windows-2025`. With SDK 10.0.404 and Bun 1.4.5, it checks assembly guards and runs each checkout's own `scripts/publish.ps1`: the pinned historical commit and the candidate (the merge commit for a pull request). Packages stay on the runner. [Repeat the upgrade and recovery check locally](recovery.md#repeatable-isolated-verification) with two prebuilt packages; the check itself doesn't build anything.

On pull requests and pushes to `main`, [Offline regression](../.github/workflows/regression.yml) runs the backend suite and Python discovery above, including paired evaluation. It also checks field review with `bun test tests/field-review.test.ts` from the repository root. It builds the production client and Linux API with .NET SDK 10.0.404 and Bun 1.4.5, then serves them together on loopback in local Simulation with disposable data. For the optional [real OCR tests](tesseract-ocr.md#run-the-real-ocr-tests), use a manual workflow run.

To repeat the first Chromium selection from `tests/` against your isolated local servers, use the command below. For a single published app on port 5080, set `PAPRIKA_TEST_URL=http://127.0.0.1:5080` first. Leave screenshot, existing-packet and shared sign-in overrides unset. The Guided field correction test uses real task revisions but simulates the shared session in local mode. It doesn't test separate signed-in users in this run.

```sh
bun run test reviewer-links.spec.ts field-correction-review.spec.ts clarifications.spec.ts \
  classification-wizard.spec.ts page-drag.spec.ts workflow.spec.ts workflow-ui.spec.ts \
  platform-operations.spec.ts platform-reference.spec.ts hosting.spec.ts openapi.spec.ts
```

### Isolated operator scenarios

The second local selection exercises the [worklist](operations-platform.md), [connectors](connectors-platform.md) and [quality panel](quality-platform.md). **Use a disposable environment only.** Simulation controls classification, not delivery: the export test writes a real ZIP. Never point these tests at existing connectors, data or accounts. Leave `PAPRIKA_TEST_FOLDER_INBOX` unset outside the runner. Without it, the folder scan and delivery history tests skip. An empty or relative path fails those tests. Supply the absolute path of the fresh, empty inbox only to the Playwright process, not the application or client build.

To run these scenarios independently on Linux, install the frozen dependencies in `client/` and `tests/` and Chromium as above. Start from a clean checkout with no live settings or provider credentials, free port 5080 and run this Bash block from the repository root. Use a local temporary filesystem without symlink ancestors. `env` permits hyphens in the connector IDs.

```bash
(
  set -euo pipefail
  data=$(mktemp -d)
  cleanup() {
    if [[ -n ${api:-} ]]; then
      kill "$api" 2>/dev/null || true
      wait "$api" || true
    fi
    rm -rf "$data"
  }
  trap cleanup EXIT
  trap 'exit 1' INT TERM
  mkdir "$data/inbox" "$data/outbox"
  dotnet publish server/paprika.Api.csproj -c Release -r linux-x64 --self-contained false -o "$data/app"
  (cd client && bun run build --configuration production)
  cp -r client/dist/client/browser "$data/app/wwwroot"
  export PAPRIKA_TEST_URL=http://127.0.0.1:5080
  export PAPRIKA_TEST_API_URL="$PAPRIKA_TEST_URL"
  env HOME="$data" paprika__DataDirectory="$data/packets" paprika__Hosting__Url="$PAPRIKA_TEST_URL" \
    paprika__Mode=Simulation paprika__Operations__Mode=local \
    paprika__Connectors__sample-inbox__Kind=folderIntake "paprika__Connectors__sample-inbox__Root=$data/inbox" \
    paprika__Connectors__sample-outbox__Kind=folderExport "paprika__Connectors__sample-outbox__Root=$data/outbox" \
    dotnet "$data/app/paprika.Api.dll" --contentRoot "$data/app" &
  api=$!
  curl -fsS --retry 60 --retry-connrefused --retry-delay 1 --retry-max-time 60 \
    --max-time 3 "$PAPRIKA_TEST_URL/health/ready"
  kill -0 "$api"
  curl -fsS --max-time 2 "$PAPRIKA_TEST_URL/api/operations-platform/session" | jq -e '.mode == "local"'
  cd tests
  PAPRIKA_TEST_FOLDER_INBOX="$data/inbox" bun run test folder-scan.spec.ts delivery-history.spec.ts \
    operations-worklist.spec.ts model-performance.spec.ts platform-quality.spec.ts --forbid-only
)
```

Check that all five files ran and no case was skipped. CI checks the Playwright JSON report as well as the process exit code. The inbox, outbox and packet store are siblings and are removed after stopping the server.

### Shared sign-in regression

CI also starts a separate copy of the published app on `127.0.0.1:5081` in shared Simulation with fresh data. The Guided correction test signs in as a reviewer limited to `guided-shared-fields` and as an administrator who claims the next revision first. It checks that the second edit survives the conflict and can be saved after the administrator releases the task. This step requires exactly one passing test, not a skip. The workflow generates both sign-in values for that run, disables tracing and removes the temporary data when the app stops. No configured accounts or repository secrets are needed.

## Check a release

- **Package acceptance:** [Publish the Windows package](packaging.md), install the test dependencies and Chromium as above, then free port 5080 and run `./scripts/acceptance.ps1` from the root. It starts and stops the package in Simulation using disposable data. Pass `-PackageDirectory` for a non-default build.
- **Upgrade and recovery:** `./scripts/recovery-check.ps1` with two packages and `-CandidateRevision` checks a pinned upgrade; `./scripts/durability-check.ps1` tests forced-stop recovery. See [backup and recovery](recovery.md#repeatable-isolated-verification) for the commands and prerequisites.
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
