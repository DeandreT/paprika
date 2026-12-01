using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class LocalPaperworkTests
{
    internal const string WorkflowId = "english-local-paperwork";
    private const string DefinitionId = "paperwork-fields";

    [Fact]
    public async Task OrderOnlyInvoiceDoesNotClaimAShipmentEvenWhenTheLookupContainsItsOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var fixture = PaperworkFixture.Read<JsonElement>("order-only/source-labels.json");
        var labels = Assert.Single(fixture.GetProperty("documents").EnumerateArray());
        var original = Assert.Single(fixture.GetProperty("attachments").EnumerateArray());
        var name = original.GetProperty("path").GetString()!;
        var pageText = PaperworkFixture.Read<Dictionary<string, string[]>>("order-only/pages.json");
        Assert.Equal(JsonValueKind.Null, labels.GetProperty("businessReference").ValueKind);
        Assert.Equal(JsonValueKind.Null, labels.GetProperty("recordId").ValueKind);

        await using var app = new LocalPaperworkFactory();
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        await PublishWorkflow(client, ct);
        var source = Path.Combine(app.Root, name);
        Pdfs.Synthetic(source, pageText[name]);
        var bytes = await File.ReadAllBytesAsync(source, ct);
        Assert.Equal(original.GetProperty("sha256").GetString(), Sha(bytes));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(WorkflowId), "workflowId");
        form.Add(new StringContent("1"), "workflowVersion");
        form.Add(new ByteArrayContent(bytes), "files", name);
        var queued = await Read<PacketResponse>(
            await client.PostAsync("/api/packets", form, ct),
            ct
        );
        var path = $"/api/packets/{queued.Id}";
        var prediction = await Until(
            () => Get<PacketResponse>(client, path, ct),
            packet => packet.Status is not ("queued" or "processing"),
            ct
        );
        Assert.True(prediction.Status == "review", prediction.Error);
        var document = Assert.Single(prediction.Documents);
        Assert.Equal(labels.GetProperty("type").GetString(), document.Type);
        Assert.Empty(document.BusinessReference);
        var identifiers = labels.GetProperty("identifiers");
        Assert.Equal(
            identifiers.GetProperty("order").EnumerateArray().Select(item => item.GetString()),
            prediction
                .IdentifierCandidates.Where(candidate => candidate.Kind == "order")
                .Select(candidate => candidate.Value)
        );
        Assert.Empty(identifiers.GetProperty("shipment").EnumerateArray());
        Assert.DoesNotContain(prediction.IdentifierCandidates, candidate =>
            candidate.Kind == "shipment"
        );

        var lookup = await Get<ReferenceReview>(
            client,
            $"/api/references/packets/{prediction.Id}/review?revision={prediction.Revision}",
            ct
        );
        Assert.False(lookup.AllVerified);
        var unresolved = Assert.Single(lookup.Results);
        Assert.Equal(document.Id, unresolved.DocumentId);
        Assert.Equal("notFound", unresolved.Status);
        Assert.Empty(unresolved.Reference);
        Assert.Empty(unresolved.Matches);
        var run = CurrentRun(
            await Get<ExtractionHistoryResponse>(client, $"/api/extraction/{prediction.Id}", ct)
        );
        var fields = Assert.Single(run.Results).Fields;
        foreach (var expected in labels.GetProperty("fields").EnumerateObject())
        {
            var actual = Assert.Single(fields, field => field.Name == expected.Name);
            Assert.Equal(expected.Value.GetProperty("value").GetString(), actual.Value);
        }
        using (
            var approval = await client.PutAsJsonAsync(
                $"{path}/review",
                new ReviewRequest(prediction.Revision, prediction.Documents, true),
                ct
            )
        )
        {
            Assert.Equal(HttpStatusCode.BadRequest, approval.StatusCode);
            Assert.Contains("Add a Shipment ID", await approval.Content.ReadAsStringAsync(ct));
        }
        using var export = await client.GetAsync($"{path}/export", ct);
        Assert.Equal(HttpStatusCode.Conflict, export.StatusCode);
    }

    [Fact]
    public async Task MixedPaperworkIsReviewedVerifiedExportedAndRecoveredLocally()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var fixture = new PaperworkFixture();
        await using var app = new LocalPaperworkFactory();
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        var settings = await Get<ConfigResponse>(client, "/api/config", ct);
        Assert.Equal("simulation", settings.Mode);
        Assert.False(settings.OcrConfigured);
        Assert.False(settings.ClassifierConfigured);
        var definition = await PublishWorkflow(client, ct);

        using var originalFiles = fixture.Attachments(app.Root);
        var key = fixture.IntakeKey;
        using var upload = new HttpRequestMessage(HttpMethod.Post, "/api/packets")
        {
            Content = originalFiles,
        };
        upload.Headers.Add("Idempotency-Key", key);
        var queued = await Read<PacketResponse>(await client.SendAsync(upload, ct), ct);
        var path = $"/api/packets/{queued.Id}";
        var refPath = $"/api/references/packets/{queued.Id}";
        var extractionPath = $"/api/extraction/{queued.Id}";
        var initial = await Until(
            () => Get<PacketResponse>(client, path, ct),
            packet => packet.Status is not ("queued" or "processing"),
            ct
        );
        Assert.True(initial.Status == "review", initial.Error);
        Assert.Equal(1, initial.Revision);
        Assert.Equal(7, initial.Pages.Count);
        Assert.Equal(7, initial.Documents.Count);
        Assert.Equal("unknown", initial.Documents[^1].Type);
        Assert.Empty(initial.Pages[^1].Text);
        Assert.Contains(initial.IdentifierCandidates, candidate =>
            candidate.Kind == "order" && candidate.Value == "000099"
        );
        Assert.DoesNotContain(initial.IdentifierCandidates, candidate =>
            candidate.Kind == "shipment" && candidate.Value == "000099"
        );
        var initialApi = await Get<JsonElement>(client, path, ct);
        var originalPrediction = CaptureStage(app, initial.Id, 1, original: true);
        var initialRun = CurrentRun(
            await Get<ExtractionHistoryResponse>(client, extractionPath, ct)
        );
        Assert.Equal(1, initialRun.PacketRevision);
        Assert.Equal(initial.WorkflowSha256, initialRun.WorkflowSha256);
        var firstChecks = await Get<ReferenceReview>(client, $"{refPath}/review?revision=1", ct);
        Assert.All(firstChecks.Results, row =>
            Assert.DoesNotContain(row.Matches, match => match.Reference == "000099")
        );
        Assert.False(firstChecks.AllVerified);
        var invoiceCheck = Assert.Single(firstChecks.Results, row =>
            row.DocumentId == initial.Documents[1].Id
        );
        Assert.Equal("candidate", invoiceCheck.Status);
        Assert.Equal("shipment-31", Assert.Single(invoiceCheck.Matches).RecordId);
        var receiptCheck = Assert.Single(firstChecks.Results, row =>
            row.DocumentId == initial.Documents[^1].Id
        );
        Assert.Equal("notFound", receiptCheck.Status);
        Assert.Empty(receiptCheck.Reference);
        Assert.Empty(receiptCheck.Matches);

        // Use the independently labeled occurrences and printed values to simulate reviewer edits.
        var sources = await fixture.CheckOriginals(client, path, initialApi, ct);
        fixture.CheckPrediction(originalPrediction.PacketJson, sources);
        var documents = fixture.Reassemble(initial, sources);
        var draft = await Save(client, path, initial, documents, approve: false, ct);
        Assert.Equal("review", draft.Status);
        Assert.Equal(2, draft.Revision);
        Assert.Equal(6, draft.Documents.Count);
        Assert.Equal("receipt", draft.Documents[^1].Type);
        var currentRun = CurrentRun(
            await Get<ExtractionHistoryResponse>(client, extractionPath, ct)
        );
        var receipt = draft.Documents[^1];
        var receiptFields = Assert.Single(currentRun.Results, result =>
            result.DocumentId == receipt.Id
        );
        Assert.Equal(
            "missing",
            receiptFields.Fields.Single(f => f.Name == "document_number").Status
        );
        var correction = await Post<ExtractionCorrectionResponse>(
            client,
            $"{extractionPath}/corrections",
            new ExtractionCorrection(
                draft.Revision,
                currentRun.Id,
                receipt.Id,
                "document_number",
                "R-1006",
                "Read the document number from the original raster receipt.",
                []
            ),
            ct
        );
        Assert.Equal(draft.Revision + 1, correction.Packet.Revision);
        var approved = await Save(
            client,
            path,
            correction.Packet,
            correction.Packet.Documents,
            approve: true,
            ct
        );
        Assert.Equal("approved", approved.Status);

        var lookup = await Post<ReferenceResult[]>(
            client,
            $"{refPath}/lookup",
            new ReferenceLookupRequest(approved.Id, approved.Revision),
            ct
        );
        var ambiguous = Assert.Single(lookup, row => row.DocumentId == approved.Documents[0].Id);
        Assert.Equal("ambiguous", ambiguous.Status);
        Assert.Equal(
            ["shipment-23-east", "shipment-23-west"],
            ambiguous.Matches.Select(match => match.RecordId).Order(StringComparer.Ordinal)
        );
        var blocked = await Get<ReferenceReview>(
            client,
            $"{refPath}/review?revision={approved.Revision}",
            ct
        );
        Assert.False(blocked.CanRelease);
        Assert.Equal("references", blocked.ReleaseBlocker);
        using (var response = await client.GetAsync($"{path}/export", ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains(
                "Verify required business references",
                await response.Content.ReadAsStringAsync(ct),
                StringComparison.OrdinalIgnoreCase
            );
        }
        using (
            var response = await client.GetAsync(
                $"{path}/documents/{approved.Documents[0].Id}/download",
                ct
            )
        )
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        for (var i = 0; i < documents.Count; i++)
        {
            var expected = fixture.Labels.Documents[i];
            var row = Assert.Single(lookup, result => result.DocumentId == documents[i].Id);
            var selected = Assert.Single(row.Matches, match => match.RecordId == expected.RecordId);
            if (expected.RecordLabel is { } label)
                Assert.Equal(label, selected.Label);
            var verified = await Post<ReferenceResult>(
                client,
                $"{refPath}/verify",
                new ReferenceVerifyRequest(
                    approved.Id,
                    approved.Revision,
                    row.DocumentId,
                    row.ResultHash,
                    selected.RecordId
                ),
                ct
            );
            Assert.Equal("verified", verified.Status);
            Assert.True(verified.Synthetic);
            Assert.Equal(selected.RecordId, Assert.Single(verified.Matches).RecordId);
        }
        var release = await Get<ReferenceReview>(
            client,
            $"{refPath}/review?revision={approved.Revision}",
            ct
        );
        Assert.True(release.CanRelease);
        Assert.True(release.AllVerified);
        var approvedZip = await Download(client, $"{path}/export", ct);
        fixture.CheckExport(approvedZip, approved, definition, sources);
        var firstPdf = await Download(
            client,
            $"{path}/documents/{approved.Documents[0].Id}/download",
            ct
        );
        using (var zip = new ZipArchive(new MemoryStream(approvedZip)))
            Assert.Equal(PaperworkFixture.Entry(zip, "001-bol.pdf"), firstPdf);

        var connectorPath = $"/api/connectors/local-out/packets/{approved.Id}/deliveries";
        using (
            var response = await client.PostAsJsonAsync(
                connectorPath,
                new ConnectorDeliveryRequest(approved.Id, approved.Revision),
                ct
            )
        )
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(
                "Synthetic reference evidence cannot authorize actual connector delivery.",
                (await response.Content.ReadFromJsonAsync<ApiError>(ct))!.Error
            );
        }
        Assert.Empty(
            await Get<ConnectorDelivery[]>(
                client,
                $"/api/connectors/deliveries?packetId={approved.Id}",
                ct
            )
        );
        Assert.Empty(Directory.EnumerateFileSystemEntries(app.Output));

        var simulation = await CheckSimulatorRetry(client, app, path, approved, approvedZip, ct);
        fixture.CheckExport(simulation.Bytes, approved, definition, sources, simulation: true);
        var frozenAgain = CaptureStage(app, initial.Id, 1, original: true);
        Assert.Equal(originalPrediction.Sha256, frozenAgain.Sha256);
        Assert.Equal(originalPrediction.ReferenceJson, frozenAgain.ReferenceJson);
        var history = await Get<JsonElement>(client, extractionPath, ct);
        // The history stream also includes carry-forward/reuse links.
        var edit = Assert.Single(history.GetProperty("corrections").EnumerateArray(), entry =>
            entry.TryGetProperty("correction", out _)
        );
        Assert.Equal(currentRun.Id, edit.GetProperty("previousRunId").GetString());
        Assert.Equal(correction.Run.Id, edit.GetProperty("resultId").GetString());
        var savedEdit = edit.GetProperty("correction");
        Assert.Equal(draft.Revision, savedEdit.GetProperty("revision").GetInt32());
        Assert.Equal(receipt.Id, savedEdit.GetProperty("documentId").GetString());
        Assert.Equal("document_number", savedEdit.GetProperty("field").GetString());

        if (
            Environment.GetEnvironmentVariable("PAPRIKA_LOCAL_PAPERWORK_EVIDENCE") is
            { Length: > 0 } output
        )
        {
            Assert.False(
                Directory.Exists(output),
                "Choose a new directory for qualification evidence."
            );
            Directory.CreateDirectory(output);
            WriteJson("prediction.json", initialApi);
            WriteJson("run.json", initialRun);
            WriteJson("history.json", history);
            WriteJson("review.json", await Get<JsonElement>(client, path, ct));
            WriteJson("reference-review.json", release);
            WriteJson(
                "comparison-stages.json",
                new
                {
                    intake = new
                    {
                        workflowId = WorkflowId,
                        workflowVersion = 1,
                        key,
                        packetId = initial.Id,
                        workflowSha256 = initial.WorkflowSha256,
                    },
                    prediction = originalPrediction,
                    review = CaptureStage(app, approved.Id, approved.Revision, original: false),
                }
            );
            WriteJson("delivery-retry.json", simulation.Evidence);
            File.WriteAllBytes(Path.Combine(output, "approved.zip"), approvedZip);
            File.WriteAllBytes(Path.Combine(output, "simulation.zip"), simulation.Bytes);

            void WriteJson<T>(string name, T value) =>
                File.WriteAllBytes(
                    Path.Combine(output, name),
                    JsonSerializer.SerializeToUtf8Bytes(value, Contract.Json)
                );
        }
    }

    private static async Task<ExtractionDefinitionResponse> PublishWorkflow(
        HttpClient client,
        CancellationToken ct
    )
    {
        var dataset = await Post<ReferenceDataset>(
            client,
            "/api/references/datasets",
            new ReferenceDatasetRequest(
                "paperwork-shipments",
                "Invented training shipments",
                true,
                [
                    new("000023", "shipment-23-east", "EAST GATE"),
                    new("000023", "shipment-23-west", "WEST GATE"),
                    new("000031", "shipment-31", "Invoice shipment"),
                    new("000047", "shipment-47", "Rate and receipt shipment"),
                    new("000099", "order-decoy", "Wrong kind: this value is printed only as Order"),
                ]
            ),
            ct
        );
        var definition = await Post<ExtractionDefinitionResponse>(
            client,
            "/api/extraction/definitions",
            new ExtractionDefinition(
                DefinitionId,
                1,
                [new("document_number", Label: "Document number"), new("dock", Label: "Dock")],
                []
            ),
            ct
        );
        var rate = await Publish(
            client,
            new(
                "type",
                "rate_confirmation",
                "Rate confirmation",
                "",
                DocumentType: new(["rate confirmation"], "", new())
            ),
            ct
        );
        var release = await Publish(
            client,
            new(
                "release",
                "local-paperwork",
                "Local paperwork",
                "",
                Release: new([
                    new("bol", 1),
                    new("invoice", 1),
                    new(rate.Id, rate.Version),
                    new("pod", 1),
                    new("receipt", 1),
                    new("unknown", 1),
                ])
            ),
            ct
        );
        await Publish(
            client,
            new(
                "workflow",
                WorkflowId,
                "English local paperwork",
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
                        Extraction: new(DefinitionId, 1, definition.Sha256)
                    )
                )
            ),
            ct
        );
        return definition;
    }

    private static async Task<CatalogEntry> Publish(
        HttpClient client,
        CreateCatalogRequest entry,
        CancellationToken ct
    )
    {
        var draft = await Post<CatalogEntry>(client, "/api/workflows/catalog", entry, ct);
        return await Post<CatalogEntry>(
            client,
            $"/api/workflows/catalog/{draft.Kind}/{draft.Id}/{draft.Version}/publish",
            new { draft.Revision },
            ct
        );
    }

    private static async Task<SimulatorReplay> CheckSimulatorRetry(
        HttpClient client,
        LocalPaperworkFactory app,
        string path,
        PacketResponse packet,
        byte[] approved,
        CancellationToken ct
    )
    {
        // Let the real worker publish the ZIP, but reject its status commit. The worker
        // records the failure; retry must reconcile the original file without re-exporting.
        app.Sql(
            """
            CREATE TRIGGER reject_simulator_completion BEFORE UPDATE ON deliveries
            WHEN json_extract(NEW.response,'$.status') = 'delivered'
            BEGIN SELECT RAISE(ABORT, 'fixture: interrupt completion after artifact publication'); END;
            """
        );
        var queued = await Post<DeliveryResponse>(
            client,
            $"{path}/deliveries",
            new QueueDeliveryRequest(packet.Revision),
            ct
        );
        var ledger = app.Services.GetRequiredService<DeliveryStore>();
        var artifact = ledger.ArtifactPath(queued);
        DeliveryResponse failed;
        byte[] beforeRetry;
        try
        {
            failed = await Until(
                async () =>
                    Assert.Single(await Get<DeliveryResponse[]>(client, $"{path}/deliveries", ct)),
                row => row.Status == "failed",
                ct
            );
            Assert.Equal(queued.Id, failed.Id);
            Assert.Equal(packet.Revision, failed.Revision);
            Assert.True(failed.Attempts > queued.Attempts);
            beforeRetry = await File.ReadAllBytesAsync(artifact, ct);
            using var response = await client.GetAsync($"/api/deliveries/{queued.Id}/artifact", ct);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
        finally
        {
            app.Sql("DROP TRIGGER reject_simulator_completion;");
        }
        var retry = await Post<DeliveryResponse>(
            client,
            $"/api/deliveries/{queued.Id}/retry",
            new { },
            ct
        );
        Assert.Equal(queued.Id, retry.Id);
        Assert.Equal(packet.Revision, retry.Revision);
        Assert.Equal(failed.Attempts, retry.Attempts);
        var delivered = await Until(
            async () =>
                Assert.Single(await Get<DeliveryResponse[]>(client, $"{path}/deliveries", ct)),
            row => row.Status == "delivered",
            ct
        );
        Assert.Equal(queued.Id, delivered.Id);
        Assert.Equal(packet.Revision, delivered.Revision);
        Assert.Equal(failed.Attempts + 1, delivered.Attempts);
        var beforeRetrySha = Sha(beforeRetry);
        Assert.Equal(beforeRetrySha, delivered.Sha256);
        var replayed = await Download(client, delivered.ArtifactUrl!, ct);
        Assert.Equal(beforeRetry, replayed);
        using var deliveryZip = new ZipArchive(new MemoryStream(replayed));
        using var approvedZip = new ZipArchive(new MemoryStream(approved));
        Assert.Equal(approvedZip.Entries.Count + 1, deliveryZip.Entries.Count);
        foreach (var name in new[] { "manifest.json", "fields.json", "platform.json" })
            Assert.Equal(
                PaperworkFixture.Entry(approvedZip, name),
                PaperworkFixture.Entry(deliveryZip, name)
            );
        var receipt = JsonSerializer.Deserialize<JsonElement>(
            PaperworkFixture.Entry(deliveryZip, "delivery-receipt.json")
        );
        Assert.Equal("simulation", receipt.GetProperty("transport").GetString());
        Assert.False(receipt.GetProperty("externalSystemContacted").GetBoolean());
        Assert.Equal(delivered.Id, receipt.GetProperty("deliveryId").GetString());
        return new(
            replayed,
            new(
                delivered.Id,
                delivered.Revision,
                failed.Attempts,
                delivered.Attempts,
                beforeRetrySha
            )
        );
    }

    private static Capture CaptureStage(
        LocalPaperworkFactory app,
        string packetId,
        int revision,
        bool original
    )
    {
        using var db = app.OpenDatabase(SqliteOpenMode.ReadOnly);
        using var tx = db.BeginTransaction(deferred: true);
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.Parameters.AddWithValue("$packet", packetId);
        query.Parameters.AddWithValue("$revision", revision);
        query.CommandText = original
            ? "SELECT json FROM artifacts WHERE packet_id=$packet AND name GLOB 'predicted-*'"
            : "SELECT json FROM packets WHERE id=$packet AND json_extract(json,'$.revision')=$revision";
        using var packetRows = query.ExecuteReader();
        Assert.True(packetRows.Read());
        var packet = packetRows.GetString(0);
        Assert.False(packetRows.Read());
        packetRows.Close();
        query.CommandText = """
            SELECT json FROM reference_results WHERE packet_id=$packet AND revision=$revision ORDER BY document_id
            """;
        using var rows = query.ExecuteReader();
        var references = new List<string>();
        while (rows.Read())
            references.Add(rows.GetString(0));
        return new(Sha(System.Text.Encoding.UTF8.GetBytes(packet)), packet, references);
    }

    private static ExtractionRun CurrentRun(ExtractionHistoryResponse history) =>
        Assert.Single(history.Runs, run => run.Id == history.CurrentConfiguredRunId);

    private static async Task<PacketResponse> Save(
        HttpClient client,
        string path,
        PacketResponse packet,
        List<Document> documents,
        bool approve,
        CancellationToken ct
    ) =>
        await Read<PacketResponse>(
            await client.PutAsJsonAsync(
                $"{path}/review",
                new ReviewRequest(packet.Revision, documents, approve),
                ct
            ),
            ct
        );

    private static async Task<T> Until<T>(
        Func<Task<T>> read,
        Func<T, bool> done,
        CancellationToken ct
    )
    {
        while (true)
        {
            var value = await read();
            if (done(value))
                return value;
            await Task.Delay(100, ct);
        }
    }

    internal static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task<T> Get<T>(HttpClient client, string path, CancellationToken ct) =>
        await Read<T>(await client.GetAsync(path, ct), ct);

    private static async Task<T> Post<T>(
        HttpClient client,
        string path,
        object body,
        CancellationToken ct
    ) => await Read<T>(await client.PostAsJsonAsync(path, body, Contract.Json, ct), ct);

    private static async Task<T> Read<T>(HttpResponseMessage response, CancellationToken ct)
    {
        using (response)
        {
            var raw = await response.Content.ReadAsByteArrayAsync(ct);
            Assert.True(
                response.IsSuccessStatusCode,
                $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {System.Text.Encoding.UTF8.GetString(raw)}"
            );
            return JsonSerializer.Deserialize<T>(raw, Contract.Json)!;
        }
    }

    internal static async Task<byte[]> Download(
        HttpClient client,
        string path,
        CancellationToken ct
    )
    {
        using var response = await client.GetAsync(path, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private sealed record Capture(string Sha256, string PacketJson, List<string> ReferenceJson);

    private sealed record SimulatorReplay(byte[] Bytes, RetryEvidence Evidence);

    private sealed record RetryEvidence(
        string DeliveryId,
        int Revision,
        int AttemptsBeforeRetry,
        int AttemptsAfterRetry,
        string Sha256
    );

    private sealed class LocalPaperworkFactory : WebApplicationFactory<Program>
    {
        public string Root { get; } =
            Path.Combine(Path.GetTempPath(), "paprika-paperwork-" + Guid.NewGuid().ToString("N"));
        public string Output => Path.Combine(Root, "out");
        private string Data => Path.Combine(Root, "data");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(Output);
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration(
                (_, config) =>
                {
                    config.Sources.Clear();
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = Data,
                            ["paprika:Storage:Provider"] = "filesystem",
                            ["paprika:Mode"] = "simulation",
                            ["paprika:Operations:Mode"] = "local",
                            ["paprika:Connectors:local-out:Kind"] = "folderExport",
                            ["paprika:Connectors:local-out:Root"] = Output,
                            ["Logging:LogLevel:Default"] = "Warning",
                        }
                    );
                }
            );
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new NoProviderNetwork());
            });
        }

        public void Sql(string statement)
        {
            using var db = OpenDatabase(SqliteOpenMode.ReadWrite);
            using var command = db.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }

        public SqliteConnection OpenDatabase(SqliteOpenMode mode)
        {
            var db = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(Data, "jobs.sqlite"),
                    Mode = mode,
                }.ToString()
            );
            db.Open();
            return db;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
    }

    private sealed class NoProviderNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException($"Unexpected provider request: {name}.");
    }
}
