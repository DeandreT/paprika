using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace paprika;

internal enum GraphSyncAction
{
    Sync,
    Retry,
    Resync,
    AcknowledgeMissing,
    RecoverWait,
}

internal sealed class GraphMailboxSync(
    Store store,
    ConnectorCatalog catalog,
    GraphMailboxLedger ledger,
    GraphMailboxIntake intake,
    IDataProtectionProvider protection,
    Func<string, GraphMailboxSource, IGraphMailboxTransport> create
)
{
    internal GraphMailboxStatus Status(string id, long? before = null) =>
        ledger.Status(GraphMailboxOptions.Read(catalog, id).SourceKey, before);

    internal async Task<GraphMailboxStatus> RunAsync(
        string id,
        GraphSyncAction action,
        string actor,
        CancellationToken ct,
        string? acknowledgementId = null
    )
    {
        var options = GraphMailboxOptions.Read(catalog, id);
        var source = options.SourceKey;
        using var lease = ledger.Acquire(source);
        var progress = ledger.Load(source);
        var beforeDeadline = progress.NotBefore > store.Clock.GetUtcNow();
        if (action == GraphSyncAction.RecoverWait)
        {
            if (
                !progress.RecoveryRequired
                || acknowledgementId is null
                || progress.RecoveryId != acknowledgementId
                || beforeDeadline
            )
                throw new WorkflowException(
                    409,
                    "No matching provider hold eligible for recovery."
                );
            // Releasing a hold is separate from retrying. Consume this authorization durably
            // without issuing any requests. Even a lost HTTP response cannot reuse it.
            progress.RecoveryRequired = false;
            progress.RecoveryId = null;
            progress.NotBefore = null;
            ledger.Save(source, progress);
            return ledger.Status(source);
        }
        if (beforeDeadline || progress.RecoveryRequired)
        {
            if (action is GraphSyncAction.AcknowledgeMissing or GraphSyncAction.Resync)
                throw new WorkflowException(409, "Provider wait is still active.");
            return ledger.Status(source);
        }
        switch (action)
        {
            case GraphSyncAction.Sync when progress.State is "blocked" or "resyncRequired":
                return ledger.Status(source);
            case GraphSyncAction.Retry when progress.State == "resyncRequired":
                throw new WorkflowException(409, "Start a history resync for the expired cursor.");
            case GraphSyncAction.Resync:
                if (progress.State != "resyncRequired" || progress.PendingPage is not null)
                    throw new WorkflowException(409, "Only an expired cursor can be reset.");
                progress = new(); // Keep every occurrence and packet receipt.
                break;
            case GraphSyncAction.AcknowledgeMissing:
                if (
                    progress.Failure != nameof(GraphFailure.NotFound)
                    || progress.PendingMessageKey is not { } key
                    || acknowledgementId is null
                    || progress.MissingAcknowledgementId != acknowledgementId
                    || ledger.Completed(progress.EventKey)
                )
                    throw new WorkflowException(409, "No matching missing event to acknowledge.");
                ledger.Record(
                    progress,
                    new(source, key, "missingAcknowledged", null, [], store.Clock.GetUtcNow())
                );
                break;
        }

        // A retry can change what is missing even on the same immutable message. Revoke
        // the previous decision before observing anything new, including on cancellation.
        if (progress.MissingAcknowledgementId is not null)
        {
            progress.MissingAcknowledgementId = null;
            ledger.Save(source, progress);
        }
        progress.NotBefore = null;
        progress.Failure = null;
        try
        {
            // Check publication before any provider access. Store.Accept resolves the exact
            // selection again in its transaction, protecting against concurrent catalog edits.
            using (var db = store.Open())
            using (var tx = db.BeginTransaction(deferred: true))
                store.Workflows.Resolve(db, tx, options.Workflow);
            var transport = create(id, options.Source);
            await ProcessPageAsync(options, transport, progress, actor, ct);
        }
        catch (GraphMailboxException error)
        {
            var transient = error.Failure is GraphFailure.Throttled or GraphFailure.Transient;
            progress.Failure = error.Failure.ToString();
            progress.State =
                error.Failure == GraphFailure.CursorExpired && progress.PendingPage is null
                    ? "resyncRequired"
                : transient && !error.Wait.RecoveryRequired ? "waiting"
                : "blocked";
            var floor = transient
                ? store
                    .Clock.GetUtcNow()
                    .AddSeconds(error.Failure == GraphFailure.Throttled ? 60 : 30)
                : (DateTimeOffset?)null;
            progress.NotBefore = error.Wait.Merge(new(floor)).NotBefore;
            progress.RecoveryRequired = error.Wait.RecoveryRequired;
            if (progress.RecoveryRequired)
                progress.RecoveryId = Guid.NewGuid().ToString("N");
            else if (error.Failure == GraphFailure.NotFound && progress.PendingLocator is not null)
                progress.MissingAcknowledgementId = Guid.NewGuid().ToString("N");
        }
        catch (WorkflowException)
        {
            progress.Failure = "WorkflowUnavailable";
            progress.State = "blocked";
        }
        catch (CryptographicException)
        {
            // Never silently discard pending work if the host loses its protection keys.
            progress.Failure = "CheckpointProtection";
            progress.State = "blocked";
        }
        ledger.Save(source, progress);
        return ledger.Status(source);
    }

    private async Task ProcessPageAsync(
        GraphMailboxOptions options,
        IGraphMailboxTransport transport,
        GraphCheckpoint progress,
        string actor,
        CancellationToken ct
    )
    {
        var source = options.SourceKey;
        var protector = protection.CreateProtector("paprika.Mailbox.v1", source);
        GraphDeltaPage page;
        if (progress.PendingPage is null)
        {
            var cursor = progress.Cursor is null ? null : protector.Unprotect(progress.Cursor);
            page = await transport.ReadDeltaAsync(cursor, options.PageSize, ct);
            if (string.IsNullOrEmpty(page.Cursor) || (!page.IsDeltaLink && page.Cursor == cursor))
                throw new GraphMailboxException(GraphFailure.InvalidResponse);
            var pending = protector.Protect(JsonSerializer.Serialize(page, Contract.Json));
            progress.PendingPage = pending;
            progress.PageId = Guid.NewGuid().ToString("N");
            progress.Count = page.Messages.Count;
            progress.State = "more";
            ledger.Save(source, progress);
        }
        else
        {
            page = JsonSerializer.Deserialize<GraphDeltaPage>(
                protector.Unprotect(progress.PendingPage),
                Contract.Json
            )!;
        }

        // A provider may exceed its requested page size. Keep the excess for the next call.
        progress.State = "more";
        var budget = options.PageSize;
        while (progress.Position < page.Messages.Count && budget-- > 0)
        {
            ct.ThrowIfCancellationRequested();
            var message = page.Messages[progress.Position];
            progress.PendingMessageKey = GraphMailboxIntake.MessageKey(source, message.Id);
            await intake.ImportAsync(options, transport, message, progress, actor, ct);
            progress.Position++;
            progress.PendingMessageKey = null;
            progress.PendingLocator = null;
            ledger.Save(source, progress);
        }
        if (progress.Position != page.Messages.Count)
            return;
        progress.Cursor = protector.Protect(page.Cursor);
        progress.State = page.IsDeltaLink ? "current" : "more";
        progress.PendingPage = null;
        progress.PageId = null;
        progress.Count = progress.Position = 0;
    }
}
