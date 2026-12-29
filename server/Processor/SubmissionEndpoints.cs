using System.Globalization;
using System.Text;
using Microsoft.Net.Http.Headers;

namespace paprika;

public sealed record SubmissionRequest(
    IFormFile[] Files,
    string WorkflowId,
    int WorkflowVersion,
    string? Context = null
);

public sealed record SubmissionOriginal(
    int Occurrence,
    string AttachmentId,
    string Name,
    long SizeBytes,
    string? Sha256
);

public sealed record SubmissionReceipt(
    string PacketId,
    string OccurrenceKey,
    string WorkflowId,
    int WorkflowVersion,
    DateTimeOffset CreatedAt,
    string Status,
    int Revision,
    SubmissionOriginal[] Originals,
    string? ReviewUrl
)
{
    internal static SubmissionReceipt From(Packet packet, string key) =>
        new(
            packet.Id,
            key,
            packet.EffectiveWorkflow.Id,
            packet.EffectiveWorkflow.Version,
            packet.CreatedAt,
            packet.Status,
            packet.Revision,
            packet
                .Attachments.Select(a => new SubmissionOriginal(
                    a.Occurrence,
                    a.Id,
                    a.Name,
                    a.SizeBytes,
                    a.Sha256
                ))
                .ToArray(),
            packet.Status == "review" ? $"/?review={packet.Id}&revision={packet.Revision}" : null
        );
}

internal static class SubmissionEndpoints
{
    internal static void MapSubmissions(this RouteGroupBuilder api)
    {
        const string path = "/processor/v1/submissions";
        api.MapPost(path, Submit)
            .WithProcessorAccess()
            .DisableAntiforgery()
            .WithName("SubmitProcessorPacket")
            .WithSummary("Submit originals to a published workflow with a client occurrence key")
            .Accepts<SubmissionRequest>("multipart/form-data")
            .Produces<SubmissionReceipt>()
            .Produces<ApiError>(400)
            .Produces(404)
            .Produces<ApiError>(409)
            .Produces(413)
            .Produces(415)
            .Produces(503);
        api.MapGet(path + "/{packetId}", Lookup)
            .WithProcessorAccess()
            .WithName("GetProcessorSubmission")
            .WithSummary("Read current status for this client's submission")
            .Produces<SubmissionReceipt>()
            .Produces(404);
    }

    private static IResult Lookup(HttpContext context, Store store, string packetId) =>
        SubmissionStore.Lookup(store, ProcessorAccess.Client(context), packetId) is { } saved
            ? Results.Ok(SubmissionReceipt.From(saved.Packet, saved.Key))
            : Results.NotFound();

    private static async Task<IResult> Submit(HttpContext context, PacketIntake intake, Store store)
    {
        var request = context.Request;
        var client = ProcessorAccess.Client(context);
        var keys = request.Headers["Idempotency-Key"];
        if (
            keys.Count != 1
            || keys[0] is not { Length: > 0 and <= 128 } key
            || key.Any(c => c is < '!' or > '~' or ',')
        )
            return Results.BadRequest(new ApiError("Supply one valid Idempotency-Key."));
        if (
            !MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
        )
            return Results.StatusCode(415);
        if (request.ContentLength > PacketIntake.MaximumRequestBytes)
            return Results.StatusCode(413);
        IFormCollection form;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted
            );
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            form = await request.ReadFormAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(503);
        }
        if (
            form.Any(field =>
                field.Key is not ("workflowId" or "workflowVersion" or "context")
                || field.Value.Count != 1
            )
            || form["workflowId"].ToString() is not { Length: > 0 and <= 128 } workflow
            || !int.TryParse(
                form["workflowVersion"].ToString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var version
            )
            || version < 1
        )
            return Results.BadRequest(new ApiError("Specify one workflowId and workflowVersion."));
        if (!client.Allows(workflow))
            return Results.StatusCode(403);
        string? metadata = form.ContainsKey("context") ? form["context"].ToString() : null;
        if (
            metadata is not null
            && (
                Encoding.UTF8.GetByteCount(metadata) is < 1 or > 2048
                || metadata.Any(char.IsControl)
            )
        )
            return Results.BadRequest(new ApiError("Invalid submission context."));
        var files = form
            .Files.Select(f => new IntakeFile(
                PacketIntake.FileName(f.FileName),
                f.Length,
                f.OpenReadStream,
                f.Name == "files"
            ))
            .ToArray();
        var packet = new Packet
        {
            Name = files.FirstOrDefault()?.Name ?? "",
            ProcessorSubmission = new(client, key, metadata),
        };
        var result = await intake.SubmitAsync(
            packet,
            files,
            null,
            new(workflow, version),
            context.RequestAborted
        );
        if (result.Packet is { } accepted)
            return Lookup(context, store, accepted.Id);
        var message = result.Code switch
        {
            409 => "Occurrence key or workflow conflict.",
            503 => "Intake unavailable. Retry the same submission with the same key.",
            _ => "Check the submitted originals and workflow selection.",
        };
        return Results.Json(new ApiError(message), statusCode: result.Code);
    }
}
