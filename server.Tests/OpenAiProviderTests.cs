using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SkiaSharp;
using Xunit;

namespace paprika.Tests;

public sealed class OpenAiProviderTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "paprika-openai-" + Guid.NewGuid().ToString("N")
    );

    private IConfiguration Config =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["paprika:DataDirectory"] = root,
                    ["OPENAI_API_KEY"] = "test-placeholder",
                    ["paprika:OpenAiBaseUrl"] = "https://openai.example.test/v1",
                }
            )
            .Build();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    [Fact]
    public async Task ScannedPagesAreReadWithVisionOnceAndEmbeddedTextIsFree()
    {
        var settings = new Settings(Config);
        Assert.True(settings.OcrConfigured && settings.ClassifierConfigured);
        Assert.Equal("gpt-6-luna", settings.Model);
        var store = new Store(Config);
        var packet = Worker.Demo(store);
        var image = new Source
        {
            Name = "scan.png",
            Extension = ".png",
            PageCount = 1,
        };
        using (var bitmap = new SKBitmap(200, 200))
        {
            bitmap.Erase(SKColors.White);
            using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(store.SourcePath(packet, image), data.ToArray());
        }
        packet.Sources.Add(image);
        store.Save(packet);
        var requests = new List<(string Url, JsonElement Body)>();
        var providers = new Providers(
            settings,
            store,
            new Fake(request =>
            {
                requests.Add(
                    (
                        request.RequestUri!.ToString(),
                        JsonDocument
                            .Parse(request.Content!.ReadAsStringAsync().Result)
                            .RootElement.Clone()
                    )
                );
                return Json(
                    new
                    {
                        status = "completed",
                        model = "gpt-6-luna",
                        output = new[]
                        {
                            new
                            {
                                type = "message",
                                content = new[]
                                {
                                    new
                                    {
                                        type = "output_text",
                                        text = "PROOF OF DELIVERY\nShipment #: TEST-A",
                                    },
                                },
                            },
                        },
                    }
                );
            })
        );

        var embedded = await providers.Ocr(packet, packet.Sources[0], default);
        Assert.Equal(packet.Sources[0].PageCount, embedded.Count);
        Assert.Empty(requests);

        var scanned = await providers.Ocr(packet, image, default);
        Assert.Equal("PROOF OF DELIVERY\nShipment #: TEST-A", Assert.Single(scanned));
        var (url, body) = Assert.Single(requests);
        Assert.Equal("https://openai.example.test/v1/responses", url);
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.StartsWith(
            "data:image/jpeg;base64,",
            body.GetProperty("input")[0]
                .GetProperty("content")[1]
                .GetProperty("image_url")
                .GetString()
        );
        Assert.Equal(scanned, await providers.Ocr(packet, image, default));
        Assert.Single(requests);
    }

    [Fact]
    public async Task DecisionsApiClassifiesTypeAndBoundary()
    {
        var store = new Store(Config);
        var packet = Worker.Demo(store);
        packet.Mode = "live";
        packet.Workflow = WorkflowRegistry.Legacy("live", "gpt-6-luna") with
        {
            ProviderProfile = "openai",
        };
        JsonElement sent = default;
        var providers = new Providers(
            new Settings(Config),
            store,
            new Fake(request =>
            {
                Assert.Equal(
                    "https://openai.example.test/v1/decisions",
                    request.RequestUri!.ToString()
                );
                sent = JsonDocument
                    .Parse(request.Content!.ReadAsStringAsync().Result)
                    .RootElement.Clone();
                return Json(
                    new
                    {
                        model = "gpt-6-luna",
                        answers = new object[]
                        {
                            new
                            {
                                type = "choice",
                                name = "documentType",
                                choice = "pod",
                                confidence = 0.91,
                            },
                            new
                            {
                                type = "predicate",
                                name = "startsDocument",
                                probability = 0.2,
                            },
                        },
                    }
                );
            })
        );
        var page = packet.Pages[1];
        await providers.Classify(packet, page, packet.Pages[0], default);
        Assert.Equal("pod", page.PredictedType);
        Assert.Equal(0.91, page.Confidence);
        Assert.Equal(0.2, page.StartProbability);
        Assert.Equal("gpt-6-luna", packet.Processing!.Model);
        var questions = sent.GetProperty("questions");
        Assert.Equal("choice", questions[0].GetProperty("type").GetString());
        Assert.Contains(questions[0].GetProperty("choices").EnumerateArray(), c =>
            c.GetProperty("value").GetString() == "unknown"
        );
        Assert.Equal("predicate", questions[1].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(
        """{"status":"completed","output":[{"type":"message","content":[{"type":"refusal","refusal":"private provider text"}]}]}""",
        "refused"
    )]
    [InlineData("""{"status":"completed","output":[{"type":"reasoning"}]}""", "invalid or missing")]
    [InlineData("""{"status":"completed"}""", "invalid or missing")]
    [InlineData(
        """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":null}]}]}""",
        "invalid or missing"
    )]
    [InlineData(
        """{"status":"incomplete","output":[{"type":"message","content":[{"type":"output_text","text":"incomplete private text"}]}]}""",
        "did not complete"
    )]
    [InlineData("{", "invalid or missing")]
    public async Task ExplicitOpenAiInvalidReadDoesNotCheckpointAndRetryUsesOnlySelectedStages(
        string badResponse,
        string failure
    )
    {
        var config = Config;
        config["paprika:JevApiKey"] = "test-jev";
        config["paprika:AzureEndpoint"] = "https://not-selected.example.test";
        config["paprika:AzureKey"] = "test-azure";
        var store = new Store(config);
        var workflow = Publish(store, "openai", "jev");
        var (packet, source) = StageImage(store);
        Assert.Equal(200, store.Accept(packet, null, workflow).Code);

        bool corrected = false;
        var calls = new List<string>();
        var providers = new Providers(
            new(config),
            store,
            new Fake(request =>
            {
                var host = request.RequestUri!.Host;
                calls.Add(host);
                return host switch
                {
                    "openai.example.test" => new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            corrected
                                ? """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"PROOF OF DELIVERY\nShipment ID: 000047"}]}]}"""
                                : badResponse
                        ),
                    },
                    "api.typesafe.ai" => Json(
                        new
                        {
                            answers = new
                            {
                                documentType = new { choice = "pod", confidence = 0.91 },
                                startsDocument = new { noul = 1 },
                            },
                        }
                    ),
                    _ => throw new InvalidOperationException(
                        "An unselected reader or classifier was requested."
                    ),
                };
            })
        );
        using var processor = new PacketProcessor(store, providers, new());
        await processor.Process(packet.Id, default);
        var failed = store.Get(packet.Id)!;
        Assert.Equal("failed", failed.Status);
        Assert.Contains(failure, failed.Error);
        Assert.DoesNotContain("private", failed.Error);
        Assert.Empty(failed.Pages);
        Assert.Null(Assert.Single(failed.Sources).OcrJson);
        Assert.Equal("openai.example.test", Assert.Single(calls));

        corrected = true;
        Assert.Equal(200, store.Retry(packet.Id).Code);
        await processor.Process(packet.Id, default);
        var review = store.Get(packet.Id)!;
        Assert.Equal("review", review.Status);
        var page = Assert.Single(review.Pages);
        Assert.Equal(source.Id, page.SourceId);
        Assert.Equal(1, page.PageNumber);
        Assert.Equal("pod", page.PredictedType);
        Assert.Contains("000047", page.Text);
        Assert.Equal(["openai.example.test", "openai.example.test", "api.typesafe.ai"], calls);
    }

    [Fact]
    public async Task ExplicitOpenAiBlankTranscriptionSurvivesCanonicalEndpointAndKeyRotation()
    {
        var config = Config;
        config["paprika:OpenAiBaseUrl"] = "https://OPENAI.EXAMPLE.TEST:443/v1/";
        var store = new Store(config);
        var workflow = Publish(store, "openai", "local");
        var (packet, _) = StageImage(store);
        Assert.Equal(200, store.Accept(packet, null, workflow).Code);

        config["paprika:OpenAiBaseUrl"] = "https://openai.example.test/v1";
        config["OPENAI_API_KEY"] = "test-rotated-key";
        int calls = 0;
        var providers = new Providers(
            new(config),
            store,
            new Fake(request =>
            {
                calls++;
                Assert.Equal(
                    "https://openai.example.test/v1/responses",
                    request.RequestUri!.AbsoluteUri
                );
                Assert.Equal("test-rotated-key", request.Headers.Authorization?.Parameter);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":""}]}]}"""
                    ),
                };
            })
        );
        using var processor = new PacketProcessor(store, providers, new());
        await processor.Process(packet.Id, default);
        var review = store.Get(packet.Id)!;
        Assert.Equal("review", review.Status);
        var page = Assert.Single(review.Pages);
        Assert.Empty(page.Text);
        Assert.Equal("unknown", page.PredictedType);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("openai", "paprika:OpenAiBaseUrl")]
    [InlineData("azure", "paprika:AzureEndpoint")]
    public async Task ChangedExplicitServicePathCannotSendQueuedRetriedOrReprocessedPages(
        string reader,
        string endpointSetting
    )
    {
        var config = Config;
        config["paprika:AzureKey"] = "test-azure";
        config[endpointSetting] = "https://service.example.test/original";
        var store = new Store(config);
        var workflow = Publish(store, reader, "local");
        var (packet, _) = StageImage(store);
        Assert.Equal(200, store.Accept(packet, null, workflow).Code);
        var originalHash = packet.Workflow!.PageReaderDestinationHash;
        Assert.NotNull(originalHash);
        Assert.DoesNotContain(
            "service.example.test",
            JsonSerializer.Serialize(packet.Workflow, Contract.Json)
        );

        config[endpointSetting] = "https://service.example.test/different";
        int calls = 0;
        var settings = new Settings(config);
        using var processor = new PacketProcessor(
            store,
            new Providers(
                settings,
                store,
                new Fake(_ =>
                {
                    calls++;
                    throw new InvalidOperationException(
                        "A changed destination must never be contacted."
                    );
                })
            ),
            new()
        );
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await processor.Process(packet.Id, default);
            var failed = store.Get(packet.Id)!;
            Assert.Equal("failed", failed.Status);
            Assert.Contains("pinned " + reader + " page reader destination", failed.Error);
            Assert.Equal(originalHash, failed.Workflow!.PageReaderDestinationHash);
            if (attempt == 0)
            {
                Assert.Empty(failed.Pages);
                var retry = store.Retry(packet.Id);
                Assert.Equal(200, retry.Code);
                var checkpoint = retry.Packet!;
                checkpoint.Pages.Add(
                    Worker.MakePage(checkpoint, checkpoint.Sources[0], 1, "Previously read text.")
                );
                store.Save(checkpoint);
            }
            else
                Assert.Equal("Previously read text.", Assert.Single(failed.Pages).Text);
        }
        var rerun = store.Reprocess(packet.Id, packet.Revision, settings);
        Assert.Equal(503, rerun.Code);
        Assert.Null(rerun.Packet);
        var (newPacket, _) = StageImage(store);
        Assert.Equal(503, store.Accept(newPacket, null, workflow).Code);
        Assert.Equal(0, calls);

        var draft = store.Workflows.NewVersion("workflow", workflow.WorkflowId!, 1, 2);
        var edited = store.Workflows.Edit("workflow", draft.Id, draft.Version, draft);
        var published = store.Workflows.Publish(
            "workflow",
            edited.Id,
            edited.Version,
            edited.Revision
        );
        Assert.NotEqual(originalHash, published.Workflow!.PageReaderDestinationHash);
    }

    [Fact]
    public async Task AutomaticOpenAiRefusalStopsClassificationAndLegacyBlankSucceedsOnRetry()
    {
        var config = Config;
        config["paprika:JevApiKey"] = "test-jev";
        var store = new Store(config);
        var workflow = Publish(store, null, "jev");
        var (packet, source) = StageImage(store);
        Assert.Equal(200, store.Accept(packet, null, workflow).Code);
        Assert.Null(packet.Workflow!.PageReader);
        var calls = new List<string>();
        bool recovered = false;
        var providers = new Providers(
            new(config),
            store,
            new Fake(request =>
            {
                var host = request.RequestUri!.Host;
                calls.Add(host);
                if (host == "openai.example.test")
                {
                    return new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            recovered
                                ? """{"output":[{"type":"message","content":[{"type":"output_text","text":""}]}]}"""
                                : """{"output":[{"type":"message","content":[{"type":"refusal","refusal":"private provider text"}]}]}"""
                        ),
                    };
                }
                Assert.Equal("api.typesafe.ai", host);
                Assert.True(recovered, "Classification must wait for a successful read.");
                using var body = JsonDocument.Parse(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()
                );
                Assert.Equal(
                    "",
                    body.RootElement.GetProperty("state").GetProperty("currentPage").GetString()
                );
                return Json(
                    new
                    {
                        answers = new
                        {
                            documentType = new { choice = "unknown", confidence = .9 },
                            startsDocument = new { noul = 1 },
                        },
                    }
                );
            })
        );
        using var processor = new PacketProcessor(store, providers, new());
        await processor.Process(packet.Id, default);
        var failed = store.Get(packet.Id)!;
        Assert.Equal("failed", failed.Status);
        Assert.Contains("refused", failed.Error);
        Assert.DoesNotContain("private", failed.Error);
        Assert.Empty(failed.Pages);
        Assert.Null(Assert.Single(failed.Sources).OcrJson);
        Assert.Equal("openai.example.test", Assert.Single(calls));

        recovered = true;
        Assert.Equal(200, store.Retry(packet.Id).Code);
        await processor.Process(packet.Id, default);
        var review = store.Get(packet.Id)!;
        Assert.Equal("review", review.Status);
        var page = Assert.Single(review.Pages);
        Assert.Equal(source.Id, page.SourceId);
        Assert.Empty(page.Text);
        Assert.Equal("unknown", page.PredictedType);
        Assert.Equal(["openai.example.test", "openai.example.test", "api.typesafe.ai"], calls);
    }

    private static WorkflowSelection Publish(Store store, string? reader, string classifier)
    {
        var baseline = store
            .Workflows.Catalog()
            .Entries.Single(e => e.Kind == "workflow" && e.Id == "general-logistics");
        var config = baseline.Workflow! with
        {
            Mode = "live",
            ProviderProfile = classifier,
            Model =
                classifier == "local"
                    ? Simulation.Model
                    : new Settings(store.Configuration).ClassifierModel(classifier),
            PageReader = reader,
        };
        var draft = store.Workflows.Create(
            new("workflow", "bound-reader", "Bound reader", "", Workflow: config)
        );
        var published = store.Workflows.Publish(
            "workflow",
            draft.Id,
            draft.Version,
            draft.Revision
        );
        return new(published.Id, published.Version);
    }

    private static (Packet Packet, Source Source) StageImage(Store store)
    {
        var packet = new Packet { Name = "scan.png" };
        var source = new Source
        {
            Name = "scan.png",
            Extension = ".png",
            PageCount = 1,
        };
        packet.Sources.Add(source);
        Directory.CreateDirectory(Path.Combine(store.Root, packet.Id));
        var path = store.SourcePath(packet, source);
        File.WriteAllBytes(path, UploadWorkflowTests.MakePng());
        source.Sha256 = Pdfs.SourceHash(path);
        return (packet, source);
    }

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> send)
        : HttpMessageHandler,
            IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(send(request));
    }
}
