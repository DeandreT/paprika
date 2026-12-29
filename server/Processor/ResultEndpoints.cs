namespace paprika;

internal static class ResultEndpoints
{
    internal static void MapProcessorResults(this RouteGroupBuilder api)
    {
        const string path = "/processor/v1/submissions/{packetId}/results/{revision:int}";
        api.MapGet(path, (HttpContext context, Store store, string packetId, int revision) =>
                Read(context, store, packetId, revision)
            )
            .WithProcessorAccess()
            .WithName("GetProcessorResult")
            .WithSummary("Read the current release state and complete approved document set")
            .Produces<ProcessorResult>()
            .Produces(404)
            .Produces<ProcessorResult>(409);
        api.MapGet(
                path + "/{resultId}/documents/{ordinal:int}",
                (
                    HttpContext context,
                    Store store,
                    string packetId,
                    int revision,
                    string resultId,
                    int ordinal
                ) => Read(context, store, packetId, revision, resultId, ordinal)
            )
            .WithProcessorAccess()
            .WithName("GetProcessorDocument")
            .WithSummary("Read one PDF from the exact approved processor result")
            .Produces(200, contentType: "application/pdf")
            .Produces(404)
            .Produces<ProcessorResult>(409)
            .Produces(503);
    }

    private static IResult Read(
        HttpContext context,
        Store store,
        string packetId,
        int revision,
        string? resultId = null,
        int ordinal = 0
    )
    {
        var client = ProcessorAccess.Client(context);
        using var db = store.Open();
        // A download may publish an export receipt. Serialize it with review and retention.
        using var tx = db.BeginTransaction(deferred: resultId is null);
        if (SubmissionStore.Lookup(db, tx, client, packetId) is not { } saved)
            return Results.NotFound();
        var packet = saved.Packet;
        IResult Empty(string state)
        {
            var status = state == "superseded" || resultId is not null ? 409 : 200;
            return Results.Json(
                new ProcessorResult(state, packet.Id, packet.Revision, null, []),
                statusCode: status
            );
        }
        if (revision != packet.Revision)
            return Empty("superseded");
        if (packet.Status != "approved")
            return Empty(
                packet.Status switch
                {
                    "queued" or "processing" => "current",
                    "failed" or "cancelled" => "failed",
                    _ => "blocked",
                }
            );
        if (
            packet.TestRun
            || Contract.Validate(packet, new(revision, packet.Documents, true)) != null
        )
            return Empty("blocked");
        try
        {
            // Check even on a cached PDF hit. Release evidence is not pinned by revision alone.
            PlatformReleaseGate.Ensure(db, tx, packet, new ConnectorCatalog(store.Configuration));
            var fields = ApprovedFieldExport.Read(db, tx, packet);
            var result = ProcessorResult.Approved(packet, fields, client);
            if (resultId is null)
                return Results.Ok(result);
            if (resultId != result.ResultId)
                return Empty("superseded");
            if (ordinal < 1 || ordinal > result.Documents.Length)
                return Results.NotFound();
            var bytes = Pdfs.ApprovedDocument(db, tx, packet, packet.Documents[ordinal - 1], store);
            tx.Commit();
            return Results.File(bytes, "application/pdf", $"document-{ordinal}.pdf");
        }
        catch (WorkflowException e) when (e.Code == 409)
        {
            return Empty("blocked");
        }
        catch (WorkflowException e) when (e.Code == 503)
        {
            return Results.StatusCode(503);
        }
    }
}
