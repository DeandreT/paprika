# paprika

paprika turns a mixed packet of paperwork into reviewed documents. Upload PDFs, images, ZIPs, or supported Office files, check the proposed document types and page groups, then export approved PDFs and a manifest that traces them back to their sources.

## First run on Windows

Install the **.NET 10 SDK**, **Bun 1.4.5**, and **PowerShell 7**. From the repository root in PowerShell 7:

```powershell
./scripts/dev.ps1 -Install
```

Open **http://127.0.0.1:4200** after the first build. Choose **Try demo packet** to walk through review and export, or upload your own files in the default **Simulation** workflow. See [packet intake](docs/api.md#file-limits-and-retries) for supported files and Office setup.

Simulation runs locally without provider keys. It reads embedded PDF text; scans and images without text need manual review. The demo uses a separate synthetic packet.

On later runs, omit `-Install`. Press **Ctrl+C** to stop both the API and the web app.

## Other ways to run

- [Run the API and web app in separate terminals](docs/development.md#run-in-separate-terminals), including on Linux.
- [Build or run the Windows package](docs/packaging.md) to serve the UI and API from one .NET process.
- [Rehearse an upgrade and restore](docs/recovery.md#repeatable-isolated-verification) on Windows with two packages and disposable Simulation data.

## Documentation

For an automated caller, [submit and track a packet](docs/processor-submissions.md) without granting review access. A separate reviewer can [open the exact revision](docs/reviewer-links.md) before the caller [retrieves approved documents](docs/processor-results.md).

- [Start with the task guides](docs/README.md) for packet review, workflow setup, API integration, operations or development.
- [Browse the generated API docs](http://127.0.0.1:5080/docs) while the local API is running.
- [Packet processing diagram: from intake to approved output](docs/workflows-contract.md#packet-processing-path) follows one packet through the worker, review and reference checks, PDF or ZIP download, and optional connector delivery.

## License

Copyright © 2026 Deandre Thomas. Paprika's own code is licensed under the [GNU General Public License, version 3 only](COPYING) (`GPL-3.0-only`). Bundled dependencies retain their [own licenses](THIRD_PARTY_NOTICES.md).
