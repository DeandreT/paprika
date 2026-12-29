# Packet artifact storage

`paprika__Storage__Provider` is `filesystem` (default) or `azureblob`. Azure requires `paprika__Storage__Container` (a pre-created, private container) and **one** of `paprika__Storage__ServiceUri` (HTTPS Blob service URL, system-assigned managed identity) or `paprika__Storage__ConnectionString` (secret). For Azurite use a connection string and `localhost`, a loopback IP, or the Docker service name `azurite`.

Blob keys start with `packets/<packetId>/originals/` or `packets/<packetId>/exports/<revision>/`. Display names and submitted document IDs are never used as storage paths.

For an Azure smoke test use `paprika__Storage__Provider=AzureBlob` (case-insensitive). The original is `packets/<packetId>/originals/<sourceId>.<ext>`; its recoverable working copy is `<DataDirectory>/<packetId>/<sourceId>.<ext>`. The approved bundle is `packets/<packetId>/exports/<revision>/packet-<sha256>.zip` (an additional evidence digest is included for platform workflows). Each PDF is `.../document-001-<sha256>.pdf`, etc. Requesting the bundle also materializes every PDF. The API never redirects a client to the container.

## Operating contract

- Keep `paprika__DataDirectory` on a durable, private volume in **both** modes. SQLite holds packets, jobs, approved-export receipts and the storage location. Reviewed metadata, OCR, local work files, delivery receipts and other platform outputs can contain sensitive content regardless of byte-storage provider. Preserve single-instance access and protect the volume and backups with encryption and OS access controls.
- New intake publishes unchanged attachments and validated review sources before committing the packet and job. ZIP members and rendered PDFs used for review are stored alongside the attachments; a top-level native file is stored once. Filesystem sources retain the `<packetId>/<sourceId>.<ext>` layout. Azure downloads use the authoritative Blob. Processing tools may reuse a local hash-verified working file; after eviction they fetch and verify it before use. Legacy sources with no provider marker still use their existing local originals.
- The first startup binds the data root to its selected provider and, for Blob, its service and container. Credentials can rotate. Changing these settings is **not** a migration mechanism; use a new data root for a new installation. No background migration or fallback occurs.
- Use a dedicated private container with anonymous access disabled at account level. Grant the application identity container-properties read and blob read/create permissions; the application does not need delete permission. Use TLS for Azure, restrict network access, protect connection strings with a secret store, and use managed identity where available. Blob creation is conditional; the application never overwrites an existing artifact. Account WORM/immutability policy and administrator access are separate controls.
- Approved downloads check the current approval and applicable release gates inside the same SQLite writer transaction that selects or creates the receipt. Stored bytes are checked against the receipt before serving. PDFs embedded in the canonical ZIP are exactly the individually downloadable bytes. Changed evidence on the same revision creates a separate immutable ZIP. Missing or corrupt authoritative bytes fail the request; restore them rather than deleting receipts. Delivery-specific snapshots (e.g. ZIPs containing a receipt or connector provenance) retain their own existing retention and storage rules.

## Archive and retention

Logical archive preserves originals, exports, jobs and history. Filesystem permanent purge, only when existing policy, authorization and dependency checks permit it, removes the packet directory (including every cached export) and its SQLite receipts. Azure permanent purge is **blocked**: ordinary Blob deletion cannot attest that versions, snapshots, soft-deleted bytes and legal holds have all been resolved. Use a separately reviewed account-level retention/erasure process. Do not configure automatic expiry or tier artifacts to an offline tier while packets or backups depend on them.

SQLite and object storage are separate durability domains. If interrupted between an immutable write and the SQLite commit, unreferenced objects or working files can remain. Retry the operation normally: uncommitted exports have content-addressed names and are never adopted without verifying their content. No automatic garbage collector removes bytes. To inventory remnants, stop all writers, take coordinated backups, compare packet/source IDs and export receipts in SQLite to the object inventory, and account for backups, delivery snapshots, retention policy and legal holds before operator removal.

## Offline storage check

Stop **all** writers, including retention and intake, and keep them stopped. Use trusted, access-controlled local directories with regular files only, not network shares, links or a changing tree. From the published package, choose one input:

```text
dotnet paprika.Api.dll storage-check --data-directory ./stopped-data --json
dotnet paprika.Api.dll storage-check --backup-directory ./before-upgrade --json
dotnet paprika.Api.dll storage-check --backup-directory ./before-upgrade --blob-inventory ./inventory.json --json
```

From source, replace `dotnet paprika.Api.dll` with `dotnet run --project server/paprika.Api.csproj --no-launch-profile --`. Omit `--json` for text. There is no default data path. Run the check before upgrading, against the complete backup before restoring, and against the stopped restored directory before starting the application. This is not a backup, a restore, or authorization to delete unreferenced files.

The command runs before host creation. It doesn't listen on a port, load application configuration, contact storage, create a database, migrate, checkpoint, extract files or repair data. It cannot prove the application is stopped. It checks an existing `jobs.sqlite` using immutable read-only SQLite and `quick_check`. **Nonempty WAL or rollback journals prevent verification**: immutable reads can miss committed work. Preserve all files together and obtain a consistent, cleanly stopped recovery point through the normal recovery process. Never discard a journal to make a check pass.

### What is compared

