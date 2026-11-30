# Offline backup and recovery

For **filesystem storage**, the stopped data directory contains the originals, immutable exports and SQLite receipts. Use [Back up](#back-up) and [Restore to a new directory](#restore-to-a-new-directory). For **Azure Blob storage**, follow the [two-part backup and restore](#azure-blob-backup-and-restore): the container and local tree must describe the same recovery point.

Run the scripts from the repository root with PowerShell 7 on Windows. Stop **every writer using the data directory** before backup or restore, and keep it stopped until the operation completes. These are offline filesystem copies, not SQLite online snapshots. The scripts reject a listener on the application's fixed port 5080 and the backup script rejects files held open exclusively, but those checks cannot prove that another process isn't writing. Do not start a server during either copy.

Keep runtime data and backups on local, access-controlled storage outside OneDrive. Backups contain private originals, extracted content, review history and simulated delivery data. The manifest contains lengths and SHA-256 hashes for corruption detection; it is not a signature or protection against someone replacing both the files and manifest. Restore only trusted backups.

## Back up

```powershell
./scripts/backup.ps1 -OutputDirectory "$env:LOCALAPPDATA/Backups/paprika-before-upgrade"
```

Choose a new destination outside the source directory. The complete data tree is copied, including `jobs.sqlite`, any SQLite WAL/SHM files left by the stopped application, source files and `deliveries` (outbox database and ZIP artifacts). Every file receives a length and SHA-256 entry in `manifest.json`. A staging directory is published only after copying completes.

Without `-DataDirectory`, backup uses `paprika__DataDirectory` or the [default data directory](#existing-data). For a root selected through another configuration provider, pass its actual path explicitly. The manifest format remains `paperwork-backup-1`.

The full tree includes active Wolverine inbox/outbox, scheduled retry and dead-letter state. Legacy `deliveries/outbox.sqlite` may remain as historical data after migration; the consolidated database is authoritative. Do not restore just the legacy outbox or run an old binary on upgraded data. For rollback, restore a complete pre-upgrade backup into a fresh directory.

## Restore to a new directory

```powershell
./scripts/restore.ps1 -BackupDirectory "$env:LOCALAPPDATA/Backups/paprika-before-upgrade" -DataDirectory "$env:LOCALAPPDATA/paprika-recovered"
$env:paprika__DataDirectory = "$env:LOCALAPPDATA/paprika-recovered"
# Start the published application with this environment variable.
```

Existing destinations are never overwritten. Restore verifies every manifest file before copying and verifies the copied bytes again before publishing the new directory. Reparse points, including those in ancestors, are rejected. Manifest paths must be relative canonical segments: traversal, absolute paths, alternate streams, duplicate paths, device names and trailing-dot/space aliases are rejected. Failed operations clean their own staging directory. The trusted local directories must not be changed concurrently during validation/copying.

Source records, saved revisions and delivery snapshots store identifiers rather than absolute paths. Restoring to a new root preserves the original bytes and immutable delivery artifacts without rewriting JSON or SQLite.

## Azure Blob backup and restore

The scripts copy and verify the **local tree** as above. The switches below acknowledge the separate object backup and restore; neither script contacts Azure.

1. **Back up the objects.** Stop the application, retention tools and every other writer. Back up **all** objects in the dedicated private container, preserving exact keys and bytes. In a protected manifest, record the recovery point, account/service and container identity, and each object's name, length and SHA-256.
2. **Back up the matching local tree** while all writers are still stopped. For example, if the app's data root is set in the environment:

   ```powershell
   ./scripts/backup.ps1 -DataDirectory $env:paprika__DataDirectory -OutputDirectory "$env:LOCALAPPDATA/Backups/paprika-before-upgrade" -CoordinatedBlobBackup
   ```

   Keep both backups together. A local cache, object version history alone, an empty container or a copy of `jobs.sqlite` is not a recovery point.
3. **Restore and verify the objects.** With all writers stopped, restore the matching objects to the recorded service URI and private container. Verify their names, lengths and hashes against the protected manifest before restoring the local tree.
4. **Restore the local tree to a new directory.**

   ```powershell
   ./scripts/restore.ps1 -BackupDirectory "$env:LOCALAPPDATA/Backups/paprika-before-upgrade" -DataDirectory "$env:LOCALAPPDATA/paprika-recovered" -CoordinatedBlobRestore
   $env:paprika__DataDirectory = "$env:LOCALAPPDATA/paprika-recovered"
   ```

   Configure the [same storage provider and location](storage.md#operating-contract) with valid credentials and start only the recovered installation. Verify an original download and the approved ZIP/PDF hashes against the recovery point before reopening access. Retain the restored local tree: it can include pre-upgrade originals, local delivery artifacts and platform outputs.

## Upgrade from PaperworkClassifier

Back up the stopped installation before upgrading. Use the matching package launcher; update service commands and references to `server/paprika.Api.csproj` and `paprika.Api.dll`.

- **Configuration:** rename the `Paperwork` section to `paprika`, including provider keys, paths, connectors, hosting and operations. For example, `Paperwork:Mode` becomes `paprika:Mode` and `Paperwork__Mode` becomes `paprika__Mode`. Old keys are not aliases. Update secret-profile environment mappings; profile and alias names are local labels. `OPENAI_API_KEY` is unchanged. Test/service harness variables use `PAPRIKA_*` instead of `PAPERWORK_*`.
- **Clients:** send `X-paprika: 1` on mutations; `X-PaperworkClassifier: 1` is accepted for older clients. Neither header authenticates a caller. The renamed session cookie requires shared-mode users to sign in again.
- **Persisted identities:** keep the existing backup format, prompt-version identifiers, delivery idempotency prefixes, `PaperworkClassifier.*` durable message names and fault-finalization header. Rewriting them can break history, deduplication, pending retries or dead-letter replay.

### Existing data

`paprika__DataDirectory` (or `paprika:DataDirectory`) overrides default selection. Migrate any explicit `Paperwork__DataDirectory` setting. On Windows the default is `%LOCALAPPDATA%/paprika`. If that folder lacks `jobs.sqlite` and `%LOCALAPPDATA%/PaperworkClassifier` contains it, the application uses the legacy folder in place. When both contain databases, `paprika` wins. Nothing is automatically renamed, merged or copied. To move or roll back, [restore the appropriate backup to a fresh directory](#restore-to-a-new-directory).

## Repeatable isolated verification

Use published packages, Python 3 and a free port 5080. From the repository root:

```powershell
./scripts/recovery-check.ps1 -PackageDirectory ./artifacts/publish-platform -SeedPackageDirectory ./artifacts/publish-workflows
./scripts/durability-check.ps1 -PackageDirectory ./artifacts/publish-platform
```

Both scripts use disposable Simulation data and only their own processes. `recovery-check.ps1` seeds a reviewed packet and simulated delivery, restores to a fresh directory, removes the original test tree and checks hashes, history, export provenance, fresh processing and delivery. It rejects modified backups and unsafe manifest paths. Regenerated export timestamps can differ; retained artifacts are checked byte-for-byte. The optional seed package uses its own DLL, configuration prefix and request marker.

`durability-check.ps1` force-stops its own process during a retry. A read-only SQLite probe confirms a pending envelope for that generation and no matching dead letter before backup. After restore, it checks further attempts, exhaustion, dead-letter persistence and operator replay without changing approved history.
