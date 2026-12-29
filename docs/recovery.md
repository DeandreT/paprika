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

To repeat [Windows CI](../.github/workflows/windows-recovery.yml), use Windows, PowerShell 7.4+, the .NET 10 ASP.NET Core runtime, Python 3 with SQLite on `PATH` as `python`, a free loopback port 5080 and local temporary space for two package copies. Use trusted, complete [Windows packages](packaging.md), not bare API builds. The previous package must be from `fcacb62df6cf3857172b6b453d784dd320c60f6b`. Set the candidate revision to its full commit ID (`git rev-parse HEAD` below assumes the candidate package matches this checkout). From the candidate repository root:

```powershell
./scripts/recovery-check.ps1 -SeedPackageDirectory './artifacts/previous package' `
    -PackageDirectory './artifacts/candidate package' -CandidateRevision (git rev-parse HEAD)
```

The runner needs no build, credentials or existing application data. It copies the packages into fresh paths containing spaces, checks the DLL revisions, launcher, UI, documentation and notice inventories, then starts each copied `run-published.ps1` from outside its package. It checks the listener belongs to that launcher, the served index matches the package, and the API reports Simulation. Revision metadata checks identity, not authenticity.

1. The previous version creates two synthetic packets, saves reviews, approves both and produces downloads and simulated deliveries. The candidate opens that same data tree. The check compares the complete original and export file sets, all approved PDF and ZIP bytes, history and delivery receipts against the historical results.
2. With its own host stopped, the runner backs up the upgraded tree and restores into a different directory. It compares every path, length and SHA-256, moves the original out of the way and checks both packets again through the API. The packaged [storage check](storage.md#report-and-exit-status) must return `clean` before and after upgrade, on the backup and restored data, without changing files. Separate disposable copies with a changed original, approved bundle or backup delivery must report `findings`. Restore must reject tampering and unsafe manifest paths.
3. After restore, a new run uses `transient-once`. Two attempts and a duplicate submission must yield one delivery ID and one new local ZIP with one matching receipt. Its recorded SHA-256 must match the download before and after another restart. This tests local simulation, not a remote acknowledgment, cloud recovery or a crash during retry.

The harness force-stops only its test processes and uses SQLite to checkpoint its own synthetic databases before taking stopped baselines. It never discards journals or repairs a backup. It removes its temporary tree on exit. Without `-CandidateRevision`, the older DLL-only smoke mode skips pinned identity, launcher and historical approved-byte checks. It isn't equivalent to CI.

For a separate forced-stop retry exercise, use a clean shell without provider settings:

```powershell
./scripts/durability-check.ps1 -PackageDirectory './artifacts/candidate package'
```

`durability-check.ps1` force-stops its own process during a retry. A read-only SQLite probe confirms a pending envelope for that generation and no matching dead letter before backup. After restore, it checks further attempts, exhaustion, dead-letter persistence and operator replay without changing approved history.
