namespace paprika;

public sealed class FolderScans
{
    private const int Limit = 10_000;
    private const int PageSize = 50;
    private readonly Store store;
    private readonly ConnectorCatalog catalog;
    private readonly ConnectorIntake intake;

    public FolderScans(Store store, ConnectorCatalog catalog, ConnectorIntake intake)
    {
        this.store = store;
        this.catalog = catalog;
        this.intake = intake;
        FolderScanLedger.Initialize(store);
    }

    private string Canonical(string id)
    {
        catalog.Configuration(id);
        return catalog
            .All()
            .FirstOrDefault(c =>
                c.Kind == "folderIntake"
                && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)
            )
            ?.Id
            ?? throw new InvalidDataException("A configured folder intake connector is required.");
    }

    private string Root(string id, string binding)
    {
        try
        {
            var root = catalog.Root(id, "folderIntake");
            if (catalog.BindingHash(id) != binding)
                throw new InvalidOperationException(
                    "Folder configuration changed. Restore the original binding before continuing."
                );
            return root;
        }
        catch (Exception e)
            when (e
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            throw new InvalidDataException("Configured folder is unavailable.");
        }
    }

    public FolderScanStatus Status(string id, int page = 1, bool errorsOnly = false)
    {
        if (page < 1 || page > Limit / PageSize)
            throw new InvalidDataException("Page must be between 1 and 200.");
        id = Canonical(id);
        // The generation is consumed before intake. Never give another operator that
        // token with interim counts, even if this batch later ends in cancellation.
        using var lease = Acquire(id);
        using var db = store.Open();
        return StatusUnderLease(id, new FolderScanLedger(db, id), page, errorsOnly);
    }

    private FolderScanStatus StatusUnderLease(
        string id,
        FolderScanLedger ledger,
        int page,
        bool errorsOnly
    )
    {
        var (header, rows) = ledger.Read();
        // Keep the cursor and aggregate counts available for explicit retirement. Never
        // expose an old binding's file names, packet references or workflow to a new one.
        var counts = header?.Finished ?? Counts(rows);
        string? blocked = null;
        if (header is not null)
        {
            try
            {
                Root(id, header.Binding);
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
            {
                rows.Clear();
                blocked =
                    "Original folder unavailable or changed. Restore its configuration and refresh, or finish this scan and start a new one.";
            }
        }
        var matches = rows.Select(
                (r, i) => new FolderScanResult(i + 1, r.Name, r.Status, r.PacketId, r.Error)
            )
            .Where(r => !errorsOnly || r.Error is not null)
            .ToArray();
        return new(
            header?.Id,
            header?.Generation ?? 0,
            header is { Finished: null },
            header?.Finished is null ? blocked : null,
            blocked is null ? header?.Selection : null,
            counts,
            page,
            matches.Length,
            matches.Skip((page - 1) * PageSize).Take(PageSize).ToArray()
        );
    }

    private static FolderScanCounts Counts(List<FolderScanEntry> rows) =>
        new(
            rows.Count,
            rows.Count(r => r.Status == "unsupported"),
            rows.Count(r => r.Status == "pending"),
            rows.Count(r => r.Status == "imported"),
            rows.Count(r => r.Status == "duplicate"),
            rows.Count(r => r.Status == "rejected"),
            rows.Count(r => r.Status == "changed"),
            rows.Count(r => r.Status == "unavailable")
        );

    public async Task<FolderScanStatus> ApplyAsync(
        string id,
        FolderScanRequest request,
        CancellationToken ct,
        string? actor = null
    )
    {
        id = Canonical(id);
        // FileShare.None serializes writers across local processes without holding a SQLite
        // write transaction through packet intake. A crash releases the handle, not the token.
        using var lease = Acquire(id);
        using var db = store.Open();
        var ledger = new FolderScanLedger(db, id);
        var (header, rows) = ledger.Read();
        if (request.ScanId != header?.Id || request.Generation != (header?.Generation ?? 0))
            throw new InvalidOperationException("Scan changed. Refresh before continuing.");
        ct.ThrowIfCancellationRequested();
        if (request.Action == "start")
        {
            if (header is { Finished: null })
                throw new InvalidOperationException("Finish the current scan first.");
            var selection = request.Selection ?? new();
            Validate(selection);
            var binding = catalog.BindingHash(id);
            var root = Root(id, binding);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var observed = Observe(root, budget.Token);
                Root(id, binding);
                ledger.Save(
                    new(Guid.NewGuid().ToString("N"), 1, binding, selection),
                    observed,
                    budget.Token
                );
            }
            catch (OperationCanceledException)
                when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "Observation timed out. Check the folder and retry with fewer entries."
                );
            }
        }
        else
        {
            if (
                request.Action is not ("next" or "retryUnavailable" or "finish")
                || request.Selection is not null
            )
                throw new InvalidDataException(
                    "Use next, retryUnavailable or finish without a selection."
                );
            if (header is null || header.Finished is not null)
                throw new InvalidOperationException("Start a scan first.");
            header = header with { Generation = header.Generation + 1 };
            if (request.Action == "finish")
                ledger.Save(header with { Finished = Counts(rows) }, [], ct);
            else
            {
                Root(id, header.Binding);
                Validate(header.Selection);
                // Consume the generation before the first side effect, even on disconnect.
                ledger.Save(header, null, ct);
                await AdvanceAsync(
                    id,
                    header,
                    ledger,
                    rows,
                    request.Action == "next" ? "pending" : "unavailable",
                    actor,
                    ct
                );
            }
        }
        return StatusUnderLease(id, ledger, 1, false);
    }

    private FileStream Acquire(string id)
    {
        try
        {
            var path = Path.Combine(
                store.Root,
                "folder-scan-" + ReferencePolicies.Hash(id.ToUpperInvariant()) + ".lock"
            );
            return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "Folder scan is busy or unavailable. Refresh before continuing."
            );
        }
    }

    private void Validate(ConnectorImportRequest selection)
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction(deferred: true);
        try
        {
            store.Workflows.Resolve(db, tx, ConnectorIntake.Selection(selection));
        }
        catch (WorkflowException ex)
        {
            if (ex.Code == 400)
                throw new InvalidDataException(
                    "Use the default, a published ID and version, or an exact simulation draft including revision."
                );
            throw new InvalidOperationException(
                "Workflow selection is no longer available. Check its version and revision."
            );
        }
    }

    private static List<FolderScanEntry> Observe(string root, CancellationToken ct)
    {
        var rows = new List<FolderScanEntry>();
        var seen = 0;
        try
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (++seen > Limit)
                    throw new InvalidDataException(
                        "Folder exceeds 10,000 top-level entries. Use a smaller configured folder."
                    );
                if (file is not FileInfo info)
                    continue;
                var supported = PacketIntake.IsSupported(info.Extension.ToLowerInvariant());
                var link = (info.Attributes & FileAttributes.ReparsePoint) != 0;
                rows.Add(
                    new(
                        info.Name,
                        link ? 0 : info.Length,
                        info.LastWriteTimeUtc.Ticks,
                        !supported ? "unsupported"
                            : link ? "rejected"
                            : "pending",
                        Error: supported && link ? "Folder intake cannot read links." : null
                    )
                );
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(
                "Could not observe all folder entries. Check access and retry."
            );
        }
        rows.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        return rows;
    }

    private async Task AdvanceAsync(
        string id,
        FolderScanHeader header,
        FolderScanLedger ledger,
        List<FolderScanEntry> rows,
        string status,
        string? actor,
        CancellationToken ct
    )
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var indices = Enumerable
            .Range(0, rows.Count)
            .Where(i => rows[i].Status == status)
            .OrderBy(i => rows[i].Attempts)
            .Take(100)
            .ToArray();
        foreach (var index in indices)
        {
            ct.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
                break;
            var row = rows[index];
            try
            {
                var result = await ProcessAsync(
                    id,
                    header,
                    row,
                    key: (key, candidate) => ledger.Stage(index, key, candidate),
                    actor,
                    budget.Token
                );
                ledger.Checkpoint(index, result with { Attempts = row.Attempts + 1 });
            }
            catch (OperationCanceledException)
                when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
            {
                ledger.Checkpoint(
                    index,
                    row with
                    {
                        Status = "unavailable",
                        Error = "Batch timed out. Retry this file.",
                        Attempts = row.Attempts + 1,
                    }
                );
                break;
            }
        }
    }

    private async Task<FolderScanEntry> ProcessAsync(
        string id,
        FolderScanHeader header,
        FolderScanEntry row,
        Action<string, string> key,
        string? actor,
        CancellationToken ct
    )
    {
        var unavailable = row with
        {
            Status = "unavailable",
            Error = "File or intake unavailable. Restore access and retry.",
        };
        var changed = row with { Status = "changed", Error = "File changed. Finish and rescan." };
        if (
            Path.GetFileName(row.Name) != row.Name
            || row.Name is "." or ".."
            || row.Name.Contains('\\')
        )
            return row with { Status = "rejected", Error = "Invalid folder file name." };
        var path = Path.Combine(Root(id, header.Binding), row.Name);
        var info = new FileInfo(path);
        bool Matches()
        {
            info.Refresh();
            return info.Exists
                && (info.Attributes & FileAttributes.ReparsePoint) == 0
                && info.Length == row.Length
                && info.LastWriteTimeUtc.Ticks == row.Modified;
        }
        try
        {
            if (!Matches())
                return info.Exists ? changed : unavailable;
            var changedDuringRead = false;
            var result = await intake.ImportFileAsync(
                id,
                header.Selection,
                info,
                ct,
                actor,
                (stagedKey, candidate) =>
                {
                    Root(id, header.Binding);
                    if (!Matches())
                    {
                        changedDuringRead = info.Exists;
                        throw new IOException();
                    }
                    key(stagedKey, candidate);
                }
            );
            if (result.Status == "unavailable")
                return changedDuringRead ? changed : unavailable;
            return row with
            {
                Status = result.Status,
                PacketId = result.PacketId,
                Error = result.Status == "rejected" ? FolderScanIssues.Rejection(result) : null,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return unavailable;
        }
    }
}
