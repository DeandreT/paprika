namespace paprika;

internal static class GraphMailboxEndpoints
{
    internal static void AddGraphMailbox(this IServiceCollection services)
    {
        services.AddSingleton<GraphMailboxClient>();
        services.AddSingleton<Func<string, GraphMailboxSource, IGraphMailboxTransport>>(provider =>
            provider.GetRequiredService<GraphMailboxClient>().Create
        );
        services.AddSingleton<GraphMailboxLedger>();
        services.AddSingleton<GraphMailboxIntake>();
        services.AddSingleton<GraphMailboxSync>();
    }

    internal static void MapGraphMailbox(this IEndpointRouteBuilder app)
    {
        // Global connector endpoints retain OperationsAccess's administrator-only default.
        var api = app.MapGroup("/api/connectors/{id}").WithTags("Connectors");
        api.MapGet("/status", (string id, long? before, GraphMailboxSync sync) =>
                TypedResults.Ok(sync.Status(id, before))
            )
            .WithName("MailboxStatus")
            .WithSummary("Read mailbox progress and up to 50 receipts before a sequence number.");
        MapAction("/sync", GraphSyncAction.Sync, "Process one bounded mailbox delta page.");
        MapAction(
            "/retry",
            GraphSyncAction.Retry,
            "Retry after correction, respecting provider waits."
        );
        MapAction(
            "/resync",
            GraphSyncAction.Resync,
            "Restart expired folder history, retaining receipts."
        );
        void MapAction(string path, GraphSyncAction action, string summary) =>
            api.MapPost(
                    path,
                    async (
                        string id,
                        GraphMailboxSync sync,
                        HttpContext context,
                        CancellationToken ct
                    ) =>
                        TypedResults.Ok(
                            await sync.RunAsync(id, action, OperationsAccess.Actor(context), ct)
                        )
                )
                .WithName($"Mailbox{action}")
                .WithSummary(summary);
        MapDecision(
            "/acknowledge-missing/{acknowledgementId}",
            GraphSyncAction.AcknowledgeMissing,
            "Accept loss of this missing event using its current missingAcknowledgementId."
        );
        MapDecision(
            "/recover-wait/{acknowledgementId}",
            GraphSyncAction.RecoverWait,
            "Release the current provider hold using recoveryId after its minimum wait. Retry separately."
        );
        void MapDecision(string path, GraphSyncAction action, string summary) =>
            api.MapPost(
                    path,
                    async (
                        string id,
                        string acknowledgementId,
                        GraphMailboxSync sync,
                        HttpContext context,
                        CancellationToken ct
                    ) =>
                        TypedResults.Ok(
                            await sync.RunAsync(
                                id,
                                action,
                                OperationsAccess.Actor(context),
                                ct,
                                acknowledgementId
                            )
                        )
                )
                .WithName($"Mailbox{action}")
                .WithSummary(summary);

        api.MapGet(
                "/receipts/{sequence}/locator",
                (
                    string id,
                    long sequence,
                    ConnectorCatalog catalog,
                    GraphMailboxLedger ledger,
                    HttpContext context
                ) =>
                    Locator(
                        context,
                        ledger.ReceiptLocator(
                            GraphMailboxOptions.Read(catalog, id).SourceKey,
                            sequence
                        )
                    )
            )
            .WithName("GetMailboxReceiptLocator")
            .WithSummary("Resolve a receipt to protected provider IDs locally as administrator.")
            .Produces<GraphLocator>()
            .Produces(404);
        api.MapGet(
                "/pending/{pendingEventId}/locator",
                (
                    string id,
                    string pendingEventId,
                    ConnectorCatalog catalog,
                    GraphMailboxLedger ledger,
                    HttpContext context
                ) =>
                    Locator(
                        context,
                        ledger.PendingLocator(
                            GraphMailboxOptions.Read(catalog, id).SourceKey,
                            pendingEventId
                        )
                    )
            )
            .WithName("GetMailboxPendingLocator")
            .WithSummary(
                "Resolve the current pending event to protected provider IDs locally as administrator."
            )
            .Produces<GraphLocator>()
            .Produces(404);

        app.MapGet("/api/packets/{packetId}/mailbox-source", Source)
            .WithTags("Connectors")
            .WithName("GetMailboxSource")
            .WithSummary("Read source occurrence and duplicate links for an accessible packet.")
            .Produces<GraphReceipt>()
            .Produces(404)
            .WithOperationsPacketAccess();
    }

    private static IResult Locator(HttpContext context, GraphLocator? locator)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!OperationsAccess.Identity(context).Administrator)
            return Results.StatusCode(403);
        return locator is null ? Results.NotFound() : Results.Ok(locator);
    }

    private static IResult Source(
        string packetId,
        GraphMailboxLedger ledger,
        Store store,
        OperationsPlatformStore operations,
        HttpContext context
    )
    {
        var receipt = ledger.ForPacket(packetId);
        if (receipt is null)
            return Results.NotFound();
        var identity = OperationsAccess.Identity(context);
        // Neither the original packet nor an earlier duplicate is implicitly authorized by
        // permission to review the current run. Preserve the occurrence even if both are hidden.
        return Results.Ok(VisibleSource(receipt, identity, store, operations));
    }

    internal static GraphReceipt VisibleSource(
        GraphReceipt receipt,
        OperationsIdentity identity,
        Store store,
        OperationsPlatformStore operations
    )
    {
        return receipt.FilterLinks(id =>
            !operations.IsArchived(id)
            && store.Get(id) is { } packet
            && identity.CanRead(packet.EffectiveWorkflow.Id)
        );
    }
}
