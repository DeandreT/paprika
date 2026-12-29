namespace paprika;

internal static class NotificationRoute
{
    internal static bool Enabled(IConfiguration config) =>
        config.GetValue<bool>("paprika:Processor:Enabled")
        && config.GetValue<bool>("paprika:Processor:NotificationsEnabled")
        && string.Equals(
            config["paprika:Operations:Mode"],
            "shared",
            StringComparison.OrdinalIgnoreCase
        );

    private static string? Destination(IConfiguration config, string owner, string workflow)
    {
        if (!Enabled(config))
            return null;
        var entry = config
            .GetSection("paprika:Processor:Clients")
            .GetChildren()
            .FirstOrDefault(c => c["Id"] == owner);
        if (
            entry?["Token"] is not string token
            || ProcessorAccess.Resolve(config, token) is not { } client
            || client.Id != owner
            || !client.Allows(workflow)
        )
            return null;
        return entry["NotificationConnector"];
    }

    internal static string? Binding(IConfiguration config, string owner, string workflow)
    {
        if (Destination(config, owner, workflow) is not { } id)
            return null;
        try
        {
            return new ConnectorCatalog(config).BindingHash(id);
        }
        catch (InvalidDataException)
        {
            // An invalid opt-in must not become authority to send to a later destination.
            return "unconfigured";
        }
    }

    internal static async Task<int> SendAsync(
        IConfiguration config,
        NotificationClaim claim,
        CancellationToken ct,
        HttpMessageHandler? receiver = null
    )
    {
        var id = Destination(config, claim.Owner, claim.Workflow);
        var catalog = new ConnectorCatalog(config);
        if (
            id is null
            || catalog.BindingHash(id) != claim.Binding
            || !bool.TryParse(catalog.Configuration(id)["SupportsIdempotency"], out var safe)
            || !safe
        )
            throw new InvalidDataException("Notification route unavailable.");

        var pair = catalog.Request(id, "processorNotification", HttpMethod.Post);
        using var client = pair.Client;
        using var request = pair.Request;
        if (
            request.RequestUri!.Query.Length != 0
            || request.RequestUri.OriginalString != catalog.Configuration(id)["Endpoint"]
            || catalog.BindingHash(id) != claim.Binding
        )
            throw new InvalidDataException("Notification endpoint changed.");
        request.Headers.Add("Idempotency-Key", claim.Event.EventId);
        request.Content = JsonContent.Create(claim.Event, options: Contract.Json);
        using var testClient = receiver is null
            ? null
            : new HttpClient(receiver, disposeHandler: false);
        using var response = await (testClient ?? client).SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            ct
        );
        return (int)response.StatusCode;
    }
}
