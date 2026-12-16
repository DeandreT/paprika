using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;
using static paprika.Tests.LocalPaperworkTests;
using static paprika.Tests.PaperworkFixture;

namespace paprika.Tests;

public sealed partial class GraphMailboxJourneyTests
{
    private const string MailWorkflow = "mail-paperwork";

    private static async Task PublishWorkflow(HttpClient client, CancellationToken ct)
    {
        async Task<CatalogEntry> Publish(CreateCatalogRequest entry)
        {
            var draft = await Post<CatalogEntry>(client, "/api/workflows/catalog", entry, ct);
            return await Post<CatalogEntry>(
                client,
                $"/api/workflows/catalog/{draft.Kind}/{draft.Id}/{draft.Version}/publish",
                new { draft.Revision },
                ct
            );
        }

        var dataset = await Post<ReferenceDataset>(
            client,
            "/api/references/datasets",
            new ReferenceDatasetRequest(
                "fictional-shipments",
                "Training shipments",
                true,
                [
                    new("000023", "east", "EAST GATE"),
                    new("000023", "west", "WEST GATE"),
                    new("000031", "billing", "Invoice shipment"),
                ]
            ),
            ct
        );
        var fields = await Post<ExtractionDefinitionResponse>(
            client,
            "/api/extraction/definitions",
            new ExtractionDefinition(
                "mail-fields",
                1,
                [new("document_number", Label: "Document number"), new("gate", Label: "Gate code")],
                []
            ),
            ct
        );
        var release = await Publish(
            new(
                "release",
                "mail-types",
                "Training paperwork",
                "",
                Release: new([new("bol", 1), new("invoice", 1), new("pod", 1), new("unknown", 1)])
            )
        );
        await Publish(
            new(
                "workflow",
                MailWorkflow,
                "Training inbox",
                "",
                Workflow: new(
                    new(release.Id, release.Version),
                    "simulation",
                    "default",
                    Simulation.Model,
                    "",
                    new("separate"),
                    ["order", "shipment"],
                    ["shipment"],
                    new(
                        Reference: new(
                            "local",
                            dataset.Id,
                            dataset.Version,
                            dataset.Hash,
                            RequireVerified: true,
                            AutoVerify: false,
                            IdentifierKinds: ["shipment"]
                        ),
                        Extraction: new(fields.Definition.Id, 1, fields.Sha256)
                    )
                )
            )
        );
    }

    private static async Task<ExtractionRun> Extraction(
        HttpClient client,
        PacketResponse packet,
        CancellationToken ct
    )
    {
        var history = await Get<ExtractionHistoryResponse>(
            client,
            $"/api/extraction/{packet.Id}",
            ct
        );
        var run = Assert.Single(history.Runs, r => r.Id == history.CurrentConfiguredRunId);
        Assert.Equal(packet.WorkflowSha256, run.WorkflowSha256);
        Assert.Equal(packet.Revision, run.PacketRevision);
        return run;
    }

    private static async Task CheckInvoice(
        HttpClient client,
        PacketResponse invoice,
        CancellationToken ct
    )
    {
        var document = Assert.Single(invoice.Documents);
        Assert.Equal("invoice", document.Type);
        Assert.Equal("000031", document.BusinessReference);
        var run = await Extraction(client, invoice, ct);
        var number = Assert.Single(Assert.Single(run.Results).Fields, f =>
            f.Name == "document_number"
        );
        Assert.Equal("I-1002", number.Value);
        Assert.Equal(Assert.Single(invoice.Pages).Id, Assert.Single(number.Evidence).PageId);
        var review = await Get<ReferenceReview>(
            client,
            $"/api/references/packets/{invoice.Id}/review?revision={invoice.Revision}",
            ct
        );
        var match = Assert.Single(review.Results);
        Assert.Equal("candidate", match.Status);
        Assert.Equal("000031", match.Reference);
        Assert.Equal("billing", Assert.Single(match.Matches).RecordId);
        Assert.False(review.AllVerified);
        await AssertWithheld(client, invoice, ct);
    }

