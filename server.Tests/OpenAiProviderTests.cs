using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    public void CatalogOffersCurrentReaderTiersAndTheDecisionsSingleton()
    {
        var config = Config;
        var store = new Store(config);
        var catalog = store.Workflows.Catalog();
        var reader = Assert.Single(catalog.PageReaders, row => row.Id == "openai");
        var classifier = Assert.Single(catalog.ClassifierProviders, row => row.Id == "openai");
        Assert.Equal("gpt-6-luna", reader.Model);
        Assert.Equal("gpt-6-luna", classifier.Model);
        Assert.Equal(
            new[] { "gpt-6-luna", "gpt-6.1-terra", "gpt-6.2-sol", "gpt-6.2-astra" },
            reader.Models
        );
        Assert.Equal("gpt-6-luna", Assert.Single(classifier.Models!));
        Assert.True(reader.Configured && classifier.Configured);

        config["paprika:OpenAiReaderAllowedModels"] = "gpt-6.1-terra,gpt-6.2-sol";
        var restricted = Assert.Single(store.Workflows.Catalog().PageReaders, row =>
            row.Id == "openai"
        );
        Assert.Equal("gpt-6-luna", restricted.Model);
        Assert.Equal(new[] { "gpt-6.1-terra", "gpt-6.2-sol" }, restricted.Models);
        Assert.True(restricted.Configured);
        Assert.Throws<WorkflowException>(() => Publish(store, "openai", "openai"));
        Assert.Throws<WorkflowException>(() => Publish(store, "openai", "openai", "gpt-5"));
        Assert.Throws<WorkflowException>(() =>
            Publish(store, "openai", "openai", "gpt-6.1-terra", "gpt-6.2-sol")
        );
        Assert.Throws<WorkflowException>(() => Publish(store, "openai", "openai", "gpt-6.2-astra"));
        Publish(store, "openai", "openai", "gpt-6.1-terra");

        config["paprika:OpenAiClassifierAllowedModels"] = "gpt-6.2-sol";
        Assert.Empty(
            Assert
                .Single(store.Workflows.Catalog().ClassifierProviders, row => row.Id == "openai")
                .Models!
        );
        config["paprika:OpenAiReadModel"] = "gpt-5";
        var invalid = Assert.Single(store.Workflows.Catalog().PageReaders, row =>
            row.Id == "openai"
        );
        Assert.Null(invalid.Model);
        Assert.Empty(invalid.Models!);
        Assert.False(invalid.Configured);
    }

    [Fact]
    public async Task DistinctPublishedReaderModelsDriveActualVersionsAndRetainedRetries()
    {
        var config = Config;
        var store = new Store(config);
        var v1 = Publish(store, "openai", "openai", "gpt-6.1-terra");
        var (packet, _) = StageImage(store);
        Assert.Equal(200, store.Accept(packet, null, v1).Code);
        var original = packet.Workflow!;
        var draft = store.Workflows.NewVersion("workflow", v1.WorkflowId!, 1, 2);
        Assert.Equal("gpt-6.1-terra", draft.Workflow!.PageReaderModel);
        var edit = store.Workflows.Edit(
            "workflow",
            draft.Id,
            draft.Version,
            draft with
            {
                Workflow = draft.Workflow with { PageReaderModel = "gpt-6.2-astra" },
            }
        );
        var second = store.Workflows.Publish("workflow", edit.Id, edit.Version, edit.Revision);
        var v2 = new WorkflowSelection(second.Id, second.Version);
        config["paprika:OpenAiReadModel"] = "gpt-6.2-sol";

        var calls = new List<(string Route, string Model)>();
        var providers = new Providers(
            new(config),
            store,
            new Fake(request =>
            {
                using var parsed = JsonDocument.Parse(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()
                );
                var body = parsed.RootElement;
                Assert.Equal("openai.example.test", request.RequestUri!.Host);
                Assert.Equal("test-placeholder", request.Headers.Authorization?.Parameter);
                var route = request.RequestUri.AbsolutePath;
                calls.Add((route, body.GetProperty("model").GetString()!));
                if (route == "/v1/responses")
                {
                    Assert.Equal(4096, body.GetProperty("max_output_tokens").GetInt32());
                    Assert.False(body.GetProperty("store").GetBoolean());
                    return new(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"status":"completed","output":[{"type":"reasoning"},{"type":"message","content":[{"type":"output_text","text":"PROOF OF DELIVERY"}]}]}"""
                        ),
                    };
                }
                Assert.Equal("/v1/decisions", route);
                if (calls.Count == 2)
                    return new(HttpStatusCode.ServiceUnavailable);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"model":"gpt-6-luna","answers":[{"type":"choice","name":"documentType","choice":"pod","confidence":0.91},{"type":"predicate","name":"startsDocument","probability":1}]}"""
                    ),
                };
            })
        );
        using var processor = new PacketProcessor(store, providers, new());
        var transient = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            processor.Process(packet.Id, default)
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, transient.StatusCode);
        await processor.Process(packet.Id, default);
        var reviewed = store.Get(packet.Id)!;
        Assert.Equal("review", reviewed.Status);
        Assert.Equal(original.Hash, reviewed.Workflow!.Hash);
        Assert.Equal(.91, Assert.Single(reviewed.Pages).Confidence);
        var retained = store.Reprocess(packet.Id, reviewed.Revision, new Settings(config)).Packet!;
        var alternate = store
            .Reprocess(packet.Id, reviewed.Revision, new Settings(config), v2)
            .Packet!;
        Assert.Equal(original.Hash, retained.Workflow!.Hash);
        Assert.Equal("gpt-6.2-astra", alternate.Workflow!.PageReaderModel);
        await processor.Process(retained.Id, default);
        await processor.Process(alternate.Id, default);
        Assert.Equal(
            new[]
            {
                ("/v1/responses", "gpt-6.1-terra"),
                ("/v1/decisions", "gpt-6-luna"),
                ("/v1/decisions", "gpt-6-luna"),
                ("/v1/responses", "gpt-6.1-terra"),
                ("/v1/decisions", "gpt-6-luna"),
                ("/v1/responses", "gpt-6.2-astra"),
                ("/v1/decisions", "gpt-6-luna"),
            },
            calls
        );
        Assert.Equal(original.Hash, store.Get(packet.Id)!.Workflow!.Hash);
    }

    [Fact]
    public async Task ReaderQuotaResponseIsTerminalAndDoesNotSaveAnOcrCheckpoint()
    {
        var config = Config;
        var store = new Store(config);
        var workflow = Publish(store, "openai", "openai", "gpt-6.1-terra");
        var (packet, _) = StageImage(store);
        Assert.Equal(200, store.Accept(packet, null, workflow).Code);
        var providers = new Providers(
            new(config),
            store,
            new Fake(request =>
            {
                Assert.Equal("/v1/responses", request.RequestUri!.AbsolutePath);
                return new(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        """{"error":{"code":"project_spend_limit_exceeded","message":"hidden-example-content"}}"""
                    ),
                };
            })
        );
        var error = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            providers.Ocr(packet, packet.Sources[0], default)
        );
        Assert.IsType<ProviderQuotaWorkException>(Messaging.SafeFailure(error));
        Assert.Equal(ProviderRetry.QuotaMessage, error.Message);
        Assert.Null(store.Get(packet.Id)!.Sources[0].OcrJson);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldOpenAiPinsStopAllProviderWorkBeforeCachedOrFreshPages(bool oldReader)
    {
        var config = Config;
        config["paprika:JevApiKey"] = "test-jev";
        config["paprika:AzureEndpoint"] = "https://ocr.example.test";
        config["paprika:AzureKey"] = "test-azure";
        var settings = new Settings(config);
        var store = new Store(config);
        var (packet, source) = StageImage(store);
        packet.Mode = "live";
        packet.Workflow = WorkflowRegistry.WithHash(
            WorkflowRegistry.Legacy("live") with
            {
                PageReader = oldReader ? "openai" : "azure",
                PageReaderModel = oldReader ? "gpt-5" : null,
                PageReaderDestinationHash = settings.PageReaderDestinationHash(
                    oldReader ? "openai" : "azure"
                ),
                ProviderProfile = oldReader ? "jev" : "default",
                Model = oldReader ? "jev-latest" : "gpt-5",
            }
        );
        if (oldReader)
            packet.Pages.Add(Worker.MakePage(packet, source, 1, "Cached transcription"));
        packet.Status = "failed";
        store.Save(packet);
        int calls = 0;
        using var processor = new PacketProcessor(
            store,
            new Providers(
                settings,
                store,
                new Fake(_ =>
                {
                    calls++;
                    throw new InvalidOperationException("A retired workflow called a provider.");
                })
            ),
            new()
        );
        Assert.Equal(200, store.Retry(packet.Id).Code);
        await processor.Process(packet.Id, default);
        var failed = store.Get(packet.Id)!;
        Assert.Equal("failed", failed.Status);
        Assert.Contains(
            oldReader ? "pinned OpenAI reader" : "pinned OpenAI classifier",
            failed.Error
        );
        Assert.Equal(
            JsonSerializer.Serialize(packet.Pages),
            JsonSerializer.Serialize(failed.Pages)
        );
        Assert.Equal(packet.Workflow.Hash, failed.Workflow!.Hash);
        Assert.NotEqual(200, store.Reprocess(packet.Id, packet.Revision, settings).Code);
        Assert.Equal(0, calls);
    }

    [Fact]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task UnknownOnlyReleaseRequestsARealBoundaryWithoutMakingUpChoices()
    {
        var store = new Store(Config);
        var packet = Worker.Demo(store);
        packet.Mode = "live";
        var workflow = WorkflowRegistry.Legacy("live", "gpt-6-luna");
        packet.Workflow = workflow with
        {
            ProviderProfile = "openai",
            LegacyRules = false,
            Types = workflow.Types.Where(type => type.Id == "unknown").ToArray(),
        };
        var page = packet.Pages[1];
        var previous = packet.Pages[0];
        var providers = new Providers(
            new(Config),
            store,
            new Fake(request =>
            {
                Assert.Equal("/v1/decisions", request.RequestUri!.AbsolutePath);
                using var json = JsonDocument.Parse(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()
                );
                ProviderRequestContracts.OpenAiDecision(request, json.RootElement);
                var predicate = Assert.Single(
                    json.RootElement.GetProperty("questions").EnumerateArray()
                );
                Assert.Equal("predicate", predicate.GetProperty("type").GetString());
                Assert.Equal("startsDocument", predicate.GetProperty("name").GetString());
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"model":"gpt-6-luna","answers":[{"type":"predicate","name":"startsDocument","probability":0.18}]}"""
                    ),
                };
            })
        );
        var result = await providers.ClassifyPage(packet, page, previous, default);
        Assert.Equal("unknown", result.Page.PredictedType);
        Assert.Equal(0.18, result.Page.StartProbability);
        Assert.Null(result.Confidence);
        Assert.Equal("openai-boundary-only", result.Operation);
    }

    [Theory]
    [InlineData("""{"type":"refusal","name":"startsDocument"}""", "refused")]
    [InlineData("""{"type":"choice","name":"startsDocument","probability":0.2}""", "invalid")]
    [InlineData("""{"type":"predicate","name":"startsDocument"}""", "invalid")]
    public async Task UnansweredSecondBoundaryNeverCreatesAPredictionOrASplit(
        string badBoundary,
        string message
    )
    {
        var config = Config;
        var store = new Store(config);
        var selection = Publish(store, "openai", "openai");
        var (packet, source) = StageImage(store);
        File.Delete(store.SourcePath(packet, source));
        source.Name = "two-pages.pdf";
        source.Extension = ".pdf";
        source.PageCount = 2;
        var path = store.SourcePath(packet, source);
        Pdfs.Synthetic(
            path,
            [
                "Page one of a long proof of delivery with enough embedded text to avoid a vision request.",
                "Page two of the same proof of delivery has enough embedded text to avoid a vision request.",
            ]
        );
        source.Sha256 = Pdfs.SourceHash(path);
        Assert.Equal(200, store.Accept(packet, null, selection).Code);
        int calls = 0;
        var providers = new Providers(
            new(config),
            store,
            new Fake(request =>
            {
                Assert.Equal("/v1/decisions", request.RequestUri!.AbsolutePath);
                calls++;
                var boundary =
                    calls == 2
                        ? badBoundary
                        : """{"type":"predicate","name":"startsDocument","probability":0.1}""";
                string response = $$"""
                    {"model":"gpt-6-luna","answers":[{"type":"choice","name":"documentType","choice":"pod","confidence":0.91},{{boundary}}]}
                    """;
                return new(HttpStatusCode.OK) { Content = new StringContent(response) };
            })
        );
        using var processor = new PacketProcessor(store, providers, new());
        await processor.Process(packet.Id, default);
        var failed = store.Get(packet.Id)!;
        Assert.Equal("failed", failed.Status);
        Assert.Contains(message, failed.Error);
        Assert.Empty(failed.Documents);
        Assert.NotEmpty(failed.Pages[0].ReviewReasons);
        Assert.Empty(failed.Pages[1].ReviewReasons);
        Assert.Equal(2, calls);

        Assert.Equal(200, store.Retry(packet.Id).Code);
        await processor.Process(packet.Id, default);
        var complete = store.Get(packet.Id)!;
        Assert.Equal("review", complete.Status);
        Assert.Equal(.1, complete.Pages[1].StartProbability);
        Assert.Equal(
            complete.Pages.Select(page => page.Id),
            Assert.Single(complete.Documents).PageIds
        );
        Assert.Equal(3, calls);
    }

    [Fact]
    [Trait("Category", ProviderRequestContracts.Category)]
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
                // Responses v1 image input: https://developers.openai.com/api/docs/guides/images-vision
                ProviderRequestContracts.JsonPost(request, "/v1/responses");
                ProviderRequestContracts.Bearer(request, "test-placeholder");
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
        Assert.False(body.TryGetProperty("tools", out _));
        var input = Assert.Single(body.GetProperty("input").EnumerateArray());
        Assert.Equal("user", input.GetProperty("role").GetString());
        var parts = input.GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(2, parts.Length);
        Assert.Equal("input_text", parts[0].GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(parts[0].GetProperty("text").GetString()));
        Assert.Equal("input_image", parts[1].GetProperty("type").GetString());
        Assert.Equal("high", parts[1].GetProperty("detail").GetString());
        var imageUrl = parts[1].GetProperty("image_url").GetString()!;
        const string jpeg = "data:image/jpeg;base64,";
        Assert.StartsWith(jpeg, imageUrl);
        Assert.True(
            Convert
                .FromBase64String(imageUrl[jpeg.Length..])
                .AsSpan()
                .StartsWith(new byte[] { 255, 216, 255 })
        );
        Assert.Equal(scanned, await providers.Ocr(packet, image, default));
        Assert.Single(requests);
    }

    [Fact]
    [Trait("Category", ProviderRequestContracts.Category)]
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
                ProviderRequestContracts.OpenAiDecision(request, sent);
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

        if (reader == "openai")
        {
            var catalog = store.Workflows.Catalog();
            var entry = Assert.Single(catalog.Entries, row => row.Id == workflow.WorkflowId);
            Assert.True(entry.PageReaderBindingUnavailable);
            Assert.Contains(
                entry.Workflow!.PageReaderModel!,
                Assert.Single(catalog.PageReaders, row => row.Id == "openai").Models!
            );
            var refused = Assert.Throws<WorkflowException>(() =>
                store.Workflows.SetDefault(new(entry.Id, 1))
            );
            Assert.Equal(400, refused.Code);
            Assert.Contains("destination", refused.Message);
            Assert.Equal(catalog.DefaultWorkflow, store.Workflows.Catalog().DefaultWorkflow);
        }
        var draft = store.Workflows.NewVersion("workflow", workflow.WorkflowId!, 1, 2);
        var edited = store.Workflows.Edit(
            "workflow",
            draft.Id,
            draft.Version,
            draft,
            rebindPageReader: reader == "openai"
        );
        var published = store.Workflows.Publish(
            "workflow",
            edited.Id,
            edited.Version,
            edited.Revision
        );
        Assert.NotEqual(originalHash, published.Workflow!.PageReaderDestinationHash);
        if (reader == "openai")
            Assert.Equal(
                new VersionRef(published.Id, published.Version),
                store.Workflows.SetDefault(new(published.Id, published.Version))
            );
    }

    [Fact]
    public async Task DraftEndpointRequiresExplicitConsentToMoveAnUnchangedOpenAiPin()
    {
        var config = Config;
        await using var app = new CatalogApp(config);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        var store = app.Services.GetRequiredService<Store>();
        var selection = Publish(store, "openai", "local");
        var original = store
            .Workflows.Catalog()
            .Entries.Single(row => row.Id == selection.WorkflowId);
        config["paprika:OpenAiBaseUrl"] = "https://rebound.example.test/v1";
        // Change the default too: omission is not consent to pick a different model.
        config["paprika:OpenAiReadModel"] = "gpt-6.2-sol";
        var draft = store.Workflows.NewVersion("workflow", original.Id, 1, original.Revision);
        var path = $"/api/workflows/catalog/workflow/{original.Id}/{draft.Version}";
        async Task<CatalogEntry> SavedDraft() =>
            (
                await client.GetFromJsonAsync<WorkflowCatalogResponse>("/api/workflows")
            )!.Entries.Single(row => row.Id == draft.Id && row.Version == draft.Version);
        var body = JsonSerializer.SerializeToNode(await SavedDraft(), Contract.Json)!.AsObject();
        body["name"] = "Ordinary name-only edit";
        foreach (var explicitlyFalse in new[] { false, true })
        {
            if (explicitlyFalse)
                body["rebindPageReader"] = false;
            using var rejected = await client.PutAsJsonAsync(path, body);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Contains(
                "OpenAI page reader destination",
                await rejected.Content.ReadAsStringAsync()
            );
            Assert.Equal(
                JsonSerializer.Serialize(draft, Contract.Json),
                JsonSerializer.Serialize(await SavedDraft(), Contract.Json)
            );
        }
        body["workflow"]!["pageReaderModel"] = null;
        using var omittedPin = await client.PutAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.BadRequest, omittedPin.StatusCode);
        body["rebindPageReader"] = true;
        body["workflow"]!["pageReaderDestinationHash"] = "client-supplied-hash-is-ignored";
        using var repaired = await client.PutAsJsonAsync(path, body);
        repaired.EnsureSuccessStatusCode();
        var readback = await SavedDraft();
        Assert.Equal(draft.Revision + 1, readback.Revision);
        Assert.Equal(draft.Workflow!.PageReaderModel, readback.Workflow!.PageReaderModel);
        Assert.Equal(
            new Settings(config).PageReaderDestinationHash("openai"),
            readback.Workflow.PageReaderDestinationHash
        );
        Assert.False(readback.PageReaderBindingUnavailable);
        Assert.DoesNotContain("rebindPageReader", await repaired.Content.ReadAsStringAsync());
        using var conflict = await client.PutAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var old = store
            .Workflows.Catalog()
            .Entries.Single(row => row.Id == original.Id && row.Version == 1);
        Assert.Equal(
            original.Workflow!.PageReaderDestinationHash,
            old.Workflow!.PageReaderDestinationHash
        );
        Assert.Equal(original.Revision, old.Revision);
        Assert.Equal(
            new VersionRef("general-logistics", 1),
            store.Workflows.Catalog().DefaultWorkflow
        );
        using var publish = await client.PostAsJsonAsync(
            path + "/publish",
            new CatalogRevisionRequest(readback.Revision)
        );
        publish.EnsureSuccessStatusCode();
        using var promote = await client.PutAsJsonAsync(
            "/api/workflows/default",
            new VersionRef(original.Id, draft.Version)
        );
        promote.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task UnresolvableLegacyDefaultRefusesPromotionWithoutCredentialGate()
    {
        var config = Config;
        await using var app = new CatalogApp(config);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        var store = app.Services.GetRequiredService<Store>();
        var selection = Publish(store, "openai", "openai");
        var id = selection.WorkflowId!;
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(store.ConnectionString);
        db.Open();
        using var change = db.CreateCommand();
        change.CommandText = """
            UPDATE workflow_catalog SET json=json_set(json, '$.workflow.providerProfile', 'default',
                '$.workflow.model', 'old-custom-openai')
            WHERE kind='workflow' AND id=$id AND version=1
            """;
        change.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, change.ExecuteNonQuery());
        var original = store.Workflows.Catalog().Entries.Single(row => row.Id == id);
        Assert.True(original.ClassifierBindingUnavailable);
        Assert.Null(original.ResolvedClassifierProvider);
        using var rejected = await client.PutAsJsonAsync(
            "/api/workflows/default",
            new VersionRef(id, 1)
        );
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains(
            "Cannot determine the classifier provider",
            await rejected.Content.ReadAsStringAsync()
        );
        Assert.Equal(
            new VersionRef("general-logistics", 1),
            store.Workflows.Catalog().DefaultWorkflow
        );
        var unchanged = store.Workflows.Catalog().Entries.Single(row => row.Id == id);
        Assert.Equal(
            JsonSerializer.Serialize(original, Contract.Json),
            JsonSerializer.Serialize(unchanged, Contract.Json)
        );

        change.CommandText = """
            UPDATE workflow_catalog SET json=json_set(json, '$.workflow.model', 'gpt-6-luna')
            WHERE kind='workflow' AND id=$id AND version=1
            """;
        Assert.Equal(1, change.ExecuteNonQuery());
        config["OPENAI_API_KEY"] = "";
        Assert.False(
            Assert
                .Single(store.Workflows.Catalog().ClassifierProviders, p => p.Id == "openai")
                .Configured
        );
        using var promoted = await client.PutAsJsonAsync(
            "/api/workflows/default",
            new VersionRef(id, 1)
        );
        promoted.EnsureSuccessStatusCode();
        var catalog = store.Workflows.Catalog();
        Assert.Equal(new VersionRef(id, 1), catalog.DefaultWorkflow);
        Assert.Equal(
            "default",
            catalog.Entries.Single(row => row.Id == id).Workflow!.ProviderProfile
        );
    }

    private sealed class CatalogApp(IConfiguration config) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration((_, settings) => settings.AddConfiguration(config));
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

    private static WorkflowSelection Publish(
        Store store,
        string? reader,
        string classifier,
        string? readerModel = null,
        string? classifierModel = null
    )
    {
        var baseline = store
            .Workflows.Catalog()
            .Entries.Single(e => e.Kind == "workflow" && e.Id == "general-logistics");
        var config = baseline.Workflow! with
        {
            Mode = "live",
            ProviderProfile = classifier,
            Model = classifierModel
                ?? new Settings(store.Configuration).ClassifierModel(classifier),
            PageReader = reader,
            PageReaderModel = readerModel,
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
