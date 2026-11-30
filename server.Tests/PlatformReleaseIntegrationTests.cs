using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class PlatformReleaseIntegrationTests
{
    [Fact]
    public async Task ApprovedExportContainsCurrentExtractionAndVerifiedReferenceEvidenceAndEditBlocksBothDownloads()
    {
        await using var app = new ReleaseFactory();
        using var client = app.Client();
        var setup = await app.ConfiguredPacket(client);
        var packetJson = await Get<JsonElement>(client, $"/api/packets/{setup.Packet.Id}");
        var history = await Get<JsonElement>(client, $"/api/extraction/{setup.Packet.Id}");
        var rawRun = Assert.Single(history.GetProperty("runs").EnumerateArray());
        var workflowSha256 = packetJson.GetProperty("workflowSha256").GetString();
        Assert.Equal(ExtractionStorage.Hash(setup.Packet.Workflow), workflowSha256);
        Assert.NotEqual(setup.Packet.Workflow.Hash, workflowSha256);
        Assert.Equal(workflowSha256, rawRun.GetProperty("workflowSha256").GetString());
        var reference = Assert.Single(
            await Get<ReferenceResult[]>(client, $"/api/references/packets/{setup.Packet.Id}")
        );
        string reviewUrl = $"/api/references/packets/{setup.Packet.Id}/review?revision=";
        var pending = await Get<ReferenceReview>(client, reviewUrl + setup.Packet.Revision);
        Assert.False(pending.AllVerified);
        Assert.False(pending.CanRelease);
        Assert.Equal("approval", pending.ReleaseBlocker);
        Assert.Equal("candidate", Assert.Single(pending.Results).Status);
        Assert.Empty(pending.PreviouslyVerifiedDocumentIds);
        await Post<ReferenceResult>(
            client,
            $"/api/references/packets/{setup.Packet.Id}/verify",
            new ReferenceVerifyRequest(
                setup.Packet.Id,
                setup.Packet.Revision,
                reference.DocumentId,
                reference.ResultHash,
                "artificial-order-record"
            )
        );
        var approved = await Review(client, setup.Packet, true);
        await Blocked(client, reviewUrl + setup.Packet.Revision);
        var ready = await Get<ReferenceReview>(client, reviewUrl + approved.Revision);
        Assert.True(ready.AllVerified);
        Assert.True(ready.CanRelease);
        Assert.Null(ready.ReleaseBlocker);
        Assert.Equal(approved.Revision, Assert.Single(ready.Results).Revision);
        Assert.Equal("verified", ready.Results[0].Status);
        string download = Download(approved);
        using var pdf = await client.GetAsync(download);
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith(
            "%PDF-",
            Encoding.ASCII.GetString(await pdf.Content.ReadAsByteArrayAsync())
        );
        using var export = await client.GetAsync($"/api/packets/{approved.Id}/export");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        using var zipBytes = new MemoryStream(await export.Content.ReadAsByteArrayAsync());
        using var zip = new ZipArchive(zipBytes);
        using (var embeddedPdf = zip.Entries.Single(e => e.Name.EndsWith(".pdf")).Open())
        using (var buffer = new MemoryStream())
        {
            await embeddedPdf.CopyToAsync(buffer);
            Assert.Equal(await pdf.Content.ReadAsByteArrayAsync(), buffer.ToArray());
        }
        Assert.Equal(
            zipBytes.ToArray(),
            await client.GetByteArrayAsync($"/api/packets/{approved.Id}/export")
        );
        var platform = await ReadEntry(zip, "platform.json");
        using var evidence = JsonDocument.Parse(platform);
        var root = evidence.RootElement;
        Assert.Equal(approved.Id, root.GetProperty("packetId").GetString());
        Assert.Equal(approved.Revision, root.GetProperty("revision").GetInt32());
        Assert.Equal(approved.Workflow.Hash, root.GetProperty("workflowHash").GetString());
        var verified = Assert.Single(root.GetProperty("referenceEvidence").EnumerateArray());
        Assert.Equal("verified", verified.GetProperty("status").GetString());
        Assert.Equal(approved.Revision, verified.GetProperty("revision").GetInt32());
        Assert.Equal(setup.Dataset.Hash, verified.GetProperty("datasetHash").GetString());
        Assert.True(verified.GetProperty("synthetic").GetBoolean());
        var extraction = Assert.Single(root.GetProperty("extractionRuns").EnumerateArray());
        Assert.Equal(approved.Revision, extraction.GetProperty("packetRevision").GetInt32());
        Assert.Equal(
            ExtractionStorage.Hash(approved.Workflow),
            extraction.GetProperty("workflowSha256").GetString()
        );
        var result = Assert.Single(extraction.GetProperty("results").EnumerateArray());
        Assert.Equal(
            Assert.Single(approved.Documents).Id,
            result.GetProperty("documentId").GetString()
        );
        Assert.Equal(setup.Definition.Sha256, result.GetProperty("definitionSha256").GetString());
        var field = Assert.Single(result.GetProperty("fields").EnumerateArray());
        Assert.Equal("125.50", field.GetProperty("value").GetString());
        Assert.Equal("extracted", field.GetProperty("status").GetString());
        Assert.NotEmpty(field.GetProperty("evidence").EnumerateArray());
        using var manifest = JsonDocument.Parse(await ReadEntry(zip, "manifest.json"));
        Assert.Equal(approved.Revision, manifest.RootElement.GetProperty("revision").GetInt32());
        foreach (var json in new[] { platform, manifest.RootElement.GetRawText() })
        {
            Assert.DoesNotContain(ReleaseFactory.PrivateMarker, json);
            Assert.DoesNotContain("ocrJson", json);
            Assert.DoesNotContain("operationUrl", json);
            Assert.DoesNotContain("AzureKey", json);
            Assert.DoesNotContain("JevApiKey", json);
        }
        approved.Documents[0].BusinessReference = "ARTIFICIAL-CORRECTED-UNVERIFIED";
        var edited = await Review(client, approved, false);
        Assert.Equal("review", edited.Status);
        Assert.Equal(approved.Revision + 1, edited.Revision);
        var changed = await Get<ReferenceReview>(client, reviewUrl + edited.Revision);
        Assert.False(changed.CanRelease);
        Assert.False(changed.AllVerified);
        Assert.Empty(changed.Results);
        Assert.Equal(reference.DocumentId, Assert.Single(changed.PreviouslyVerifiedDocumentIds));
        await Blocked(client, $"/api/packets/{approved.Id}/export");
        await Blocked(client, download);
        // Historical successful ZIP bytes remain an exact approved-revision artifact.
        Assert.Equal(approved.Revision, evidence.RootElement.GetProperty("revision").GetInt32());
    }

    [Fact]
    public async Task CommittedBundleReceiptRejectsMissingOrModifiedArtifactInsteadOfRegenerating()
    {
        await using var app = new ReleaseFactory();
        using var client = app.Client();
        var store = app.Services.GetRequiredService<Store>();
        var packet = Worker.Demo(store);
        // Demo intake also enqueues processing. Use the same processor so it cannot
        // race and overwrite a hand-set review status while we approve the fixture.
        await app.Services.GetRequiredService<PacketProcessor>().Process(packet.Id, default);
        var reviewed = store.Get(packet.Id)!;
        var approval = store.Review(packet.Id, new(reviewed.Revision, reviewed.Documents, true));
        Assert.Equal(200, approval.Code);
        var approved = approval.Packet!;
        var url = $"/api/packets/{packet.Id}/export";
        var original = await client.GetByteArrayAsync(url);
        var dir = Path.Combine(store.Root, packet.Id, "exports", approved.Revision.ToString());
        var path = Assert.Single(Directory.GetFiles(dir, "*.zip"));
        File.WriteAllBytes(path, [1, 2, 3]);
        using (var response = await client.GetAsync(url))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        File.Delete(path);
        using (var response = await client.GetAsync(url))
            Assert.False(response.IsSuccessStatusCode);
        Assert.False(File.Exists(path));
        File.WriteAllBytes(path, original);
        Assert.Equal(original, await client.GetByteArrayAsync(url));
    }

    [Fact]
    public async Task ApprovalAloneCannotReleaseConfiguredButUnverifiedBusinessEvidence()
    {
        await using var app = new ReleaseFactory();
        using var client = app.Client();
        var setup = await app.ConfiguredPacket(client);
        var approved = await Review(client, setup.Packet, true);
        Assert.Equal("approved", approved.Status);
        await Blocked(client, $"/api/packets/{approved.Id}/export");
        await Blocked(client, Download(approved));
        var reference = Assert.Single(
            await Post<ReferenceResult[]>(
                client,
                $"/api/references/packets/{approved.Id}/lookup",
                new ReferenceLookupRequest(approved.Id, approved.Revision)
            )
        );
        Assert.NotEqual("verified", reference.Status);
        await Post<ReferenceResult>(
            client,
            $"/api/references/packets/{approved.Id}/verify",
            new ReferenceVerifyRequest(
                approved.Id,
                approved.Revision,
                reference.DocumentId,
                reference.ResultHash,
                "artificial-order-record"
            )
        );
        using var released = await client.GetAsync($"/api/packets/{approved.Id}/export");
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        // Missing extraction for an already-approved revision still blocks release even
        // with a current, verified reference and a previously successful export.
        var store = app.Services.GetRequiredService<Store>();
        using (var c = new SqliteConnection(store.ConnectionString))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText =
                "DELETE FROM extraction_objects WHERE kind='run' AND json_extract(json,'$.packetId')=$id AND json_extract(json,'$.packetRevision')=$revision";
            q.Parameters.AddWithValue("$id", approved.Id);
            q.Parameters.AddWithValue("$revision", approved.Revision);
            Assert.True(q.ExecuteNonQuery() > 0);
        }
        var review = await Get<ReferenceReview>(
            client,
            $"/api/references/packets/{approved.Id}/review?revision={approved.Revision}"
        );
        Assert.True(review.AllVerified);
        Assert.False(review.CanRelease);
        Assert.Equal("extraction", review.ReleaseBlocker);
        await Blocked(client, $"/api/packets/{approved.Id}/export");
    }

    [Theory]
    [InlineData("$.documentHash")]
    [InlineData("$.workflowHash")]
    public async Task EveryCurrentDocumentNeedsVerifiedEvidenceWithBothDigests(string missingField)
    {
        using var fixture = new ConnectorTestFixture();
        var service = fixture.References;
        var dataset = service.Create(
            new("orders", "Orders", false, [new("001", "one", "Order one")])
        );
        var packet = fixture.Ready(
            new("local", dataset.Id, dataset.Version, dataset.Hash, RequireVerified: true)
        );
        var first = packet.Documents[0];
        first.BusinessReference = "001";
        var page = new Page();
        var second = new Document
        {
            Type = first.Type,
            BusinessReference = "001",
            PageIds = [page.Id],
        };
        packet.Pages.Add(page);
        packet.Documents.Add(second);
        fixture.Store.Save(packet);
        var lookups = await service.LookupAsync(new(packet.Id, packet.Revision), default);
        void Verify(Document document)
        {
            var lookup = lookups.Single(r => r.DocumentId == document.Id);
            service.Verify(new(packet.Id, packet.Revision, document.Id, lookup.ResultHash, "one"));
        }

        Verify(first);
        var partial = service.Review(packet.Id, packet.Revision);
        Assert.False(partial.AllVerified);
        Assert.False(partial.CanRelease);
        Assert.Equal("references", partial.ReleaseBlocker);
        Assert.Equal("candidate", partial.Results.Single(r => r.DocumentId == second.Id).Status);
        Verify(second);
        Assert.True(service.Review(packet.Id, packet.Revision).CanRelease);

        // Simulate an older stored verified row, keeping the history and status intact.
        using (var c = new SqliteConnection(fixture.Store.ConnectionString))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText =
                "UPDATE reference_results SET json=json_remove(json,$field) WHERE packet_id=$id AND document_id=$doc";
            q.Parameters.AddWithValue("$field", missingField);
            q.Parameters.AddWithValue("$id", packet.Id);
            q.Parameters.AddWithValue("$doc", second.Id);
            Assert.Equal(1, q.ExecuteNonQuery());
        }
        var blocked = service.Review(packet.Id, packet.Revision);
        Assert.False(blocked.CanRelease);
        Assert.False(blocked.AllVerified);
        Assert.Equal("references", blocked.ReleaseBlocker);
        Assert.Equal("verified", blocked.Results.Single(r => r.DocumentId == first.Id).Status);
        var stale = blocked.Results.Single(r => r.DocumentId == second.Id);
        Assert.Equal("stale", stale.Status);
        Assert.Empty(stale.Matches);
        Assert.Empty(stale.CandidateReferences!);
        Assert.Empty(stale.ResultHash);
        Assert.Throws<InvalidOperationException>(() => Verify(second));
        Assert.Equal(
            "verified",
            service.Results(packet.Id).Single(r => r.DocumentId == second.Id).Status
        );
        Assert.Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(fixture.Store, packet));

        await service.LookupAsync(new(packet.Id, packet.Revision, second.Id), default);
        var repaired = service.Review(packet.Id, packet.Revision);
        Assert.False(repaired.CanRelease);
        Assert.Equal("candidate", repaired.Results.Single(r => r.DocumentId == second.Id).Status);
        Verify(second);
        Assert.True(service.Review(packet.Id, packet.Revision).CanRelease);
    }

    [Fact]
    public async Task ReviewSuggestsOnlyEligibleDocumentLocalValuesUntilTheReviewerSavesOne()
    {
        using var fixture = new ConnectorTestFixture();
        var service = fixture.References;
        var data = service.Create(
            new("shipments", "Shipments", false, [new("001", "one", "Shipment one")])
        );
        var packet = fixture.Ready(
            new("local", data.Id, data.Version, data.Hash, IdentifierKinds: ["shipment", "order"])
        );
        packet.Workflow = packet.Workflow! with { RequiredIdentifierKinds = ["shipment"] };
        packet.Status = "review";
        var doc = Assert.Single(packet.Documents);
        packet.IdentifierCandidates =
        [
            new("order", "wrong-kind", doc.PageIds, ""),
            new("shipment", "wrong-document", ["elsewhere"], ""),
            new("shipment", "001", doc.PageIds, ""),
        ];
        fixture.Store.Save(packet);
        await service.LookupAsync(new(packet.Id, packet.Revision), default);
        var single = Assert.Single(service.Review(packet.Id, packet.Revision).Results);
        Assert.Equal("candidate", single.Status);
        Assert.Equal(new[] { "001" }, single.CandidateReferences);
        Assert.Throws<InvalidOperationException>(() =>
            service.Verify(new(packet.Id, packet.Revision, doc.Id, single.ResultHash, "one"))
        );
        packet.IdentifierCandidates.Add(new("shipment", "002", doc.PageIds, ""));
        fixture.Store.Save(packet);
        await service.LookupAsync(new(packet.Id, packet.Revision), default);
        var multiple = Assert.Single(service.Review(packet.Id, packet.Revision).Results);
        Assert.Equal("ambiguous", multiple.Status);
        Assert.Equal(new[] { "001", "002" }, multiple.CandidateReferences);

        // A historical identifier-only row may offer a value no longer eligible on this document.
        packet.IdentifierCandidates.RemoveAt(packet.IdentifierCandidates.Count - 1);
        fixture.Store.Save(packet);
        var stale = Assert.Single(service.Review(packet.Id, packet.Revision).Results);
        Assert.Equal("stale", stale.Status);
        Assert.Empty(stale.Matches);
        Assert.Empty(stale.CandidateReferences!);
    }

    [Fact]
    public async Task ReviewChecksLiveHttpProfileWithoutCallingOrDisclosingIt()
    {
        using var fixture = new ConnectorTestFixture();
        var calls = 0;
        await using var server = new ConnectorHttpDouble(async context =>
        {
            Interlocked.Increment(ref calls);
            await JsonSerializer.SerializeAsync(
                context.Response.OutputStream,
                new[] { new ReferenceEntry("001", "one", "Example order") },
                Contract.Json
            );
        });
        fixture.SetConnector("orders", "httpLookup", endpoint: server.Url);
        var service = new ReferenceService(fixture.Store, fixture.Catalog);
        var packet = fixture.Ready(
            new(
                "http",
                ConnectorId: "orders",
                RequireVerified: true,
                ConnectorBindingHash: fixture.Catalog.BindingHash("orders")
            )
        );
        packet.Documents[0].BusinessReference = "001";
        fixture.Store.Save(packet);
        var lookup = Assert.Single(
            await service.LookupAsync(new(packet.Id, packet.Revision), default)
        );
        service.Verify(
            new(packet.Id, packet.Revision, lookup.DocumentId, lookup.ResultHash, "one")
        );
        Assert.True(service.Review(packet.Id, packet.Revision).CanRelease);

        const string rebound = "https://example.invalid/private-lookup";
        fixture.SetConnector("orders", "httpLookup", endpoint: rebound);
        var blocked = service.Review(packet.Id, packet.Revision);
        Assert.False(blocked.AllVerified);
        Assert.False(blocked.CanRelease);
        Assert.Equal("references", blocked.ReleaseBlocker);
        Assert.Equal("stale", Assert.Single(blocked.Results).Status);
        Assert.Empty(blocked.Results[0].Matches);
        Assert.Equal("verified", Assert.Single(service.Results(packet.Id)).Status);
        Assert.Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(fixture.Store, packet));
        var json = JsonSerializer.Serialize(blocked, Contract.Json);
        Assert.DoesNotContain(server.Url, json);
        Assert.DoesNotContain(rebound, json);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ApprovedOutputKeepsWriterLeaseUntilBytesAreReadyThenWaitingReviewInvalidatesFutureExport()
    {
        await using var app = new ReleaseFactory();
        using var client = app.Client();
        var setup = await app.ConfiguredPacket(client);
        var reference = Assert.Single(
            await Get<ReferenceResult[]>(client, $"/api/references/packets/{setup.Packet.Id}")
        );
        await Post<ReferenceResult>(
            client,
            $"/api/references/packets/{setup.Packet.Id}/verify",
            new ReferenceVerifyRequest(
                setup.Packet.Id,
                setup.Packet.Revision,
                reference.DocumentId,
                reference.ResultHash,
                "artificial-order-record"
            )
        );
        var approved = await Review(client, setup.Packet, true);
        var store = app.Services.GetRequiredService<Store>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var output = Task.Run(() => store.ApprovedOutput(approved.Id, packet =>
            {
                // Nested read-only release checks must work while the outer immediate transaction is held.
                var bytes = Pdfs.Export(packet, store);
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Test failed to release output callback.");
                return bytes;
            }));
        Task<HttpResponseMessage>? edit = null;
        try
        {
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10)),
                "Approved output never reached its callback."
            );
            approved.Documents[0].BusinessReference = "ARTIFICIAL-CONCURRENT-CORRECTION";
            edit = client.PutAsJsonAsync(
                $"/api/packets/{approved.Id}/review",
                new ReviewRequest(approved.Revision, approved.Documents, false)
            );
            // A live HTTP write must remain pending while byte generation owns the immediate lease.
            var first = await Task.WhenAny(edit, Task.Delay(250));
            Assert.NotSame(edit, first);
            Assert.False(output.IsCompleted);
        }
        finally
        {
            release.Set();
        }
        var bytes = await output.WaitAsync(TimeSpan.FromSeconds(20));
        using (var zip = new ZipArchive(new MemoryStream(bytes)))
        using (var manifest = JsonDocument.Parse(await ReadEntry(zip, "manifest.json")))
            Assert.Equal(
                approved.Revision,
                manifest.RootElement.GetProperty("revision").GetInt32()
            );
        using var response = await edit!.WaitAsync(TimeSpan.FromSeconds(20));
        var changed = await Body<PacketResponse>(response);
        Assert.Equal("review", changed.Status);
        Assert.Equal(approved.Revision + 1, changed.Revision);
        await Blocked(client, $"/api/packets/{approved.Id}/export");
        await Blocked(client, Download(approved));
    }

    private static string Download(PacketResponse packet) =>
        $"/api/packets/{packet.Id}/documents/{Assert.Single(packet.Documents).Id}/download";

    private static async Task Blocked(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    private static async Task<string> ReadEntry(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static async Task<PacketResponse> Review(
        HttpClient client,
        PacketResponse packet,
        bool approve
    )
    {
        using var response = await client.PutAsJsonAsync(
            $"/api/packets/{packet.Id}/review",
            new ReviewRequest(packet.Revision, packet.Documents, approve)
        );
        return await Body<PacketResponse>(response);
    }

    private static async Task<T> Get<T>(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        return await Body<T>(response);
    }

    private static async Task<T> Post<T>(HttpClient client, string url, object body)
    {
        using var response = await client.PostAsJsonAsync(url, body);
        return await Body<T>(response);
    }

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        string json = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.IsSuccessStatusCode,
            $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {json}"
        );
        return JsonSerializer.Deserialize<T>(json, Contract.Json)!;
    }

    private sealed record Configured(
        PacketResponse Packet,
        ReferenceDataset Dataset,
        ExtractionDefinitionResponse Definition
    );

    private sealed class ReleaseFactory : WebApplicationFactory<Program>
    {
        public const string PrivateMarker = "ARTIFICIAL-private-provider-configuration-marker";
        public string Root { get; } =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "opencode",
                "release-integration-" + Guid.NewGuid().ToString("N")
            );

        public ReleaseFactory() => Directory.CreateDirectory(Root);

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = Path.Combine(Root, "data"),
                            ["paprika:Mode"] = "simulation",
                            ["paprika:Operations:Mode"] = "local",
                            ["paprika:AzureKey"] = PrivateMarker,
                            ["paprika:JevApiKey"] = PrivateMarker,
                        }
                    )
            );

        public HttpClient Client()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            return client;
        }

        public async Task<Configured> ConfiguredPacket(HttpClient client)
        {
            var data = await Post<ReferenceDataset>(
                client,
                "/api/references/datasets",
                new ReferenceDatasetRequest(
                    "artificial-orders",
                    "ARTIFICIAL export acceptance",
                    true,
                    [
                        new(
                            "ORDER-9001",
                            "artificial-order-record",
                            "ARTIFICIAL; no customer evidence"
                        ),
                    ]
                )
            );
            var definition = await Post<ExtractionDefinitionResponse>(
                client,
                "/api/extraction/definitions",
                new ExtractionDefinition(
                    "artificial-total",
                    1,
                    [
                        new(
                            "total",
                            "number",
                            Pattern: @"Total:\s*(?<value>[0-9]+\.[0-9]{2})",
                            Required: true
                        ),
                    ],
                    [],
                    "invoice"
                )
            );
            var catalog = await Get<WorkflowCatalogResponse>(client, "/api/workflows");
            var baseline = catalog.Entries.Single(e =>
                e.Kind == "workflow" && e.Id == "general-logistics" && e.Version == 1
            );
            var config = baseline.Workflow! with
            {
                Mode = "simulation",
                Model = Simulation.Model,
                DefaultSplit = new("separate"),
                IdentifierKinds = ["order"],
                Capabilities = new(
                    Reference: new(
                        "local",
                        data.Id,
                        data.Version,
                        data.Hash,
                        RequireVerified: true
                    ),
                    Extraction: new(definition.Definition.Id, 1, definition.Sha256)
                ),
            };
            var draft = await Post<CatalogEntry>(
                client,
                "/api/workflows/catalog",
                new CreateCatalogRequest(
                    "workflow",
                    "release-" + Guid.NewGuid().ToString("N"),
                    "ARTIFICIAL release acceptance",
                    "Isolated fixture",
                    Workflow: config
                )
            );
            var published = await Post<CatalogEntry>(
                client,
                $"/api/workflows/catalog/workflow/{draft.Id}/{draft.Version}/publish",
                new RevisionRequest(draft.Revision)
            );
            return new(
                await Upload(
                    client,
                    "INVOICE\nOrder: ORDER-9001\nTotal: 125.50\nARTIFICIAL release fixture",
                    new(published.Id, published.Version)
                ),
                data,
                definition
            );
        }

        public async Task<PacketResponse> Upload(
            HttpClient client,
            string text,
            VersionRef? workflow = null
        )
        {
            string path = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".pdf");
            Pdfs.Synthetic(path, [text]);
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(await File.ReadAllBytesAsync(path));
            file.Headers.ContentType = new("application/pdf");
            form.Add(file, "files", "ARTIFICIAL-release-fixture.pdf");
            if (workflow is not null)
            {
                form.Add(new StringContent(workflow.Id), "workflowId");
                form.Add(new StringContent(workflow.Version.ToString()), "workflowVersion");
            }
            using var uploaded = await client.PostAsync("/api/packets", form);
            var packet = await Body<PacketResponse>(uploaded);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (packet.Status is "queued" or "processing")
            {
                await Task.Delay(40, timeout.Token);
                packet = await Get<PacketResponse>(client, $"/api/packets/{packet.Id}");
            }
            Assert.Equal("review", packet.Status);
            return packet;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
    }
}