    private static async Task AssertWithheld(
        HttpClient client,
        PacketResponse packet,
        CancellationToken ct
    )
    {
        var path = $"/api/packets/{packet.Id}/deliveries";
        Assert.Equal("review", packet.Status);
        using var response = await client.PostAsJsonAsync(
            path,
            new QueueDeliveryRequest(packet.Revision),
            ct
        );
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(await Get<DeliveryResponse[]>(client, path, ct));
    }

    private static async Task ReviewAndDeliver(
        HttpClient client,
        PacketResponse packet,
        CancellationToken ct
    )
    {
        var path = $"/api/packets/{packet.Id}";
        var refs = $"/api/references/packets/{packet.Id}";
        await AssertWithheld(client, packet, ct);
        Assert.Equal(["pod", "bol", "bol"], packet.Documents.Select(d => d.Type));
        var prediction = await Get<ReferenceReview>(
            client,
            $"{refs}/review?revision={packet.Revision}",
            ct
        );
        Assert.Equal(3, prediction.Results.Length);
        Assert.All(prediction.Results, row => Assert.Equal("ambiguous", row.Status));

        // The two BOL pages came in continuation-first. Review the printed page numbers,
        // combine those pages and put the complete BOL ahead of the separate proof of delivery.
        var pod = packet.Documents[0];
        var bol = packet.Documents[2];
        bol.PageIds.Add(Assert.Single(packet.Documents[1].PageIds));
        pod.BusinessReference = bol.BusinessReference = "000023";
        var draft = await Read<PacketResponse>(
            await client.PutAsJsonAsync(
                $"{path}/review",
                new ReviewRequest(packet.Revision, [bol, pod], false),
                ct
            ),
            ct
        );
        var run = await Extraction(client, draft, ct);
        var podFields = Assert.Single(run.Results, r => r.DocumentId == pod.Id).Fields;
        Assert.Equal("missing", Assert.Single(podFields, f => f.Name == "gate").Status);
        var edit = await Post<ExtractionCorrectionResponse>(
            client,
            $"/api/extraction/{packet.Id}/corrections",
            new ExtractionCorrection(
                draft.Revision,
                run.Id,
                pod.Id,
                "gate",
                "WEST GATE",
                "Read the delivery terminal on the signed proof of delivery.",
                []
            ),
            ct
        );
        Assert.Equal(draft.Revision + 1, edit.Packet.Revision);
        await AssertWithheld(client, edit.Packet, ct);
        var approved = await Read<PacketResponse>(
            await client.PutAsJsonAsync(
                $"{path}/review",
                new ReviewRequest(edit.Packet.Revision, edit.Packet.Documents, true),
                ct
            ),
            ct
        );
        Assert.Equal("approved", approved.Status);
        var lookup = await Post<ReferenceResult[]>(
            client,
            $"{refs}/lookup",
            new ReferenceLookupRequest(approved.Id, approved.Revision),
            ct
        );
        using (var blocked = await client.GetAsync($"{path}/export", ct))
            Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        foreach (var (document, record) in new[] { (bol, "east"), (pod, "west") })
        {
            var row = Assert.Single(lookup, r => r.DocumentId == document.Id);
            Assert.Equal("ambiguous", row.Status);
            Assert.Equal(["east", "west"], row.Matches.Select(m => m.RecordId).Order());
            var verified = await Post<ReferenceResult>(
                client,
                $"{refs}/verify",
                new ReferenceVerifyRequest(
                    approved.Id,
                    approved.Revision,
                    document.Id,
                    row.ResultHash,
                    record
                ),
                ct
            );
            Assert.True(verified.Synthetic);
            Assert.Equal("verified", verified.Status);
            Assert.Equal(record, Assert.Single(verified.Matches).RecordId);
        }

        // Synthetic verification is only eligible for a local simulation, not a real connector.
        var queued = await Post<DeliveryResponse>(
            client,
            $"{path}/deliveries",
            new QueueDeliveryRequest(approved.Revision),
            ct
        );
        var delivered = await Until(
            async () =>
                Assert.Single(await Get<DeliveryResponse[]>(client, $"{path}/deliveries", ct)),
            d => d.Status is not ("queued" or "processing"),
            ct
        );
        Assert.True(delivered.Status == "delivered", delivered.Error);
        Assert.Equal(queued.Id, delivered.Id);
        Assert.Equal(approved.Id, delivered.PacketId);
        Assert.Equal(approved.Revision, delivered.Revision);
        var bytes = await Download(client, delivered.ArtifactUrl!, ct);
        Assert.Equal(delivered.Sha256, Sha(bytes));
        CheckArtifact(bytes, packet, approved, delivered.Id);
    }