- Current packet records, including logical archives, describe authoritative attachments and review sources. A native attachment shared with its preview counts once. ZIP members and converted previews have their own identities. Legacy originals without a provider marker remain local; an absent historical digest cannot establish integrity. Missing bytes and missing digest evidence are reported independently.
- Every committed export receipt, including earlier revisions, evidence variants and `packet-fields-v…` bundles, determines a physical filename by inserting the receipt digest before the extension. The checker doesn't demand an export that was never requested. For hash-matching local bundles it checks manifest identity, revision, source and attachment membership, document numbering and names, required entry presence and embedded PDF hashes against the corresponding ordinal receipts. It doesn't rerun workflow gates, interpret evidence or render PDFs.
- Missing Blob working copies are normal. A mismatching working copy is a separate `cacheChanged` finding, not proof of lost remote bytes. A `purgeInterrupted` finding still requires reconciliation of remaining references. Completed purges require no originals; `purgeResidual` identifies leftover state. Unexpected files under packet directories, orphan packet directories and unreferenced inventory objects are findings, never removal instructions.
- `--backup-directory` expects a `paperwork-backup-1` `manifest.json` and its `data/` tree. Every listed file must match its length and SHA-256, and unlisted files are reported. This includes delivery and other platform files that aren't packet artifacts. A backup-layer finding and a receipt-layer finding can refer to the same file. Backup hashes detect differences, not authenticity. The checker doesn't reconcile other application tables or external delivery destinations.

### Offline Blob inventory

Supply `--blob-inventory FILE` with either mode for a Blob installation. Without it, Blob coverage is limited, not missing. Use a protected UTF-8 JSON inventory of **all current objects** in the dedicated container, captured independently while writers were stopped. Example structure with synthetic values:

```json
{
  "format": "paprika-blob-inventory-1",
  "location": "https://example.invalid/synthetic",
  "recoveryPoint": "2025-05-01T00:00:00Z",
  "complete": true,
  "objects": [
    {
      "key": "packets/0123456789abcdef0123456789abcdef/originals/native.pdf",
      "length": 3,
      "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
    }
  ]
}
```

`location` must exactly match the service/container URI recorded in `artifact_location` without credentials or query parameters. Use exact case-sensitive slash-separated object names, nonnegative integer byte lengths and 64 hexadecimal SHA-256 characters, not ETags. Duplicate or unsafe keys, incomplete inventories, mismatched bindings and malformed timestamps are errors. `recoveryPoint` is an ISO 8601 instant with an explicit offset, no more than five minutes in the future. For coordinated backups, use the local manifest's `createdAt` instant as the common recovery-point label while all writers remain stopped. For a standalone data directory the operator must establish that the inventory is contemporaneous; SQLite doesn't record that timestamp.

`inventoryMatched` is a **metadata comparison only**. A clean comparison does not independently establish inventory completeness, verify remote content or embedded PDFs, or account for object versions, snapshots or holds. Compare actual restored object bytes separately as described in [recovery](recovery.md#azure-blob-backup-and-restore). Never include credentials in an inventory or publish it with a report.

### Report and exit status

`--json` writes one `paprika-storage-check-1` object to standard output, including for argument and input errors. Example:

```json
{
  "format": "paprika-storage-check-1",
  "status": "findings",
  "counts": {
    "packets": 1, "verified": 1, "embeddedVerified": 0, "backupVerified": 0,
    "inventoryMatched": 0, "cacheVerified": 0, "cacheChanged": 0,
    "missing": 1, "changed": 0, "extra": 0, "unverifiable": 0,
    "inconsistent": 0, "errors": 0
  },
  "findings": [{"code": "missing", "kind": "original", "reference": 1}],
  "omitted": 0
}
```

| Exit | `status` | Meaning |
|---|---|---|
| 0 | `clean` | All applicable comparisons completed without findings. |
| 1 | `findings` | Missing, changed, extra, inconsistent or damaged cache evidence. Investigate before proceeding. |
| 2 | `error` | Unsafe, invalid or incomplete execution. Counts may be partial. Check the reported phase, inputs and limits. |
| 3 | `limited` | Only coverage gaps, such as legacy data or no Blob inventory. Obtain independent evidence. |

Precedence is 2, then 1, then 3, then 0. Counts describe checks, not distinct incidents. `verified` counts matching local authoritative file hashes; embedded, manifest, inventory and cache checks are separate. Findings use fixed codes and kinds. `reference` groups findings by one-based packet position (`packets` ordered by `rowid`) within this run, or by one-based manifest entry for a listed backup file; zero means no reference. It isn't a durable identifier. No packet IDs, filenames, locations, hashes, document text or exception details are printed. Up to 100 details are returned; `omitted` counts the remainder.

Safety limits include 200,000 scanned entries and 200,000 records per primary index, 64 directory levels, 1,024-character relative keys, 32 MiB per JSON input or packet, and comment-free local export ZIPs with at most 4,096 entries, a 1 MiB central directory and 1 GiB declared expansion. Exceeding a resource limit prevents a clean result. The checker is intended for trusted Paprika installations and backups, not arbitrary databases or archives.

## Backup and restore

Use the [filesystem backup and restore procedure](recovery.md) for locally stored artifacts. With Azure Blob, use the [coordinated container and local-tree procedure](recovery.md#azure-blob-backup-and-restore); restoring the local backup alone cannot recover the authoritative bytes.
