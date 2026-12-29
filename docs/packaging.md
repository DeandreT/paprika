# Build and run the Windows package

One .NET process serves the Angular UI, PDF preview worker, API and OpenAPI on `http://127.0.0.1:5080`. If you already have a release folder, start at **Run the package**.

## Build from source

The formatter requires LF line endings for `.cs`, `.csproj` and `.slnx` files. Fresh checkouts use the repository’s `.gitattributes` rules. Existing Windows checkouts can still contain CRLF even when `git status` is clean. If formatting fails only on line endings, preserve your work and build from a fresh checkout of this revision. No global Git settings need to change.

Install PowerShell 7, the .NET 10 SDK, and Bun 1.4.5. From the repository root, in a shell without provider credentials:

```powershell
./scripts/publish.ps1
```

The script checks backend formatting, installs frontend dependencies from the lockfile, builds Angular and publishes a framework-dependent Release build to `artifacts/publish-platform`. It won't overwrite existing output. For another build, choose a fresh local directory outside OneDrive:

```powershell
./scripts/publish.ps1 -OutputDirectory ./artifacts/release-2
```

## Assemble with an existing API build

Use this optional path to assemble a reviewed revision without a .NET SDK on the assembly machine. It still builds Angular with Bun 1.4.5 and `--frozen-lockfile`. Use PowerShell 7.4 or later, local folders without links or junctions and a clean shell. Keep the inputs separate, read-only during assembly and outside the output. Only use trusted builds, source, restore caches and manifests: hashes detect drift, not a dishonest producer. The build runs source scripts and notice collection reads published assemblies.

On the **producer**, export the exact tracked tree (for example, extract the `paprika/` folder from `scripts/source-snapshot.py` output as `source/`). No `.git`, generated files or line-ending conversion. Publish from a separate clean copy of that revision into an empty `api/` using the normal framework-dependent Release settings. For a build without Git metadata, set `-p:SourceRevisionId=$revision` when publishing so the DLL's informational version ends with the full commit. Retain the same publish's `server/obj/project.assets.json` as `restore.json`, plus the corresponding global NuGet package cache, including hidden metadata files. Don't edit the assets JSON to change paths.

From the packaging checkout with the reviewed commit available in local Git history, record the evidence at build time. Use the full lowercase commit ID for `$revision`. Keep the manifest outside the exported source and publish folders.

```powershell
$inputs = @{
    Revision = $revision
    SourceDirectory = './source'
    PublishDirectory = './api'
    RestoreAssets = './restore.json'
    PackageCache = './packages'
    BuildManifest = './build.json'
}
./scripts/packaging/new-build-manifest.ps1 @inputs
```

The producer compares source bytes with the Git tree and checks each published package runtime file, extracted nuspec and collected license or notice against entries in the trusted restore's `.nupkg` archives. Supply the complete global package folders from that restore on both machines, including those archives and `.nupkg.metadata`. Use an unmodified, runtime-independent publish (no trimming or ahead-of-time compilation).

`build.json` contains `revision`, `source` and `publish` (file maps keyed by exact slash-separated relative paths), `restoreAssets` (the JSON file hash) and `packages` (archive hashes keyed by package ID/version). All hashes are hex SHA-256. These archive hashes bind the transfer, not the origin of the packages. The NuGet `contentHash` from the trusted restore is checked separately against restore assets and published dependencies; signed archives can have a different raw hash.

Transfer the manifest over a trusted channel. Don't regenerate it from received files. Independently select the expected revision on the **assembler**, set `$inputs` as above with the local input locations, and run:

```powershell
./scripts/publish.ps1 @inputs -OutputDirectory ./release
```

The assembler checks the staged file sets, DLL revision, runtime assets, dependency hashes and local NuGet cache metadata. It ignores the producer's cache paths. It builds the UI in a disposable copy beside the new output, collects notices and copies the launcher and guides for that snapshot. Only the finished package is moved into place. Neither the source export, private build evidence nor package cache belongs in the release. Keep the build evidence separately and follow the review steps in `THIRD_PARTY_NOTICES.md` before distribution.

Run `./scripts/packaging/test-assembly.ps1` for synthetic input checks without restoring or building.

## Run the package

Copy the **entire release folder** to the target Windows machine. Install PowerShell 7 and the **.NET 10 ASP.NET Core Runtime**; Bun and the SDK aren't needed. Stop any development API on port 5080, then run this from the release folder:

```powershell
./run-published.ps1
```

Open **http://127.0.0.1:5080** and choose **Try demo packet**, or upload PDF, PNG, JPEG, ZIP, DOCX or XLSX files. See [Office intake](office-intake.md) to configure the separate LibreOffice dependency. Health is at `/api/health`; browse the generated API docs at `/docs`. Press Ctrl+C to stop. To launch the same package from a source checkout, use `./scripts/run-published.ps1 -PackageDirectory ./artifacts/publish-platform`.

The default Simulation workflow reads embedded text locally without credentials. [Configure Tesseract](tesseract-ocr.md) to read scans locally. For Live processing, inject any selected provider secrets only into the runtime process, select a published Live workflow and use approved inputs. [Provider configuration](providers.md) lists settings and the data sent to each service.

## Preserve packet data on upgrade

Packet data is stored separately from the release, normally in `%LOCALAPPDATA%/paprika`. An existing legacy database may be reused. Set `paprika__DataDirectory` to choose a different local directory before starting. Don't run two instances against the same directory.

Stop all writers and [back up the installation](recovery.md) **before** upgrading. For a legacy service, [migrate its settings and confirm which data directory it will open](recovery.md#upgrade-from-paperworkclassifier). Rollback requires the earlier binary and a pre-upgrade backup restored to a fresh directory.

Included with the release: [configure workflows](workflows.md), [set up shared review](operations-platform.md), [connect intake and delivery](connectors-platform.md), and [inspect durable queues](wolverine.md).