    private static void CheckArtifact(
        byte[] bytes,
        PacketResponse original,
        PacketResponse approved,
        string deliveryId
    )
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        JsonElement Json(string file)
        {
            var json = JsonSerializer.Deserialize<JsonElement>(Entry(zip, file));
            var raw = json.GetRawText();
            Assert.DoesNotContain("private-", raw);
            Assert.DoesNotContain(Mailbox, raw);
            Assert.DoesNotContain("graph.microsoft.com", raw);
            return json;
        }
        var receipt = Json("delivery-receipt.json");
        Assert.Equal("simulation", receipt.GetProperty("transport").GetString());
        Assert.False(receipt.GetProperty("externalSystemContacted").GetBoolean());
        Assert.Equal(deliveryId, receipt.GetProperty("deliveryId").GetString());
        Assert.Equal(original.Id, approved.Id);
        Assert.Equal(approved.Id, receipt.GetProperty("packetId").GetString());
        Assert.Equal(approved.Revision, receipt.GetProperty("revision").GetInt32());
        Assert.Equal(6, zip.Entries.Count);
        var manifest = Json("manifest.json");
        Assert.Equal(approved.Id, manifest.GetProperty("id").GetString());
        Assert.Equal(approved.Revision, manifest.GetProperty("revision").GetInt32());
        var attachments = manifest.GetProperty("attachments").EnumerateArray().ToArray();
        Assert.Equal(original.Attachments.Length, attachments.Length);
        for (var i = 0; i < attachments.Length; i++)
        {
            var input = original.Attachments[i];
            var output = attachments[i];
            Assert.Equal(input.Id, output.GetProperty("id").GetString());
            Assert.Equal(input.Occurrence, output.GetProperty("occurrence").GetInt32());
            Assert.Equal(input.Name, output.GetProperty("name").GetString());
            Assert.Equal(input.Sha256, output.GetProperty("sha256").GetString());
            Assert.Equal(input.SizeBytes, output.GetProperty("sizeBytes").GetInt64());
        }
        var sources = approved.ReviewSources;
        Assert.Equal(original.ReviewSources, sources);
        var exported = manifest.GetProperty("sources").EnumerateArray().ToArray();
        Assert.Equal(sources.Length, exported.Length);
        for (var i = 0; i < sources.Length; i++)
        {
            var source = sources[i];
            var output = exported[i];
            Assert.Equal(JsonValueKind.Object, output.ValueKind);
            Assert.Equal(source.Id, output.GetProperty("id").GetString());
            Assert.Equal(source.Name, output.GetProperty("name").GetString());
            Assert.Equal(source.PageCount, output.GetProperty("pageCount").GetInt32());
            Assert.NotNull(source.Sha256);
            Assert.Equal(source.Sha256, output.GetProperty("sha256").GetString());
            Assert.NotNull(source.Origin);
            Assert.Equal(
                source.Origin,
                output.GetProperty("origin").Deserialize<SourceOrigin>(Contract.Json)
            );
        }
        var documents = manifest.GetProperty("documents").EnumerateArray().ToArray();
        var fields = Json("fields.json").Deserialize<ApprovedFieldExport>(Contract.Json)!;
        Assert.Equal(approved.Id, fields.PacketId);
        Assert.Equal(approved.Revision, fields.Revision);
        Assert.Equal(approved.Workflow.Hash, fields.WorkflowHash);
        Assert.Equal(2, documents.Length);
        Assert.Equal(2, fields.Documents.Length);
        var evidence = Json("platform.json")
            .GetProperty("referenceEvidence")
            .EnumerateArray()
            .ToArray();
        Assert.Equal(2, evidence.Length);
        var pages = PaperworkFixture.Read<Dictionary<string, string[]>>("pages.json");
        Check(0, "001-bol.pdf", "B-1001", "east", [pages["mixed.pdf"][2], pages["mixed.pdf"][0]]);
        Check(1, "002-pod.pdf", "P-1005", "west", pages["sample.pdf"]);

