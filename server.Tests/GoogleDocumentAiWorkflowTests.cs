using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using static paprika.Tests.GoogleDocumentAiContractTests;

namespace paprika.Tests;

public sealed class GoogleDocumentAiWorkflowTests
{
    private const string Provider = GoogleDocumentAiProfile.Id;
    private const string AzureOrigin = "https://fixture-read.example.test";

    [Fact]
    public async Task ClassifierAcceptsASelectedImageAndHistoricalReviewSurvivesPinRemoval()
    {
        await using var app = new App(longImagePath: true);
        using var client = app.Api();
        var catalog = await Catalog(client);
        var provider = Assert.Single(catalog.ClassifierProviders, info => info.Id == Provider);
        Assert.True(provider.Configured);
        Assert.True(string.IsNullOrEmpty(provider.Model));
        Assert.NotNull(provider.Models);
        Assert.Equal([ClassifierBinding, SplitterBinding], provider.Models);
        Assert.Contains("Custom Classifier (001a, us)", provider.ModelLabels!.Values);
        Assert.Contains("Custom Splitter (002b, eu)", provider.ModelLabels.Values);
        Assert.DoesNotContain(catalog.PageReaders, reader => reader.Id == Provider);
        Assert.Contains(catalog.ClassifierProviders, info => info.Id == "gemini");
        using (
            var unspecified = await client.PostAsJsonAsync(
                "/api/workflows/catalog",
                Workflow("no-processor", Provider, null)
            )
        )
            Assert.Equal(HttpStatusCode.BadRequest, unspecified.StatusCode);
        Assert.Equal(0, app.Auth.Calls);

        await Publish(client, Workflow("connected-classifier", Provider, ClassifierBinding));
        var scan = Image();
        var accepted = await Upload(client, "connected-classifier", ("fixture-receipt.png", scan));
        var review = await Finish(client, accepted.Id);
        Assert.Equal("review", review.Status);
        Assert.Equal(ClassifierBinding, review.Workflow!.Model);
        Assert.Equal("receipt", Assert.Single(review.Documents).Type);
        Assert.Equal(Assert.Single(review.Pages).Id, Assert.Single(review.Documents[0].PageIds));
        Assert.Equal(1, app.Auth.Calls);
        var call = Assert.Single(app.Transport.GoogleCalls);
        Assert.Equal(
            $"https://us-documentai.googleapis.com/v1/{ClassifierResource}:process",
            call.Uri
        );
        Assert.Equal("image/png", call.MimeType);
        Assert.Equal(scan, call.Content);
        var store = app.Services.GetRequiredService<Store>();
        var packet = store.Get(accepted.Id)!;
        var path = store.SourcePath(packet, Assert.Single(packet.Sources));
        Assert.True(path.Length > 260);
        Assert.Equal(scan, File.ReadAllBytes(path));

        using var approved = await client.PutAsJsonAsync(
            $"/api/packets/{review.Id}/review",
            new ReviewRequest(review.Revision, review.Documents.ToList(), true)
        );
        Assert.Equal("approved", (await Read<PacketResponse>(approved)).Status);
        app.Services.GetRequiredService<IConfiguration>()[ClassifierSetting] = null;
        var historical = Assert.Single((await Catalog(client)).Entries, entry =>
            entry.Id == "connected-classifier"
        );
        Assert.True(historical.ClassifierBindingUnavailable);
        Assert.Equal(ClassifierBinding, historical.Workflow!.Model);
        using var blocked = await SendUpload(
            client,
            "connected-classifier",
            ("fixture-receipt.png", scan)
        );
        Assert.False(blocked.IsSuccessStatusCode);
        Assert.Equal("approved", (await Finish(client, accepted.Id)).Status);
        Assert.Equal(1, app.Auth.Calls);
        Assert.Single(app.Transport.GoogleCalls);
    }

