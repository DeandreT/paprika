using Azure.Identity;

namespace paprika;

internal sealed record GraphMailboxOptions(
    string Id,
    GraphMailboxSource Source,
    WorkflowSelection Workflow,
    int PageSize,
    int MaxAttachments,
    int MaxAttachmentBytes,
    int MaxMessageBytes
)
{
    // Connector aliases, credential rotation, workflow publication and limits are not sources.
    internal string SourceKey =>
        ReferencePolicies.Hash(
            new
            {
                Source.TenantId,
                Mailbox = Source.Mailbox.ToLowerInvariant(),
                Source.Folder,
            }
        );

    internal static bool Enabled(IConfiguration config) =>
        bool.TryParse(config["Enabled"], out var enabled) && enabled;

    internal static GraphMailboxOptions Read(ConnectorCatalog catalog, string id)
    {
        var config = catalog.Configuration(id);
        if (config["Kind"] != "graphMailbox" || !Enabled(config))
            throw new WorkflowException(404, "Mailbox intake is not enabled.");
        if (!bool.TryParse(config["IncludeHistory"], out var history) || !history)
            throw new WorkflowException(400, "Explicitly enable IncludeHistory for folder sync.");

        string Required(string field)
        {
            var value = config[field];
            if (
                string.IsNullOrWhiteSpace(value)
                || value.Length > 1024
                || value is "." or ".."
                || value != value.Trim()
                || value.Any(char.IsControl)
            )
                throw new WorkflowException(400, $"Invalid mailbox setting: {field}.");
            return value;
        }
        Guid Identifier(string field) =>
            Guid.TryParseExact(Required(field), "D", out var guid) && guid != Guid.Empty
                ? guid
                : throw new WorkflowException(400, $"Provide a nonempty GUID for {field}.");
        int Limit(string field, int fallback, int maximum)
        {
            if (config[field] is null && fallback > 0)
                return fallback;
            if (int.TryParse(config[field], out var value) && value > 0 && value <= maximum)
                return value;
            throw new WorkflowException(400, $"Set {field} between 1 and {maximum}.");
        }

        var mailbox = Required("Mailbox");
        if (
            !Guid.TryParseExact(mailbox, "D", out _)
            && (
                mailbox.Count(c => c == '@') != 1
                || mailbox.StartsWith('@')
                || mailbox.EndsWith('@')
                || mailbox.Any(char.IsWhiteSpace)
                || mailbox.IndexOfAny(['/', '\\', '?', '#', ':']) >= 0
            )
        )
            throw new WorkflowException(400, "Provide a mailbox object ID or principal name.");
        const int maximum = (int)PacketIntake.MaximumRawBytes;
        return new(
            id,
            new(mailbox.ToLowerInvariant(), Required("Folder"))
            {
                TenantId = Identifier("TenantId"),
                ClientId = Identifier("ClientId"),
            },
            new(Required("WorkflowId"), Limit("WorkflowVersion", 0, int.MaxValue)),
            Limit("PageSize", 10, 50),
            Limit("MaxAttachments", PacketIntake.MaximumFiles, PacketIntake.MaximumFiles),
            Limit("MaxAttachmentBytes", maximum, maximum),
            Limit("MaxMessageBytes", maximum, maximum)
        );
    }
}

// A single owned client, without HttpClientFactory request logging, cookies or redirects.
internal sealed class GraphMailboxClient(ConnectorCatalog catalog) : IDisposable
{
    private readonly HttpClient client = new(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        }
    )
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    internal IGraphMailboxTransport Create(string id, GraphMailboxSource source)
    {
        var secret = catalog.Configuration(id)["ClientSecret"];
        if (string.IsNullOrWhiteSpace(secret))
            throw new GraphMailboxException(GraphFailure.Configuration);
        var credential = new ClientSecretCredential(
            source.TenantId.ToString("D"),
            source.ClientId.ToString("D"),
            secret,
            new ClientSecretCredentialOptions
            {
                AuthorityHost = AzureAuthorityHosts.AzurePublicCloud,
            }
        );
        return new GraphMailboxHttpTransport(client, credential, source);
    }

    public void Dispose() => client.Dispose();
}