        void Check(int index, string name, string number, string record, string[] expectedText)
        {
            var id = approved.Documents[index].Id;
            Assert.Equal(name, documents[index].GetProperty("file").GetString());
            Assert.Equal(id, documents[index].GetProperty("id").GetString());
            var row = Assert.Single(evidence, r => r.GetProperty("documentId").GetString() == id);
            Assert.Equal("verified", row.GetProperty("status").GetString());
            Assert.Equal("000023", row.GetProperty("reference").GetString());
            Assert.Equal(
                record,
                Assert
                    .Single(row.GetProperty("matches").EnumerateArray())
                    .GetProperty("recordId")
                    .GetString()
            );
            var document = fields.Documents[index];
            Assert.Equal(id, document.DocumentId);
            Assert.Equal(["document_number", "gate"], document.Fields.Select(f => f.Name));
            Assert.Equal(number, document.Fields[0].Value);
            Assert.Equal("extracted", document.Fields[0].Status);
            Assert.Equal(index == 1 ? "WEST GATE" : null, document.Fields[1].Value);
            Assert.Equal(index == 1 ? "corrected" : "missing", document.Fields[1].Status);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(Entry(zip, name));
            Assert.Equal(expectedText.Length, pdf.NumberOfPages);
            var mapped = documents[index].GetProperty("pages").EnumerateArray().ToArray();
            var approvedIds = approved.Documents[index].PageIds;
            Assert.Equal(expectedText.Length, mapped.Length);
            Assert.Equal(expectedText.Length, approvedIds.Count);
            for (var i = 0; i < expectedText.Length; i++)
            {
                var input = Assert.Single(original.Pages, page => page.Id == approvedIds[i]);
                var source = Assert.Single(sources, s => s.Id == input.SourceId);
                Assert.Equal(input.Id, mapped[i].GetProperty("pageId").GetString());
                Assert.Equal(source.Id, mapped[i].GetProperty("sourceId").GetString());
                Assert.Equal(source.Name, mapped[i].GetProperty("sourceName").GetString());
                Assert.Equal(input.PageNumber, mapped[i].GetProperty("pageNumber").GetInt32());
                var origin = mapped[i]
                    .GetProperty("origin")
                    .Deserialize<PageOrigin>(Contract.Json)!;
                Assert.NotNull(origin);
                Assert.Equal(input.Origin, origin);
                Assert.Equal(source.Origin, origin.Source);
                Assert.Equal(input.PageNumber, origin.OriginalPageNumber);
                Assert.Equal(expectedText[i], input.Text.ReplaceLineEndings("\n"));
                Assert.Equal(
                    expectedText[i],
                    ContentOrderTextExtractor.GetText(pdf.GetPage(i + 1)).ReplaceLineEndings("\n")
                );
            }
        }
    }
}