    [Fact]
    public async Task SplitterRetriesAnIncompleteSourceAndPreservesPageOrderAndArchiveOccurrences()
    {
        await using var app = new App();
        using var client = app.Api();
        var store = app.Services.GetRequiredService<Store>();
        string[]? pageCheckpoint = null;
        app.Transport.Respond = requestNumber =>
        {
            if (requestNumber == 2)
            {
                var checkpoint = Assert.Single(store.All());
                pageCheckpoint = checkpoint.Pages.Select(p => p.Id).ToArray();
                Assert.Equal(6, pageCheckpoint.Length);
                Assert.Equal(2, checkpoint.Sources.Count);
                Assert.NotNull(checkpoint.Sources[0].GoogleDocumentAiGroups);
                Assert.Null(checkpoint.Sources[1].GoogleDocumentAiGroups);
                return new(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(PrivateMarker),
                };
            }
            if (requestNumber == 3)
                return new(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent(PrivateMarker),
                };
            return new(HttpStatusCode.OK) { Content = new StringContent(Transport.SplitResult) };
        };
        await Publish(client, Workflow("connected-splitter", Provider, SplitterBinding));
        var mixed = app.Pdf("BILL OF LADING", "BILL OF LADING CONTINUED", "PROOF OF DELIVERY");
        var archive = Zip(("first/shipment.pdf", mixed), ("second/shipment.pdf", mixed));
        var accepted = await Upload(client, "connected-splitter", ("packet.zip", archive));
        var review = await Finish(client, accepted.Id);
        Assert.Equal("review", review.Status);
        Assert.Null(app.Transport.Failure);
        Assert.Equal(SplitterBinding, review.Workflow!.Model);
        Assert.Equal(pageCheckpoint, review.Pages.Select(p => p.Id).ToArray());
        Assert.Equal(["bol", "pod", "bol", "pod"], review.Documents.Select(d => d.Type).ToArray());
        Assert.Equal([2, 1, 2, 1], review.Documents.Select(d => d.PageIds.Count).ToArray());
        Assert.Equal(review.Pages.Select(p => p.Id), review.Documents.SelectMany(d => d.PageIds));
        Assert.Equal(
            [1, 1, 1, 2, 2, 2],
            review.Pages.Select(p => p.Origin!.Source.ArchiveMember!.Occurrence).ToArray()
        );
        Assert.Equal(
            new int?[] { 1, 2, 3, 1, 2, 3 },
            review.Pages.Select(p => p.Origin!.OriginalPageNumber).ToArray()
        );
        Assert.Equal(2, review.ReviewSources.Select(s => s.Id).Distinct().Count());
        Assert.Equal(
            archive,
            await client.GetByteArrayAsync(Assert.Single(review.Attachments).DownloadUrl)
        );
        Assert.Equal(2, app.Transport.ReadSubmissions);
        Assert.Equal(4, app.Auth.Calls);
        Assert.Equal(4, app.Transport.GoogleCalls.Count);
        Assert.All(app.Transport.GoogleCalls, call =>
        {
            Assert.Equal(
                $"https://eu-documentai.googleapis.com/v1/{SplitterResource}:process",
                call.Uri
            );
            Assert.Equal("application/pdf", call.MimeType);
            Assert.Equal(mixed, call.Content);
        });
    }

    [Fact]
    public async Task DeliberateSplitRulePreservesGoogleEvidenceAndRequiresBoundaryReview()
    {
        await using var app = new App();
        using var client = app.Api();
        app.Transport.Respond = _ =>
            new(HttpStatusCode.OK) { Content = new StringContent(Transport.SplitResult) };
        var workflow = Workflow("separate-pages", Provider, SplitterBinding);
        await Publish(
            client,
            workflow with
            {
                Workflow = workflow.Workflow! with { DefaultSplit = new("separate") },
            }
        );
        var accepted = await Upload(
            client,
            "separate-pages",
            (
                "mixed.pdf",
                app.Pdf("BILL OF LADING", "BILL OF LADING CONTINUED", "PROOF OF DELIVERY")
            )
        );
        var review = await Finish(client, accepted.Id);
        Assert.Equal("review", review.Status);
        Assert.Equal(3, review.Documents.Count);
        Assert.All(review.Documents, document =>
            Assert.Contains(document.ReviewReasons, reason =>
                reason.Contains("workflow split rule differs", StringComparison.OrdinalIgnoreCase)
            )
        );
        var retained = Assert.Single(
            app.Services.GetRequiredService<Store>().Get(accepted.Id)!.Sources
        );
        Assert.Equal(
            [(1, 2, "bol"), (3, 3, "pod")],
            retained
                .GoogleDocumentAiGroups!.Select(g => (g.FirstPage, g.LastPage, g.Type))
                .ToArray()
        );
        Assert.Single(app.Transport.GoogleCalls);
    }

