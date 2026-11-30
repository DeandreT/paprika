using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class ReferenceIntegrationTests
{
    [Fact]
    public async Task CompletedReferenceBlockCrashRestoresOnlyExactDerivedDocumentIdentity()
    {
        using var fixture = new ConnectorTestFixture();
        var data = fixture.References.Create(
            new(
                "recovery",
                "ARTIFICIAL recovery",
                true,
                [new("ORDER-9001", "record-9001", "ARTIFICIAL")]
            )
        );
        var packet = fixture.Ready(new("local", data.Id, data.Version, data.Hash));
        packet.Status = "processing";
        packet.IdentifierCandidates =
        [
            new("order", "ORDER-9001", packet.Documents[0].PageIds, "ARTIFICIAL visible text"),
        ];
        fixture.Store.Save(packet);
        var flow = new FlowPolicy(
            new("Reference recovery", [new("lookup", FlowBlockKind.Reference, [])])
        );
        var calls = 0;
        var handlers = new Dictionary<FlowBlockKind, FlowBlockHandler>
        {
            [FlowBlockKind.Reference] = async (context, ct) =>
            {
                calls++;
                await fixture.References.ProcessAsync(context.Packet, ct);
                return FlowBlockResult.Empty;
            },
        };
        var engine = new FlowEngine(fixture.Store);
        await engine.ExecuteAsync(packet, flow, handlers, default);
        Assert.Equal("completed", Assert.Single(engine.Get(packet)!.Executions).Status);
        // No final processing Save: simulate process death after block completion.
        var checkpoint = fixture.Store.Get(packet.Id)!;
        Assert.Equal("ORDER-9001", checkpoint.Documents[0].BusinessReference);
        var restored = JsonSerializer.Deserialize<Packet>(
            JsonSerializer.Serialize(checkpoint, Contract.Json),
            Contract.Json
        )!;
        restored.Documents[0].BusinessReference = "";
        fixture.References.RestoreDerivedReferences(restored);
        Assert.Equal("ORDER-9001", restored.Documents[0].BusinessReference);
        await new FlowEngine(fixture.Store).ExecuteAsync(restored, flow, handlers, default);
        Assert.Equal(1, calls);
        var mismatch = JsonSerializer.Deserialize<Packet>(
            JsonSerializer.Serialize(checkpoint, Contract.Json),
            Contract.Json
        )!;
        mismatch.Documents[0].BusinessReference = "";
        mismatch.Documents[0].PageIds.Reverse();
        fixture.References.RestoreDerivedReferences(mismatch);
        Assert.Equal("", mismatch.Documents[0].BusinessReference);
        mismatch = JsonSerializer.Deserialize<Packet>(
            JsonSerializer.Serialize(checkpoint, Contract.Json),
            Contract.Json
        )!;
        mismatch.Documents[0].BusinessReference = "";
        mismatch.Revision++;
        fixture.References.RestoreDerivedReferences(mismatch);
        Assert.Equal("", mismatch.Documents[0].BusinessReference);
    }

    [Fact]
    public async Task RealPdfPipelineLookupVerifyApproveCarryAndEditInvalidation()
    {
        await using var app = new ReferenceFactory();
        using var client = app.Client();
        var data = await Dataset(client, true);
        var workflow = await Workflow(
            client,
            new("local", data.Id, data.Version, data.Hash, RequireVerified: true)
        );
        var packet = await Upload(client, app, workflow);
        Assert.Equal("ORDER-9001", Assert.Single(packet.Documents).BusinessReference);
        var candidate = Assert.Single(
            await Read<ReferenceResult[]>(client, $"/api/references/packets/{packet.Id}")
        );
        Assert.Equal("candidate", candidate.Status);
        Assert.True(candidate.Synthetic);
        Assert.Equal(packet.Workflow.Hash, candidate.WorkflowHash);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await client.GetAsync($"/api/packets/{packet.Id}/export")).StatusCode
        );
        var bad = await client.PostAsJsonAsync(
            $"/api/references/packets/{packet.Id}/verify",
            new ReferenceVerifyRequest(
                packet.Id,
                packet.Revision,
                candidate.DocumentId,
                "stale-hash",
                "record-9001"
            )
        );
        Assert.Equal(HttpStatusCode.Conflict, bad.StatusCode);
        using var verifiedResponse = await client.PostAsJsonAsync(
            $"/api/references/packets/{packet.Id}/verify",
            new ReferenceVerifyRequest(
                packet.Id,
                packet.Revision,
                candidate.DocumentId,
                candidate.ResultHash,
                "record-9001"
            )
        );
        var verified = await Body<ReferenceResult>(verifiedResponse);
        Assert.Equal("local", verified.VerifiedBy);
        var approved = await Approve(client, packet);
        var carried = (
            await Read<ReferenceResult[]>(client, $"/api/references/packets/{packet.Id}")
        ).Single(row => row.Revision == approved.Revision);
        Assert.Equal("verified", carried.Status);
        Assert.NotEqual(verified.ResultHash, carried.ResultHash);
        Assert.Equal(verified.VerifiedBy, carried.VerifiedBy);
        using (var export = await client.GetAsync($"/api/packets/{packet.Id}/export"))
        {
            Assert.Equal(HttpStatusCode.OK, export.StatusCode);
            using var bytes = new MemoryStream(await export.Content.ReadAsByteArrayAsync());
            using var zip = new ZipArchive(bytes);
            Assert.Contains(zip.Entries, entry => entry.FullName.EndsWith(".pdf"));
            using var evidence = zip.GetEntry("platform.json")!.Open();
            using var json = await JsonDocument.ParseAsync(evidence);
            Assert.Contains("\"synthetic\":true", json.RootElement.GetRawText());
        }
        using (
            var actual = await client.PostAsJsonAsync(
                $"/api/connectors/out/packets/{packet.Id}/deliveries",
                new ConnectorDeliveryRequest(packet.Id, approved.Revision)
            )
        )
            Assert.Equal(HttpStatusCode.Conflict, actual.StatusCode);
        approved.Documents[0].BusinessReference = "EDITED-UNVERIFIED";
        using var editResponse = await client.PutAsJsonAsync(
            $"/api/packets/{packet.Id}/review",
            new ReviewRequest(approved.Revision, approved.Documents, false)
        );
        var edited = await Body<PacketResponse>(editResponse);
        Assert.Equal("review", edited.Status);
        // Reapproval alone cannot carry a verification for a changed reference.
        var reapproved = await Approve(client, edited);
        Assert.DoesNotContain(
            await Read<ReferenceResult[]>(client, $"/api/references/packets/{packet.Id}"),
            row => row.Revision == reapproved.Revision && row.Status == "verified"
        );
        using var blocked = await client.GetAsync($"/api/packets/{packet.Id}/export");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("Verify", await blocked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ConfiguredFolderActualExportRetryReceiptAndOriginalSimulationRemainSeparate()
    {
        await using var app = new ReferenceFactory();
        using var client = app.Client();
        var data = await Dataset(client, false);
        var workflow = await Workflow(
            client,
            new("local", data.Id, data.Version, data.Hash, RequireVerified: true, AutoVerify: true)
        );
        var packet = await Upload(client, app, workflow);
        var evidence = Assert.Single(
            await Read<ReferenceResult[]>(client, $"/api/references/packets/{packet.Id}")
        );
        Assert.Equal("verified", evidence.Status);
        Assert.False(evidence.Synthetic);
        packet = await Approve(client, packet);
        using var queueResponse = await client.PostAsJsonAsync(
            $"/api/connectors/out/packets/{packet.Id}/deliveries",
            new ConnectorDeliveryRequest(packet.Id, packet.Revision)
        );
        var queued = await Body<ConnectorDelivery>(queueResponse);
        Assert.False(queued.SyntheticReferenceEvidence);
        Assert.Equal("local", queued.RequestedBy);
        var deliveries = app.Services.GetRequiredService<ConnectorDeliveryStore>();
        Directory.Delete(app.Output);
        await deliveries.ProcessNextAsync(default);
        Assert.Equal("failed", Assert.Single(deliveries.All()).Status);
        Directory.CreateDirectory(app.Output);
        using var retryResponse = await client.PostAsJsonAsync(
            $"/api/connectors/deliveries/{queued.Id}/retry",
            new { }
        );
        var retried = await Body<ConnectorDelivery>(retryResponse);
        Assert.Equal(queued.IdempotencyKey, retried.IdempotencyKey);
        Assert.Equal(queued.ContentHash, retried.ContentHash);
        await deliveries.ProcessNextAsync(default);
        var delivered = Assert.Single(
            await Read<ConnectorDelivery[]>(client, "/api/connectors/deliveries")
        );
        Assert.True(delivered.TransportAcknowledged);
        Assert.Equal("pending", delivered.BusinessStatus);
        var target = Assert.Single(Directory.GetFiles(app.Output));
        Assert.Equal(delivered.ContentHash, Pdfs.SourceHash(target));
        using (var zip = ZipFile.OpenRead(target))
        {
            Assert.Contains(zip.Entries, entry => entry.FullName.EndsWith(".pdf"));
            using var stream = zip.GetEntry("reference-provenance.json")!.Open();
            using var json = await JsonDocument.ParseAsync(stream);
            Assert.False(json.RootElement.GetProperty("synthetic").GetBoolean());
        }
        using (
            var invalidReceipt = await client.PostAsJsonAsync(
                $"/api/connectors/deliveries/{queued.Id}/receipt",
                new ConnectorReceiptRequest("maybe", "receipt")
            )
        )
            Assert.Equal(HttpStatusCode.BadRequest, invalidReceipt.StatusCode);
        using (
            var receiptResponse = await client.PostAsJsonAsync(
                $"/api/connectors/deliveries/{queued.Id}/receipt",
                new ConnectorReceiptRequest("accepted", "independent-receipt")
            )
        )
            Assert.Equal(
                "accepted",
                (await Body<ConnectorDelivery>(receiptResponse)).BusinessStatus
            );
        using (
            var immutable = await client.PostAsJsonAsync(
                $"/api/connectors/deliveries/{queued.Id}/receipt",
                new ConnectorReceiptRequest("rejected", "changed")
            )
        )
            Assert.Equal(HttpStatusCode.Conflict, immutable.StatusCode);
        // The original simulator remains a distinct queue/artifact path.
        using var simulationResponse = await client.PostAsJsonAsync(
            $"/api/packets/{packet.Id}/deliveries",
            new QueueDeliveryRequest(packet.Revision)
        );
        var simulation = await Body<DeliveryResponse>(simulationResponse);
        Assert.Equal("simulation", simulation.Mode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        DeliveryResponse result;
        do
        {
            await Task.Delay(40, timeout.Token);
            result = Assert.Single(
                await Read<DeliveryResponse[]>(client, $"/api/packets/{packet.Id}/deliveries")
            );
        } while (result.Status is "queued" or "processing");
        Assert.Equal("delivered", result.Status);
        Assert.NotNull(result.ArtifactUrl);
        using var artifact = await client.GetAsync(result.ArtifactUrl);
        Assert.Equal(HttpStatusCode.OK, artifact.StatusCode);
        var previewWorkflow = await Workflow(
            client,
            new("local", data.Id, data.Version, data.Hash, RequireVerified: true, AutoVerify: true),
            publishVersion: false
        );
        var testPacket = await Upload(client, app, previewWorkflow, testRun: true);
        testPacket = await Approve(client, testPacket);
        using var testBlocked = await client.PostAsJsonAsync(
            $"/api/connectors/out/packets/{testPacket.Id}/deliveries",
            new ConnectorDeliveryRequest(testPacket.Id, testPacket.Revision)
        );
        Assert.Equal(HttpStatusCode.Conflict, testBlocked.StatusCode);
    }

    [Fact]
    public async Task HttpReferenceSnapshotPinsConfiguredBindingAndDoesNotFollowReboundEndpoint()
    {
        var calls = 0;
        await using var server = new ConnectorHttpDouble(async context =>
        {
            Interlocked.Increment(ref calls);
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(
                "[{\"reference\":\"ORDER-9001\",\"recordId\":\"remote-9001\",\"label\":\"ARTIFICIAL loopback fixture\"}]"u8.ToArray()
            );
        });
        await using var app = new ReferenceFactory(server.Url);
        using var client = app.Client();
        var workflow = await Workflow(
            client,
            new("http", ConnectorId: "lookup", RequireVerified: true)
        );
        var packet = await Upload(client, app, workflow);
        var pinned = packet.Workflow.Capabilities!.Reference!;
        Assert.NotNull(pinned.ConnectorBindingHash);
        Assert.Equal(
            app.Services.GetRequiredService<ConnectorCatalog>().BindingHash("lookup"),
            pinned.ConnectorBindingHash
        );
        Assert.Equal(1, calls);
        var candidate = Assert.Single(
            await Read<ReferenceResult[]>(client, $"/api/references/packets/{packet.Id}")
        );
        Assert.Equal("candidate", candidate.Status);
        var config = app.Services.GetRequiredService<IConfiguration>();
        config["paprika:Connectors:lookup:Endpoint"] =
            "http://127.0.0.1:1/rebound-must-never-be-called";
        using (
            var staleVerify = await client.PostAsJsonAsync(
                $"/api/references/packets/{packet.Id}/verify",
                new ReferenceVerifyRequest(
                    packet.Id,
                    packet.Revision,
                    candidate.DocumentId,
                    candidate.ResultHash,
                    "remote-9001"
                )
            )
        )
            Assert.Equal(HttpStatusCode.Conflict, staleVerify.StatusCode);
        using var lookupResponse = await client.PostAsJsonAsync(
            $"/api/references/packets/{packet.Id}/lookup",
            new ReferenceLookupRequest(packet.Id, packet.Revision)
        );
        var unavailable = Assert.Single(await Body<ReferenceResult[]>(lookupResponse));
        Assert.Equal("unavailable", unavailable.Status);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("verify before approval")]
    [InlineData("verify after approval")]
    [InlineData("duplicate across multiple approvals")]
    [InlineData("legacy manual carry")]
    [InlineData("changed alternative")]
    [InlineData("missing revision snapshot")]
    [InlineData("null documents")]
    [InlineData("missing original revision")]
    [InlineData("null candidate entry")]
    [InlineData("malformed snapshot JSON")]
    [InlineData("malformed lookup JSON")]
    [InlineData("unhashable archived workflow", """{"threshold":"NaN"}""")]
    [InlineData("unhashable archived workflow", """{"sampleRate":"Infinity"}""")]
    [InlineData("unhashable archived workflow", """{"maximumErrorUpperBound":"-Infinity"}""")]
    [InlineData("unanchored selection")]
    public async Task ApprovedShipmentRecheckKeepsOnlyTheOriginalVerifiedLookup(
        string scenario,
        string? archivedQuality = null
    )
    {
        var duplicates = scenario is not ("verify before approval" or "verify after approval");
        var selected = new ReferenceEntry("000018", "selected", "Selected shipment");
        var calls = 0;
        var changed = 0;
        await using var server = new ConnectorHttpDouble(async context =>
        {
            var alternative = new ReferenceEntry(
                selected.Reference,
                "alternative",
                Volatile.Read(ref changed) == 0 ? "Original" : "Changed"
            );
            ReferenceEntry[] matches =
                Interlocked.Increment(ref calls) == 1 || !duplicates
                    ? [selected]
                    : [alternative, selected];
            await JsonSerializer.SerializeAsync(
                context.Response.OutputStream,
                matches,
                Contract.Json
            );
        });
        await using var app = new ReferenceFactory(server.Url);
        using var client = app.Client();
        var workflow = await Workflow(
            client,
            new("http", ConnectorId: "lookup", RequireVerified: true),
            requireShipment: true
        );
        var packet = await Upload(
            client,
            app,
            workflow,
            pageText: "INVOICE\nShipment: 000018\nARTIFICIAL shipment fixture"
        );
        var doc = Assert.Single(packet.Documents);
        Assert.Equal(selected.Reference, doc.BusinessReference);
        var url = $"/api/references/packets/{packet.Id}";

        async Task<ReferenceResult> Lookup()
        {
            using var response = await client.PostAsJsonAsync(
                url + "/lookup",
                new ReferenceLookupRequest(packet.Id, packet.Revision, doc.Id)
            );
            return Assert.Single(await Body<ReferenceResult[]>(response));
        }

        async Task AssertRelease(bool allowed)
        {
            var review = await Read<ReferenceReview>(
                client,
                $"{url}/review?revision={packet.Revision}"
            );
            Assert.Equal(allowed, review.AllVerified);
            Assert.Equal(allowed, review.CanRelease);
            using var export = await client.GetAsync($"/api/packets/{packet.Id}/export");
            Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Conflict, export.StatusCode);
            if (allowed)
            {
                var row = Assert.Single(review.Results);
                Assert.Equal("local", row.VerifiedBy);
                Assert.Equal(selected, Assert.Single(row.Matches));
            }
            else
            {
                var row = Assert.Single(review.Results);
                Assert.Equal("ambiguous", row.Status);
                Assert.Equal(
                    ["alternative", selected.RecordId],
                    row.Matches.Select(m => m.RecordId)
                );
                Assert.Null(row.VerifiedBy);
            }
        }

        if (scenario == "verify after approval")
            packet = await Approve(client, packet);
        if (scenario == "legacy manual carry")
        {
            // Establish an edit before the lookup, while leaving the following carries untouched.
            foreach (var value in new[] { "", selected.Reference })
            {
                packet.Documents[0].BusinessReference = value;
                using var edited = await client.PutAsJsonAsync(
                    $"/api/packets/{packet.Id}/review",
                    new ReviewRequest(packet.Revision, packet.Documents, false)
                );
                packet = await Body<PacketResponse>(edited);
            }
        }
        var source =
            duplicates || scenario == "verify after approval"
                ? await Lookup()
                : Assert.Single(await Read<ReferenceResult[]>(client, url));
        Assert.Equal(duplicates ? "ambiguous" : "candidate", source.Status);
        using var verification = await client.PostAsJsonAsync(
            url + "/verify",
            new ReferenceVerifyRequest(
                packet.Id,
                packet.Revision,
                doc.Id,
                source.ResultHash,
                selected.RecordId
            )
        );
        var verified = await Body<ReferenceResult>(verification);
        if (packet.Status != "approved")
            packet = await Approve(client, packet);
        if (duplicates)
        {
            // An unchanged draft and another approval create two more historical carry links.
            using var draft = await client.PutAsJsonAsync(
                $"/api/packets/{packet.Id}/review",
                new ReviewRequest(packet.Revision, packet.Documents, false)
            );
            packet = await Body<PacketResponse>(draft);
            packet = await Approve(client, packet);
        }
        if (scenario == "legacy manual carry")
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(
                app.Services.GetRequiredService<Store>().ConnectionString
            );
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText =
                "UPDATE reference_results SET json=json_remove(json,'$.reviewedReference') WHERE packet_id=$id AND revision>=$anchor";
            q.Parameters.AddWithValue("$id", packet.Id);
            q.Parameters.AddWithValue("$anchor", verified.Revision);
            Assert.Equal(4, q.ExecuteNonQuery());
        }
        await AssertRelease(true);

        if (scenario == "changed alternative")
            Volatile.Write(ref changed, 1);
        if (
            scenario
            is "missing revision snapshot"
                or "null documents"
                or "missing original revision"
                or "null candidate entry"
                or "malformed snapshot JSON"
                or "malformed lookup JSON"
                or "unhashable archived workflow"
                or "unanchored selection"
        )
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection(
                app.Services.GetRequiredService<Store>().ConnectionString
            );
            c.Open();
            using var q = c.CreateCommand();
            q.Parameters.AddWithValue("$id", packet.Id);
            if (scenario != "unanchored selection")
            {
                q.CommandText =
                    scenario switch
                    {
                        "missing revision snapshot" => "DELETE FROM revisions",
                        "null documents" =>
                            "UPDATE revisions SET json=json_set(json,'$.documents',NULL)",
                        "missing original revision" =>
                            "UPDATE revisions SET json=json_remove(json,'$.revision')",
                        "null candidate entry" =>
                            "UPDATE revisions SET json=json_set(json,'$.identifierCandidates[0]',NULL)",
                        "malformed snapshot JSON" => "UPDATE revisions SET json='{'",
                        "malformed lookup JSON" => "UPDATE reference_results SET json='{'",
                        "unhashable archived workflow" =>
                            "UPDATE revisions SET json=json_set(json,'$.workflow.capabilities.quality',json($quality))",
                        _ => throw new ArgumentException(
                            "Unknown history fixture",
                            nameof(scenario)
                        ),
                    } + " WHERE packet_id=$id AND revision=$revision";
                if (archivedQuality is not null)
                    q.Parameters.AddWithValue("$quality", archivedQuality);
                q.Parameters.AddWithValue(
                    "$revision",
                    scenario == "missing original revision"
                        ? verified.Revision
                        : packet.Revision - 1
                );
            }
            else
            {
                // Restating the selected record with the legacy carry hash is not proof
                // of the lookup that offered both alternatives.
                var selectionHash = ReferencePolicies.Hash(
                    new
                    {
                        verified.PacketId,
                        verified.Revision,
                        verified.DocumentId,
                        businessReference = verified.Reference,
                        verified.Provenance,
                        verified.DatasetHash,
                        verified.Matches,
                        verified.WorkflowHash,
                    }
                );
                q.CommandText =
                    "UPDATE reference_results SET json=json_set(json,'$.resultHash',$hash) WHERE packet_id=$id AND revision=$revision AND document_id=$document";
                q.Parameters.AddWithValue("$revision", verified.Revision);
                q.Parameters.AddWithValue("$document", verified.DocumentId);
                q.Parameters.AddWithValue("$hash", selectionHash);
            }
            Assert.Equal(1, q.ExecuteNonQuery());
        }
        var checkedAgain = await Lookup();
        var preserved =
            scenario
            is "verify before approval"
                or "verify after approval"
                or "duplicate across multiple approvals"
                or "legacy manual carry";
        Assert.Equal(preserved ? "verified" : "ambiguous", checkedAgain.Status);
        if (!preserved)
            Assert.Equal(
                ["alternative", selected.RecordId],
                checkedAgain.Matches.Select(m => m.RecordId)
            );
        await AssertRelease(preserved);
    }

    private static async Task<ReferenceDataset> Dataset(HttpClient client, bool synthetic)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/references/datasets",
            new ReferenceDatasetRequest(
                "orders",
                "ARTIFICIAL isolated integration fixture",
                synthetic,
                [new("ORDER-9001", "record-9001", "ARTIFICIAL record; no actual customer data")]
            )
        );
        return await Body<ReferenceDataset>(response);
    }

    private static async Task<CatalogEntry> Workflow(
        HttpClient client,
        ReferencePolicy policy,
        bool publishVersion = true,
        bool requireShipment = false
    )
    {
        var catalog = await Read<WorkflowCatalogResponse>(client, "/api/workflows");
        var baseline = catalog.Entries.Single(entry =>
            entry.Kind == "workflow" && entry.Id == "general-logistics" && entry.Version == 1
        );
        var config = baseline.Workflow! with
        {
            Mode = "simulation",
            Model = "local-simulation-1",
            DefaultSplit = new("separate"),
            IdentifierKinds = requireShipment ? ["order", "shipment"] : ["order"],
            RequiredIdentifierKinds = requireShipment ? ["shipment"] : [],
            Capabilities = new(Reference: policy),
        };
        using var created = await client.PostAsJsonAsync(
            "/api/workflows/catalog",
            new CreateCatalogRequest(
                "workflow",
                "reference-" + Guid.NewGuid().ToString("N"),
                "ARTIFICIAL reference integration",
                "Isolated acceptance fixture",
                Workflow: config
            )
        );
        var draft = await Body<CatalogEntry>(created);
        if (!publishVersion)
            return draft;
        using var publish = await client.PostAsJsonAsync(
            $"/api/workflows/catalog/workflow/{draft.Id}/{draft.Version}/publish",
            new { draft.Revision }
        );
        return await Body<CatalogEntry>(publish);
    }

    private static async Task<PacketResponse> Upload(
        HttpClient client,
        ReferenceFactory app,
        CatalogEntry workflow,
        bool testRun = false,
        string pageText = "INVOICE\nOrder: ORDER-9001\nARTIFICIAL acceptance fixture"
    )
    {
        var path = Path.Combine(app.Root, Guid.NewGuid().ToString("N") + ".pdf");
        Pdfs.Synthetic(path, [pageText]);
        using var multipart = new MultipartFormDataContent();
        var file = new ByteArrayContent(await File.ReadAllBytesAsync(path));
        file.Headers.ContentType = new("application/pdf");
        multipart.Add(file, "files", "ARTIFICIAL-reference.pdf");
        multipart.Add(new StringContent(workflow.Id), "workflowId");
        multipart.Add(new StringContent(workflow.Version.ToString()), "workflowVersion");
        multipart.Add(new StringContent(testRun.ToString()), "testRun");
        if (testRun)
            multipart.Add(new StringContent(workflow.Revision.ToString()), "workflowRevision");
        using var response = await client.PostAsync("/api/packets", multipart);
        var packet = await Body<PacketResponse>(response);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (packet.Status is "queued" or "processing")
        {
            await Task.Delay(40, timeout.Token);
            packet = await Read<PacketResponse>(client, $"/api/packets/{packet.Id}");
        }
        Assert.Equal("review", packet.Status);
        return packet;
    }

    private static async Task<PacketResponse> Approve(HttpClient client, PacketResponse packet)
    {
        using var response = await client.PutAsJsonAsync(
            $"/api/packets/{packet.Id}/review",
            new ReviewRequest(packet.Revision, packet.Documents, true)
        );
        var approved = await Body<PacketResponse>(response);
        Assert.Equal("approved", approved.Status);
        return approved;
    }

    private static async Task<T> Read<T>(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        return await Body<T>(response);
    }

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<T>(text, Contract.Json)!;
    }

    private sealed class ReferenceFactory : WebApplicationFactory<Program>
    {
        public string Root { get; } =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "opencode",
                "reference-integration-" + Guid.NewGuid().ToString("N")
            );
        public string Output => Path.Combine(Root, "output");
        private readonly string? lookup;

        public ReferenceFactory(string? lookup = null)
        {
            this.lookup = lookup;
            Directory.CreateDirectory(Output);
        }

        public HttpClient Client()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = Path.Combine(Root, "data"),
                            ["paprika:Mode"] = "simulation",
                            ["paprika:Operations:Mode"] = "local",
                            ["Logging:LogLevel:Default"] = "Warning",
                            ["paprika:Connectors:out:Kind"] = "folderExport",
                            ["paprika:Connectors:out:Root"] = Output,
                            ["paprika:Connectors:lookup:Kind"] = lookup is null
                                ? null
                                : "httpLookup",
                            ["paprika:Connectors:lookup:Endpoint"] = lookup,
                        }
                    )
            );
            builder.ConfigureServices(services =>
            {
                foreach (
                    var descriptor in services
                        .Where(d =>
                            d.ServiceType == typeof(IHostedService)
                            && d.ImplementationType == typeof(ConnectorWorker)
                        )
                        .ToArray()
                )
                    services.Remove(descriptor);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
    }
}
