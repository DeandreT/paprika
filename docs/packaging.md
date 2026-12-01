# Build and run the Windows package

One .NET process serves the Angular UI, PDF preview worker, API and OpenAPI on `http://127.0.0.1:5080`. If you already have a release folder, start at **Run the package**.

## Build from source

Install PowerShell 7, the .NET 10 SDK, and Bun 1.4.5. From the repository root, in a shell without provider credentials:

```powershell
./scripts/publish.ps1
```

The script checks backend formatting, installs frontend dependencies from the lockfile, builds Angular and publishes a framework-dependent Release build to `artifacts/publish-platform`. It won't overwrite existing output. For another build, choose a fresh local directory outside OneDrive:

```powershell
./scripts/publish.ps1 -OutputDirectory ./artifacts/release-2
```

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
