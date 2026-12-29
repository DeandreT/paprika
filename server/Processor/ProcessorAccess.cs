using System.Security.Cryptography;
using System.Text;

namespace paprika;

internal sealed record ProcessorPermission;

internal sealed record ProcessorClient(string Id, string[] Workflows, string[]? ResultFields = null)
{
    internal bool Allows(string workflow) => Workflows.Contains(workflow, StringComparer.Ordinal);
}

internal static class ProcessorAccess
{
    internal static RouteHandlerBuilder WithProcessorAccess(this RouteHandlerBuilder builder) =>
        builder.WithMetadata(new ProcessorPermission());

    internal static ProcessorClient Client(HttpContext context) =>
        (ProcessorClient)context.Items[typeof(ProcessorClient)]!;

    // A machine credential must never fall through to local administrator or a browser session.
    internal static bool IsMachineRequest(HttpRequest request)
    {
        foreach (var value in request.Headers.GetCommaSeparatedValues("Authorization"))
        {
            var parts = value.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            if (parts[0].Equals("Processor", StringComparison.OrdinalIgnoreCase))
                return true;
            if (parts.Length == 2 && parts[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                var config =
                    request.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                if (
                    config
                        .GetSection("paprika:Processor:Clients")
                        .GetChildren()
                        .Any(Matcher(parts[1]))
                )
                    return true;
            }
        }
        return false;
    }

    private static Func<IConfigurationSection, bool> Matcher(string token)
    {
        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return entry =>
            entry["Token"] is string secret
            && CryptographicOperations.FixedTimeEquals(
                supplied,
                SHA256.HashData(Encoding.UTF8.GetBytes(secret))
            );
    }

    internal static async Task Authorize(HttpContext context, bool shared, Func<Task> next)
    {
        context.Response.Headers.CacheControl = "no-store";
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        if (!shared || !config.GetValue<bool>("paprika:Processor:Enabled"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var headers = context.Request.Headers.Authorization;
        if (
            headers.Count != 1
            || headers[0] is not string header
            || !header.StartsWith("Processor ", StringComparison.OrdinalIgnoreCase)
            || Resolve(config, header[10..]) is not { } client
        )
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        context.Items[typeof(ProcessorClient)] = client;
        // Ensure archive checks are available even on the first request after startup.
        _ = context.RequestServices.GetRequiredService<OperationsPlatformStore>();
        await next();
    }

    internal static ProcessorClient? Resolve(IConfiguration config, string token)
    {
        if (token.Length is < 32 or > 512 || token.Any(c => c is < '!' or > '~' or ','))
            return null;
        var matchesToken = Matcher(token);
        var clients = config.GetSection("paprika:Processor:Clients").GetChildren().ToArray();
        var matches = clients.Where(matchesToken).ToArray();
        if (
            matches.Length != 1
            || matches[0]["Id"] is not string id
            || string.IsNullOrWhiteSpace(id)
            || id.Length > 128
            || id.Any(char.IsControl)
            || clients.Count(c => c["Id"] == id) != 1
            || config.GetSection("paprika:Operations:Users").GetChildren().Any(matchesToken)
        )
            return null;
        return new(
            id,
            matches[0].GetSection("Workflows").Get<string[]>() ?? [],
            matches[0].GetSection("ResultFields").Get<string[]>()
        );
    }
}