    [Fact]
    public async Task UnconfiguredGoogleCannotBeSelectedAndSimulationMakesNoGoogleCalls()
    {
        await using var app = new App(false);
        using var client = app.Api();
        using (
            var unavailable = await client.PostAsJsonAsync(
                "/api/workflows/catalog",
                Workflow("unavailable", Provider, SplitterBinding)
            )
        )
            Assert.Equal(HttpStatusCode.BadRequest, unavailable.StatusCode);
        await Publish(client, Workflow("offline", "default", Simulation.Model, "simulation"));
        var accepted = await Upload(client, "offline", ("offline.pdf", app.Pdf("BILL OF LADING")));
        Assert.Equal("review", (await Finish(client, accepted.Id)).Status);
        Assert.Equal(0, app.Auth.Calls);
        Assert.Empty(app.Transport.GoogleCalls);
        Assert.Equal(0, app.Transport.ReadSubmissions);
    }

    private static CreateCatalogRequest Workflow(
        string id,
        string profile,
        string? model,
        string mode = "live"
    ) =>
        new(
            "workflow",
            id,
            "Fictional paperwork workflow",
            "",
            Workflow: new(
                new("logistics", 1),
                mode,
                profile,
                model,
                "",
                new("classifier"),
                ["shipment"],
                [],
                PageReader: mode == "live" ? "azure" : null
            )
        );

    private static async Task Publish(HttpClient client, CreateCatalogRequest workflow)
    {
        using var created = await client.PostAsJsonAsync("/api/workflows/catalog", workflow);
        var draft = await Read<CatalogEntry>(created);
        using var published = await client.PostAsJsonAsync(
            $"/api/workflows/catalog/workflow/{draft.Id}/1/publish",
            new CatalogRevisionRequest(draft.Revision)
        );
        Assert.Equal("published", (await Read<CatalogEntry>(published)).Status);
    }

    private static async Task<WorkflowCatalogResponse> Catalog(HttpClient client)
    {
        using var response = await client.GetAsync("/api/workflows");
        return await Read<WorkflowCatalogResponse>(response);
    }

