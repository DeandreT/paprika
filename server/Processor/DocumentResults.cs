using System.Text.Json;
using System.Text.Json.Serialization;

namespace paprika;

public sealed record ProcessorPage(
    string PageId,
    string SourceId,
    int PageNumber,
    string AttachmentId,
    int AttachmentOccurrence,
    int? MemberOccurrence,
    int? WorksheetOrdinal,
    int? OriginalPageNumber,
    int? RenderedPageNumber
);

public sealed record ProcessorField(
    string Name,
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Value,
    string Status
);

public sealed record ProcessorDocument(
    string DocumentId,
    string Type,
    string TypeName,
    int TypeVersion,
    ProcessorPage[] Pages,
    ProcessorField[] Fields,
    string PdfUrl
);

public sealed record ProcessorResult(
    string State,
    string PacketId,
    int Revision,
    string? ResultId,
    ProcessorDocument[] Documents
)
{
    internal static ProcessorResult Approved(
        Packet packet,
        ApprovedFieldExport? export,
        ProcessorClient client
    )
    {
        var workflow = packet.EffectiveWorkflow;
        var pages = packet.Pages.ToDictionary(p => p.Id);
        var fields = export?.Documents.ToDictionary(d => d.DocumentId);
        var documents = packet
            .Documents.Select(document =>
            {
                var type = workflow.Types.Single(t => t.Id == document.Type);
                var allowed = fields
                    ?[document.Id].Fields.Where(f =>
                        client.ResultFields?.Contains(f.Name, StringComparer.Ordinal) == true
                    )
                    .Select(f => new ProcessorField(f.Name, f.Kind, f.Value, f.Status))
                    .ToArray();
                return new ProcessorDocument(
                    document.Id,
                    type.Id,
                    type.Name,
                    type.Version,
                    document.PageIds.Select(id => Lineage(pages[id])).ToArray(),
                    allowed ?? [],
                    ""
                );
            })
            .ToArray();

        // Configured extraction can change within a revision. Bind every PDF link to the
        // entire visible projection, before adding the links themselves.
        var resultId = ArtifactStorage.Hash(
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    packet.Id,
                    packet.Revision,
                    workflow.Hash,
                    documents,
                },
                Contract.Json
            )
        );
        var path =
            $"/api/processor/v1/submissions/{packet.Id}/results/{packet.Revision}/{resultId}";
        for (var i = 0; i < documents.Length; i++)
            documents[i] = documents[i] with { PdfUrl = $"{path}/documents/{i + 1}" };
        return new("approved", packet.Id, packet.Revision, resultId, documents);
    }

    private static ProcessorPage Lineage(Page page)
    {
        var origin = page.Origin ?? throw new WorkflowException(409, "Missing page origin.");
        return new(
            page.Id,
            page.SourceId,
            page.PageNumber,
            origin.Source.AttachmentId,
            origin.Source.AttachmentOccurrence,
            origin.Source.ArchiveMember?.Occurrence,
            origin.Source.WorksheetOrdinal,
            origin.OriginalPageNumber,
            origin.RenderedPageNumber
        );
    }
}
