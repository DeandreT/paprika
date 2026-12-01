using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using paprika;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;
using static paprika.Tests.LocalPaperworkTests;
using Document = paprika.Document;

namespace paprika.Tests;

internal sealed class PaperworkFixture
{
    private readonly Dictionary<string, string[]> pages = Read<Dictionary<string, string[]>>(
        "pages.json"
    );
    private readonly List<Original> originals = [];

    public FixtureLabels Labels { get; } = Read<FixtureLabels>("source-labels.json");

    public string IntakeKey
    {
        get
        {
            var keyInput = new object[]
            {
                WorkflowId,
                1,
                originals.Select(
                    (file, i) =>
                        new
                        {
                            ordinal = i + 1,
                            file.Name,
                            sha256 = Sha(file.Bytes),
                            file.PageCount,
                        }
                ),
            };
            return "comparison-v1-"
                + Sha(JsonSerializer.SerializeToUtf8Bytes(keyInput, Contract.Json));
        }
    }

    public MultipartFormDataContent Attachments(string root)
    {
        var form = new MultipartFormDataContent();
        foreach (var expected in Labels.Attachments)
        {
            var filename = Path.GetFileName(expected.Path);
            byte[] bytes;
            if (filename == "receipt.png")
            {
                using var resource = Resource(filename);
                using var copy = new MemoryStream();
                resource.CopyTo(copy);
                bytes = copy.ToArray();
            }
            else
            {
                var file = Path.Combine(root, expected.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                Pdfs.Synthetic(file, pages[filename]);
                bytes = File.ReadAllBytes(file);
            }
            Assert.Equal(expected.Sha256, Sha(bytes));
            originals.Add(new(filename, expected.PageCount, bytes));
            form.Add(
                new ByteArrayContent(bytes)
                {
                    Headers =
                    {
                        ContentType = new MediaTypeHeaderValue(
                            filename.EndsWith(".pdf", StringComparison.Ordinal)
                                ? "application/pdf"
                                : "image/png"
                        ),
                    },
                },
                "files",
                filename
            );
        }
        Assert.Equal(originals[1].Name, originals[2].Name);
        Assert.Equal(originals[1].Bytes, originals[2].Bytes);
        form.Add(new StringContent(WorkflowId), "workflowId");
        form.Add(new StringContent("1"), "workflowVersion");
        return form;
    }

    public async Task<JsonElement[]> CheckOriginals(
        HttpClient client,
        string path,
        JsonElement packet,
        CancellationToken ct
    )
    {
        var attachments = packet.GetProperty("attachments").EnumerateArray().ToArray();
        var sources = packet.GetProperty("reviewSources").EnumerateArray().ToArray();
        Assert.Equal(originals.Count, attachments.Length);
        Assert.Equal(originals.Count, sources.Length);
        Assert.Equal(
            originals.Count,
            attachments.Select(row => Text(row, "id")).Distinct().Count()
        );
        Assert.Equal(originals.Count, sources.Select(row => Text(row, "id")).Distinct().Count());
        for (var i = 0; i < originals.Count; i++)
        {
            var expected = originals[i];
            var attachment = attachments[i];
            var source = sources[i];
            Assert.Equal(i + 1, Count(attachment, "occurrence"));
            Assert.Equal(expected.Name, Text(attachment, "name"));
            Assert.Equal(expected.Name, Text(source, "name"));
            Assert.Equal(expected.PageCount, Count(source, "pageCount"));
            Assert.Equal(expected.Bytes.Length, Count(attachment, "sizeBytes"));
            Assert.Equal(Sha(expected.Bytes), Text(attachment, "sha256"));
            Assert.Equal(Text(attachment, "sha256"), Text(source, "sha256"));
            var origin = source.GetProperty("origin");
            Assert.Equal(Text(attachment, "id"), Text(origin, "attachmentId"));
            Assert.Equal(i + 1, Count(origin, "attachmentOccurrence"));
            Assert.Equal(expected.Name, Text(origin, "attachmentName"));
            Assert.Equal(Text(attachment, "sha256"), Text(origin, "attachmentSha256"));
            Assert.Null(Text(origin, "worksheetName"));
            Assert.Null(Text(origin, "renderer"));
            Assert.Equal(JsonValueKind.Null, origin.GetProperty("archiveMember").ValueKind);
            Assert.Equal(JsonValueKind.Null, origin.GetProperty("worksheetOrdinal").ValueKind);
            Assert.Equal(
                expected.Bytes,
                await Download(client, Text(attachment, "downloadUrl")!, ct)
            );
            Assert.Equal(
                expected.Bytes,
                await Download(client, $"{path}/sources/{Text(source, "id")}", ct)
            );
        }
        return sources;
    }

    public List<Document> Reassemble(PacketResponse initial, JsonElement[] sources) =>
        Labels
            .Documents.Select(label =>
            {
                var ids = label
                    .Pages.Select(page =>
                        Assert
                            .Single(initial.Pages, candidate =>
                                candidate.SourceId == Text(sources[page.SourceOrdinal - 1], "id")
                                && candidate.PageNumber == page.PageNumber
                            )
                            .Id
                    )
                    .ToList();
                var original = initial.Documents.SingleOrDefault(document =>
                    document.PageIds.SequenceEqual(ids)
                );
                return new Document
                {
                    Id = original?.Id ?? Guid.NewGuid().ToString("N"),
                    Type = label.Type,
                    PageIds = ids,
                    BusinessReference = label.BusinessReference,
                };
            })
            .ToList();

    public void CheckPrediction(string raw, JsonElement[] sources)
    {
        var packet = JsonSerializer.Deserialize<Packet>(raw, Contract.Json)!;
        Assert.Equal("review", packet.Status);
        Assert.Equal(1, packet.Revision);
        var types = new[] { "bol", "invoice", "bol", "rate_confirmation", "pod", "pod", "unknown" };
        var coordinates = originals
            .SelectMany(
                (file, i) =>
                    Enumerable
                        .Range(1, file.PageCount)
                        .Select(number => (Source: i, Number: number))
            )
            .ToArray();
        Assert.Equal(types, packet.Documents.Select(document => document.Type));
        for (var i = 0; i < coordinates.Length; i++)
        {
            var (source, number) = coordinates[i];
            var pageId = Assert.Single(packet.Documents[i].PageIds);
            var page = Assert.Single(packet.Pages, candidate => candidate.Id == pageId);
            Assert.Equal(Text(sources[source], "id"), page.SourceId);
            Assert.Equal(number, page.PageNumber);
            Assert.Equal(number, page.Origin!.OriginalPageNumber);
        }
    }

    public void CheckExport(
        byte[] bytes,
        PacketResponse packet,
        ExtractionDefinitionResponse definition,
        JsonElement[] sources,
        bool simulation = false
    )
    {
        using var archive = new ZipArchive(new MemoryStream(bytes));
        var manifest = JsonSerializer.Deserialize<JsonElement>(Entry(archive, "manifest.json"));
        var fields = JsonSerializer.Deserialize<JsonElement>(Entry(archive, "fields.json"));
        var evidence = JsonSerializer.Deserialize<JsonElement>(Entry(archive, "platform.json"));
        Assert.Equal(packet.Id, Text(manifest, "id"));
        Assert.Equal(packet.Revision, Count(manifest, "revision"));
        Assert.Equal(packet.Id, Text(fields, "packetId"));
        Assert.Equal(packet.Revision, Count(fields, "revision"));
        Assert.Equal(1, Count(fields, "schemaVersion"));
        Assert.Equal(packet.Workflow.Hash, Text(fields, "workflowHash"));
        Assert.Equal(definition.Sha256, Text(fields.GetProperty("definition"), "sha256"));
        Assert.Equal(definition.Definition.Id, Text(fields.GetProperty("definition"), "id"));
        Assert.Equal(
            definition.Definition.Version,
            Count(fields.GetProperty("definition"), "version")
        );
        var mappedAttachments = manifest.GetProperty("attachments").EnumerateArray().ToArray();
        var mappedSources = manifest.GetProperty("sources").EnumerateArray().ToArray();
        Assert.Equal(originals.Count, mappedAttachments.Length);
        Assert.Equal(originals.Count, mappedSources.Length);
        for (var i = 0; i < originals.Count; i++)
        {
            Assert.Equal(i + 1, Count(mappedAttachments[i], "occurrence"));
            Assert.Equal(originals[i].Name, Text(mappedAttachments[i], "name"));
            Assert.Equal(originals[i].Bytes.Length, Count(mappedAttachments[i], "sizeBytes"));
            Assert.Equal(Sha(originals[i].Bytes), Text(mappedAttachments[i], "sha256"));
            Assert.Equal(
                Text(sources[i].GetProperty("origin"), "attachmentId"),
                Text(mappedAttachments[i], "id")
            );
            Assert.Equal(Text(sources[i], "id"), Text(mappedSources[i], "id"));
            Assert.Equal(Text(sources[i], "name"), Text(mappedSources[i], "name"));
            Assert.Equal(Text(sources[i], "sha256"), Text(mappedSources[i], "sha256"));
            Assert.Equal(Count(sources[i], "pageCount"), Count(mappedSources[i], "pageCount"));
            Assert.True(
                JsonElement.DeepEquals(
                    sources[i].GetProperty("origin"),
                    mappedSources[i].GetProperty("origin")
                )
            );
        }

        var manifestDocuments = manifest.GetProperty("documents").EnumerateArray().ToArray();
        var fieldDocuments = fields.GetProperty("documents").EnumerateArray().ToArray();
        var referenceRows = evidence.GetProperty("referenceEvidence").EnumerateArray().ToArray();
        var expectedDocuments = Labels.Documents;
        Assert.Equal(expectedDocuments.Length, manifestDocuments.Length);
        Assert.Equal(expectedDocuments.Length, fieldDocuments.Length);
        Assert.Equal(expectedDocuments.Length, referenceRows.Length);
        Assert.Equal(expectedDocuments.Length + (simulation ? 4 : 3), archive.Entries.Count);
        for (var i = 0; i < expectedDocuments.Length; i++)
        {
            var expected = expectedDocuments[i];
            var mapping = manifestDocuments[i];
            var document = packet.Documents[i];
            var name =
                (i + 1).ToString("000", CultureInfo.InvariantCulture) + $"-{expected.Type}.pdf";
            Assert.Equal(name, Text(mapping, "file"));
            Assert.Equal(document.Id, Text(mapping, "id"));
            Assert.Equal(expected.Type, Text(mapping, "type"));
            Assert.Equal(expected.BusinessReference, Text(mapping, "businessReference"));
            var reference = Assert.Single(referenceRows, row =>
                Text(row, "documentId") == document.Id
            );
            Assert.Equal("verified", Text(reference, "status"));
            Assert.Equal(expected.BusinessReference, Text(reference, "reference"));
            Assert.True(reference.GetProperty("synthetic").GetBoolean());
            Assert.Equal(
                expected.RecordId,
                Text(Assert.Single(reference.GetProperty("matches").EnumerateArray()), "recordId")
            );
            var mappedPages = mapping.GetProperty("pages").EnumerateArray().ToArray();
            using var pdf = PdfDocument.Open(Entry(archive, name));
            Assert.Equal(expected.Pages.Length, mappedPages.Length);
            Assert.Equal(expected.Pages.Length, pdf.NumberOfPages);
            for (var j = 0; j < expected.Pages.Length; j++)
            {
                var coordinate = expected.Pages[j];
                var source = sources[coordinate.SourceOrdinal - 1];
                var original = originals[coordinate.SourceOrdinal - 1];
                var mapped = mappedPages[j];
                Assert.Equal(document.PageIds[j], Text(mapped, "pageId"));
                Assert.Equal(Text(source, "id"), Text(mapped, "sourceId"));
                Assert.Equal(original.Name, Text(mapped, "sourceName"));
                Assert.Equal(coordinate.PageNumber, Count(mapped, "pageNumber"));
                var origin = mapped.GetProperty("origin");
                Assert.True(
                    JsonElement.DeepEquals(
                        source.GetProperty("origin"),
                        origin.GetProperty("source")
                    )
                );
                Assert.Equal(coordinate.PageNumber, Count(origin, "originalPageNumber"));
                Assert.Equal(
                    JsonValueKind.Null,
                    origin.GetProperty("renderedPageNumber").ValueKind
                );
                var page = pdf.GetPage(j + 1);
                if (original.Name == "receipt.png")
                    CheckRaster(original.Bytes, page);
                else
                    Assert.Equal(
                        pages[original.Name][coordinate.PageNumber - 1],
                        ContentOrderTextExtractor.GetText(page).ReplaceLineEndings("\n")
                    );
            }
            CheckFields(fieldDocuments[i], packet, document, expected);
        }
    }

    private static void CheckFields(
        JsonElement exported,
        PacketResponse packet,
        Document document,
        DocumentLabel expected
    )
    {
        Assert.Equal(document.Id, Text(exported, "documentId"));
        Assert.Equal(expected.Type, Text(exported, "type"));
        var fields = exported.GetProperty("fields").EnumerateArray().ToArray();
        Assert.Equal(["document_number", "dock"], fields.Select(field => Text(field, "name")));
        foreach (var field in fields)
        {
            var name = Text(field, "name")!;
            Assert.Equal("text", Text(field, "kind"));
            var evidence = field.GetProperty("evidence").EnumerateArray().ToArray();
            if (!expected.Fields.TryGetValue(name, out var label))
                continue; // Never score a field that had no independent label.
            Assert.Equal(label.Value, Text(field, "value"));
            if (expected.Type == "receipt")
            {
                Assert.Equal("corrected", Text(field, "status"));
                Assert.Empty(evidence); // The reviewer used the raster, not an invented text span.
            }
            else if (label.Value is null)
            {
                Assert.Equal("missing", Text(field, "status"));
                Assert.Empty(evidence);
            }
            else
            {
                Assert.Equal("extracted", Text(field, "status"));
                var span = Assert.Single(evidence);
                var page = Assert.Single(packet.Pages, p => p.Id == Text(span, "pageId"));
                Assert.Contains(page.Id, document.PageIds);
                Assert.Equal(page.SourceId, Text(span, "sourceId"));
                Assert.Equal(page.PageNumber, Count(span, "pageNumber"));
                Assert.Equal(
                    label.Value,
                    page.Text.Substring(Count(span, "offset"), Count(span, "length"))
                );
            }
        }
    }

    private static void CheckRaster(byte[] png, UglyToad.PdfPig.Content.Page page)
    {
        Assert.Empty(page.Text);
        var image = Assert.Single(page.GetImages());
        Assert.True(image.TryGetPng(out var embedded));
        using var original = SKBitmap.Decode(png);
        using var raster = SKBitmap.Decode(embedded);
        Assert.NotNull(original);
        Assert.NotNull(raster);
        Assert.Equal(original.Width, raster.Width);
        Assert.Equal(original.Height, raster.Height);
        Assert.Equal(original.Pixels, raster.Pixels);
    }

    public static byte[] Entry(ZipArchive archive, string name)
    {
        using var stream = Assert.Single(archive.Entries, entry => entry.FullName == name).Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string? Text(JsonElement element, string name) =>
        element.GetProperty(name).GetString();

    private static int Count(JsonElement element, string name) =>
        element.GetProperty(name).GetInt32();

    private static Stream Resource(string name) =>
        typeof(PaperworkFixture).Assembly.GetManifestResourceStream($"local-paperwork/{name}")!;

    internal static T Read<T>(string name)
    {
        using var stream = Resource(name);
        return JsonSerializer.Deserialize<T>(stream, Contract.Json)!;
    }

    private sealed record Original(string Name, int PageCount, byte[] Bytes);

    public sealed record FixtureLabels(AttachmentLabel[] Attachments, DocumentLabel[] Documents);

    public sealed record AttachmentLabel(string Path, int PageCount, string Sha256);

    public sealed record DocumentLabel(
        string Type,
        PageLabel[] Pages,
        string BusinessReference,
        string RecordId,
        string? RecordLabel,
        Dictionary<string, FieldLabel> Fields
    );

    public sealed record PageLabel(int SourceOrdinal, int PageNumber);

    public sealed record FieldLabel(string Kind, string? Value);
}
