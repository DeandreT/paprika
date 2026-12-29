using System.Text.Json.Serialization;

namespace paprika;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FolderScanRequest(
    string Action,
    [property: JsonRequired] string? ScanId,
    [property: JsonRequired] int Generation,
    ConnectorImportRequest? Selection = null
);

public sealed record FolderScanCounts(
    int Total,
    int Unsupported,
    int Remaining,
    int Imported,
    int Duplicate,
    int Rejected,
    int Changed,
    int Unavailable
);

public sealed record FolderScanResult(
    int Ordinal,
    string Name,
    string Status,
    string? PacketId,
    string? Error
);

public sealed record FolderScanStatus(
    string? ScanId,
    int Generation,
    bool Active,
    string? BlockedReason,
    ConnectorImportRequest? Selection,
    FolderScanCounts Counts,
    int Page,
    int Matches,
    FolderScanResult[] Results
);

public static class FolderScanEndpoints
{
    public static IServiceCollection AddFolderScans(this IServiceCollection services)
    {
        services.AddSingleton<FolderScans>();
        services.AddSingleton<IOperationsRetentionParticipant, FolderScanRetention>();
        return services;
    }

    public static IEndpointRouteBuilder MapFolderScans(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/connectors/{id}").WithTags("Connectors");
        api.MapGet("/folder-scan", (string id, int? page, bool? errorsOnly, FolderScans scans) =>
                PlatformReply.Run(() => scans.Status(id, page ?? 1, errorsOnly ?? false))
            )
            .WithName("GetFolderScan")
            .WithSummary(
                "Read configured folder progress and one page of observed files or issues."
            );
        api.MapPost(
                "/folder-scan",
                (
                    string id,
                    FolderScanRequest request,
                    FolderScans scans,
                    HttpContext context,
                    CancellationToken ct
                ) =>
                    PlatformReply.RunAsync(() =>
                        scans.ApplyAsync(id, request, ct, OperationsAccess.Actor(context))
                    )
            )
            .WithName("AdvanceFolderScan")
            .WithSummary(
                "Start, advance, retry unavailable files or finish the current folder scan."
            );
        return app;
    }
}
