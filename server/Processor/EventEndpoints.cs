namespace paprika;

internal static class EventEndpoints
{
    internal static void AddProcessorEvents(this IServiceCollection services)
    {
        services.AddSingleton<IOperationsRetentionParticipant, EventRetention>();
        services.AddHostedService<NotificationWorker>();
    }

    internal static void MapProcessorEvents(this RouteGroupBuilder api)
    {
        const string path = "/processor/v1/submissions/{packetId}/events";
        api.MapGet(path, Read)
            .WithProcessorAccess()
            .WithName("GetProcessorEvents")
            .WithSummary("Replay this submission's events after a packet-local sequence")
            .Produces<ProcessorEventPage>()
            .Produces<ApiError>(400)
            .Produces(404);
        api.MapPost(path + "/{sequence:long}/retry", Retry)
            .WithProcessorAccess()
            .WithName("RetryProcessorNotification")
            .WithSummary("Requeue a failed notification for its original destination")
            .Produces(202)
            .Produces(404)
            .Produces(409);
    }

    private static IResult Read(
        HttpContext context,
        Store store,
        string packetId,
        long after = 0,
        int limit = 50
    )
    {
        if (after < 0 || limit is < 1 or > 100)
            return Results.BadRequest(new ApiError("Use after >= 0 and limit between 1 and 100."));
        var page = EventStore.Page(store, ProcessorAccess.Client(context), packetId, after, limit);
        return page is null ? Results.NotFound() : Results.Ok(page);
    }

    private static IResult Retry(
        HttpContext context,
        Store store,
        string packetId,
        long sequence
    ) =>
        Results.StatusCode(
            EventStore.Retry(store, ProcessorAccess.Client(context), packetId, sequence)
        );
}