    private static async Task<HttpResponseMessage> SendUpload(
        HttpClient client,
        string workflow,
        params (string Name, byte[] Content)[] files
    )
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(workflow), "workflowId");
        form.Add(new StringContent("1"), "workflowVersion");
        foreach (var (name, content) in files)
            form.Add(new ByteArrayContent(content), "files", name);
        return await client.PostAsync("/api/packets", form);
    }

    private static async Task<PacketResponse> Upload(
        HttpClient client,
        string workflow,
        params (string Name, byte[] Content)[] files
    )
    {
        using var response = await SendUpload(client, workflow, files);
        return await Read<PacketResponse>(response);
    }

    private static async Task<PacketResponse> Finish(HttpClient client, string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            using var response = await client.GetAsync($"/api/packets/{id}", deadline.Token);
            var packet = await Read<PacketResponse>(response);
            if (packet.Status is "review" or "approved" or "failed")
                return packet;
            await Task.Delay(100, deadline.Token);
        }
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Token, body);
        Assert.DoesNotContain(PrivateMarker, body);
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, Contract.Json)!;
    }

    private static byte[] Image()
    {
        using var resource =
            typeof(GoogleDocumentAiWorkflowTests).Assembly.GetManifestResourceStream(
                "local-paperwork/receipt.png"
            )!;
        using var copy = new MemoryStream();
        resource.CopyTo(copy);
        return copy.ToArray();
    }

    private static byte[] Zip(params (string Name, byte[] Content)[] sources)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in sources)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(content);
            }
        }
        return buffer.ToArray();
    }

    private sealed class App(bool configured = true, bool longImagePath = false)
        : WebApplicationFactory<Program>
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "opencode",
            "paprika-document-ai-workflow-" + Guid.NewGuid().ToString("N")
        );

        private string DataDirectory
        {
            get
            {
                var directory = root;
                // Two 32-character IDs, separators and .png add 70 characters to the data root.
                // Extend only the image fixture and keep the database below the legacy limit.
                while (longImagePath && directory.Length + 70 <= 260)
                    directory = Path.Combine(directory, "image-source");
                return directory;
            }
        }

        public FakeTokens Auth { get; } = new();
        public Transport Transport { get; } = new();

        public HttpClient Api()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            return client;
        }

        public byte[] Pdf(params string[] pages)
        {
            var path = Path.Combine(root, "fixture-" + Guid.NewGuid().ToString("N") + ".pdf");
            Pdfs.Synthetic(path, pages);
            return File.ReadAllBytes(path);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = DataDirectory,
                            ["paprika:Mode"] = "simulation",
                            ["paprika:AzureEndpoint"] = AzureOrigin,
                            ["paprika:AzureKey"] = "fake-azure-key",
                            [ClassifierSetting] = configured ? ClassifierResource : "",
                            [SplitterSetting] = configured ? SplitterResource : "",
                        }
                    )
            );
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGoogleDocumentAiTokenSource>();
                services.AddSingleton<IGoogleDocumentAiTokenSource>(Auth);
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(Transport);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (Directory.Exists(root))
            {
                using var connection = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = Path.Combine(DataDirectory, "jobs.sqlite"),
                    }.ToString()
                );
                SqliteConnection.ClearPool(connection);
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        internal const string SplitResult = """
            {"document":{"pages":[{"pageNumber":1},{"pageNumber":2},{"pageNumber":3}],"entities":[
              {"type":"pod","confidence":0.95,"pageAnchor":{"pageRefs":[{"page":"2"}]}},
              {"type":"bol","confidence":0.98,"pageAnchor":{"pageRefs":[{},{"page":"1"}]}}
            ]}}
            """;
        private const string ClassifierResult = """
            {"document":{"pages":[{"pageNumber":1}],"entities":[{"type":"receipt","confidence":0.96}]}}
            """;
        private readonly ConcurrentDictionary<string, string> azureResults = new();
        private int google;
        private int reads;
        public int ReadSubmissions => Volatile.Read(ref reads);
        public ConcurrentQueue<(string Uri, string MimeType, byte[] Content)> GoogleCalls { get; } =
            new();
        public Func<int, HttpResponseMessage> Respond { get; set; } =
            _ => new(HttpStatusCode.OK) { Content = new StringContent(ClassifierResult) };
        public Exception? Failure { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            try
            {
                var url = request.RequestUri!;
                if (url.GetLeftPart(UriPartial.Authority) == AzureOrigin)
                {
                    if (request.Method == HttpMethod.Get)
                        return new(HttpStatusCode.OK)
                        {
                            Content = new StringContent(azureResults[url.AbsolutePath]),
                        };
                    Assert.Equal(HttpMethod.Post, request.Method);
                    var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                    string[] texts = ["WAREHOUSE RECEIPT\nSHIPMENT 000047"];
                    if (bytes.AsSpan().StartsWith("%PDF-"u8))
                    {
                        using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
                        texts = pdf.GetPages().Select(page => page.Text).ToArray();
                    }
                    var result = JsonSerializer.Serialize(
                        new
                        {
                            status = "succeeded",
                            analyzeResult = new
                            {
                                pages = texts.Select(
                                    (text, index) =>
                                        new
                                        {
                                            pageNumber = index + 1,
                                            lines = new[] { new { content = text } },
                                        }
                                ),
                            },
                        }
                    );
                    var path = $"/operations/{Interlocked.Increment(ref reads)}";
                    azureResults[path] = result;
                    var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                    accepted.Headers.Add("Operation-Location", AzureOrigin + path);
                    return accepted;
                }

                Assert.EndsWith("-documentai.googleapis.com", url.Host);
                Assert.Equal(HttpMethod.Post, request.Method);
                AssertAuthorization(request);
                using var json = JsonDocument.Parse(
                    await request.Content!.ReadAsByteArrayAsync(ct)
                );
                var raw = json.RootElement.GetProperty("rawDocument");
                GoogleCalls.Enqueue(
                    (
                        url.AbsoluteUri,
                        raw.GetProperty("mimeType").GetString()!,
                        raw.GetProperty("content").GetBytesFromBase64()
                    )
                );
                return Respond(Interlocked.Increment(ref google));
            }
            catch (Exception ex)
            {
                Failure = ex;
                throw;
            }
        }
    }
}
