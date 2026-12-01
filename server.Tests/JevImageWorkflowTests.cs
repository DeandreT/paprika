using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using SkiaSharp;
using Xunit;

namespace paprika.Tests;

public sealed class JevImageWorkflowTests : IDisposable
{
    private const string Model = "jev-1.14.0";
    private const string SecretMarker = "synthetic-jev-fake-key";
    private const string ResponseMarker = "private-provider-response-marker";
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "paprika-jev-" + Guid.NewGuid().ToString("N")
    );

    [Fact]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task ExplicitImageClassifierKeepsTheOtherReadersExactTextAndPageIdentity()
    {
        var config = Configuration();
        var store = new Store(config);
        using var transport = new ServiceDouble();
        var packet = Intake(store, "jev-image", Model, 2);
        var completed = await Process(store, config, transport, packet);

        Assert.Equal("review", completed.Status);
        Assert.Equal("openai", completed.Workflow!.PageReader);
        Assert.Equal("gpt-6.1-terra", completed.Workflow.PageReaderModel);
        Assert.Equal("jev-image", completed.Workflow.ProviderProfile);
        Assert.Equal(Model, completed.Workflow.Model);
        Assert.Equal("jev-image-classification-v1", completed.PromptVersion);
        Assert.Equal(2, transport.ReaderRequests);
        Assert.Collection(
            transport.ClassifierRequests,
            one =>
            {
                Assert.Equal(280, one.Width);
                Assert.Equal(500, one.Height);
                Assert.Equal(SKColors.Red, one.Center);
            },
            two =>
            {
                Assert.Equal(1568, two.Width);
                Assert.Equal(490, two.Height);
                Assert.Equal(SKColors.Blue, two.Center);
            }
        );
        Assert.Collection(
            completed.Pages,
            page =>
            {
                Assert.Equal(packet.Sources[0].Id, page.SourceId);
                Assert.Equal(1, page.PageNumber);
                Assert.Equal("Shipment ID: 000047", page.Text);
                Assert.Equal("receipt", page.PredictedType);
                Assert.Equal(1, page.StartProbability);
            },
            page =>
            {
                Assert.Equal(packet.Sources[1].Id, page.SourceId);
                Assert.Equal(1, page.PageNumber);
                Assert.Equal("Shipment ID: 000017", page.Text);
                Assert.Equal("unknown", page.PredictedType);
                Assert.Equal(1, page.StartProbability);
            }
        );
        for (var index = 0; index < completed.Pages.Count; index++)
        {
            var page = completed.Pages[index];
            var shipment = Assert.Single(completed.IdentifierCandidates, candidate =>
                candidate.PageIds.SequenceEqual([page.Id])
            );
            Assert.Equal(index == 0 ? "000047" : "000017", shipment.Value);
        }

        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var predictions = PagePredictionEvidence.Read(db, tx, completed);
        Assert.Equal(2, predictions.Length);
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.Parameters.AddWithValue("$packet", completed.Id);
        query.CommandText =
            "SELECT json FROM artifacts WHERE packet_id=$packet AND name GLOB 'classification-*'";
        using var rows = query.ExecuteReader();
        var provenance = new Dictionary<string, JsonElement>();
        while (rows.Read())
        {
            var raw = rows.GetString(0);
            Assert.DoesNotContain(SecretMarker, raw);
            Assert.DoesNotContain(ResponseMarker, raw);
            using var json = JsonDocument.Parse(raw);
            var value = json.RootElement.Clone();
            provenance.Add(value.GetProperty("pageId").GetString()!, value);
        }
        Assert.Equal(2, provenance.Count);
        for (int i = 0; i < completed.Pages.Count; i++)
        {
            var page = completed.Pages[i];
            var prediction = Assert.Single(predictions, receipt => receipt.PageId == page.Id);
            Assert.Equal("jev-image", prediction.Provider);
            Assert.Equal(Model, prediction.RequestedModel);
            Assert.Equal(Model, prediction.Model);
            Assert.Equal(page.PredictedType, prediction.Label);
            Assert.Equal(page.SourceId, prediction.SourceId);
            var artifact = provenance[page.Id];
            Assert.Equal(page.SourceId, artifact.GetProperty("sourceId").GetString());
            Assert.Equal(page.PageNumber, artifact.GetProperty("pageNumber").GetInt32());
            Assert.Equal(completed.Workflow.Hash, artifact.GetProperty("workflowHash").GetString());
            Assert.Equal(
                transport.ClassifierRequests[i].Sha256,
                artifact.GetProperty("image").GetProperty("sha256").GetString()
            );
        }
    }

    [Theory]
    [InlineData("unpublished-label", "invalid typed response")]
    [InlineData("malformed-answers", "invalid typed response")]
    [InlineData("wrong-resolved-model", "did not return the selected image model")]
    public async Task RejectsMalformedOrMismatchedVisualReplyWithoutPublishingItsBodies(
        string reply,
        string error
    )
    {
        var config = Configuration();
        var store = new Store(config);
        using var transport = new ServiceDouble(reply);
        var packet = Intake(store, "jev-image", Model, 1);
        var failed = await Process(store, config, transport, packet);
        Assert.Equal("failed", failed.Status);
        Assert.Contains(error, failed.Error);
        Assert.DoesNotContain(SecretMarker, failed.Error);
        Assert.DoesNotContain(ResponseMarker, failed.Error);
        Assert.Single(transport.ClassifierRequests);
        Assert.Empty(failed.Documents);
        AssertNoClassifierArtifact(packet.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteBodyUsesTheRequestDeadlineAndPreservesCallerCancellation(
        bool callerCancels
    )
    {
        var config = Configuration();
        var store = new Store(config);
        using var transport = new ServiceDouble(
            "stalled-body",
            callerCancels ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(2)
        );
        var packet = Intake(store, "jev-image", Model, 1);
        using var cancellation = new CancellationTokenSource();
        using var processor = new PacketProcessor(
            store,
            new Providers(new Settings(config), store, transport),
            new JobCoordinator()
        );
        var processing = processor.Process(packet.Id, cancellation.Token);
        try
        {
            // Wait for the partial response to stall before asserting the outcome.
            await transport.BodyReading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (callerCancels)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    processing.WaitAsync(TimeSpan.FromSeconds(5))
                );
            }
            else
            {
                var timeout = await Assert.ThrowsAsync<HttpRequestException>(() =>
                    processing.WaitAsync(TimeSpan.FromSeconds(5))
                );
                Assert.Equal(HttpStatusCode.RequestTimeout, timeout.StatusCode);
                Assert.Contains("complete response", timeout.Message);
                Assert.False(cancellation.IsCancellationRequested);
            }
        }
        finally
        {
            if (!processing.IsCompleted)
                cancellation.Cancel();
        }
        var partial = store.Get(packet.Id)!;
        Assert.Equal("processing", partial.Status);
        Assert.Empty(partial.Documents);
        Assert.Empty(Assert.Single(partial.Pages).ReviewReasons);
        Assert.Single(transport.ClassifierRequests);
        AssertNoClassifierArtifact(packet.Id);
    }

    private void AssertNoClassifierArtifact(string packetId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM artifacts WHERE packet_id=$packet AND name GLOB 'classification-*'";
        command.Parameters.AddWithValue("$packet", packetId);
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public async Task ImageThrottleHonorsTypeSafeMillisecondsAndKeepsTheReadCheckpoint()
    {
        var config = Configuration();
        var store = new Store(config);
        using var transport = new ServiceDouble("overloaded");
        var packet = Intake(store, "jev-image", Model, 1);
        using var processor = new PacketProcessor(
            store,
            new Providers(new Settings(config), store, transport),
            new JobCoordinator()
        );
        var started = store.Clock.GetUtcNow();
        var error = await Assert.ThrowsAsync<ProviderRequestException>(() =>
            processor.Process(packet.Id, default)
        );
        Assert.True(error.Retryable);
        Assert.True(error.NotBefore >= started.AddSeconds(60));
        var wait = await Assert.ThrowsAsync<ProviderDeferredException>(() =>
            processor.Process(packet.Id, default)
        );
        Assert.Equal(error.NotBefore, wait.NotBefore);
        Assert.Equal(1, transport.ReaderRequests);
        Assert.Single(transport.ClassifierRequests);
        Assert.Single(store.Get(packet.Id)!.Pages);
        AssertNoClassifierArtifact(packet.Id);
    }

    [Fact]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task ExistingJevTextSelectionNeverSendsThePageRaster()
    {
        var config = Configuration();
        var store = new Store(config);
        using var transport = new ServiceDouble();
        var packet = Intake(store, "jev", "jev-text-fixture", 1);
        var completed = await Process(store, config, transport, packet);
        Assert.Equal("review", completed.Status);
        Assert.Equal("receipt", Assert.Single(completed.Pages).PredictedType);
        Assert.Equal(1, transport.LegacyJevRequests);
        Assert.Empty(transport.ClassifierRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("jev-latest")]
    [InlineData("jev-text-fixture")]
    public void ImageClassifierIsNotReadyWithoutAnExplicitSupportedModel(string? configured)
    {
        var config = Configuration();
        config["paprika:JevImageModel"] = configured;
        var catalog = new Store(config).Workflows.Catalog();
        if (string.IsNullOrEmpty(configured))
            Assert.DoesNotContain(catalog.ClassifierProviders, item => item.Id == "jev-image");
        else
            Assert.False(
                Assert
                    .Single(catalog.ClassifierProviders, item => item.Id == "jev-image")
                    .Configured
            );
        Assert.True(
            Assert.Single(catalog.ClassifierProviders, item => item.Id == "jev").Configured
        );
        Assert.Equal("jev", new Settings(config).DefaultClassifierProvider);
    }

    private IConfigurationRoot Configuration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["paprika:DataDirectory"] = root,
                    ["paprika:JevApiKey"] = SecretMarker,
                    ["paprika:JevModel"] = "jev-text-fixture",
                    ["paprika:JevImageModel"] = Model,
                    ["paprika:OpenAiApiKey"] = "synthetic-reader-fake-key",
                    ["paprika:OpenAiReadModel"] = "gpt-6.1-terra",
                    ["paprika:OpenAiBaseUrl"] = "https://reader.example.test/v1",
                }
            )
            .Build();

    private static Packet Intake(Store store, string classifier, string model, int sources)
    {
        CatalogEntry Publish(CreateCatalogRequest request)
        {
            var draft = store.Workflows.Create(request);
            return store.Workflows.Publish(draft.Kind, draft.Id, draft.Version, draft.Revision);
        }
        var release = Publish(
            new(
                "release",
                "visual-fixture",
                "Visual fixture",
                "",
                Release: new([new("receipt", 1), new("unknown", 1)])
            )
        );
        var workflow = Publish(
            new(
                "workflow",
                "visual-intake",
                "Visual intake",
                "",
                Workflow: new(
                    new(release.Id, release.Version),
                    "live",
                    classifier,
                    model,
                    "Classify local English receiving paperwork",
                    new("separate"),
                    ["shipment"],
                    [],
                    PageReader: "openai",
                    PageReaderModel: "gpt-6.1-terra"
                )
            )
        );
        var packet = new Packet { Name = "synthetic-visual" };
        Directory.CreateDirectory(Path.Combine(store.Root, packet.Id));
        for (int i = 0; i < sources; i++)
        {
            var source = new Source
            {
                Name = $"page-{i + 1}.png",
                Extension = ".png",
                PageCount = 1,
            };
            using var pixels = new SKBitmap(i == 0 ? 80 : 1600, 500);
            pixels.Erase(i == 0 ? SKColors.Red : SKColors.Blue);
            using var encoded = pixels.Encode(SKEncodedImageFormat.Png, 100);
            var location = store.SourcePath(packet, source);
            File.WriteAllBytes(location, encoded.ToArray());
            source.Sha256 = Pdfs.SourceHash(location);
            packet.Sources.Add(source);
        }
        var accepted = store.Accept(packet, null, new(workflow.Id, workflow.Version));
        Assert.True(accepted.Packet is not null, accepted.Error);
        return accepted.Packet!;
    }

    private static async Task<Packet> Process(
        Store store,
        IConfiguration config,
        ServiceDouble transport,
        Packet packet
    )
    {
        using var processor = new PacketProcessor(
            store,
            new Providers(new Settings(config), store, transport),
            new JobCoordinator()
        );
        await processor.Process(packet.Id, default);
        return store.Get(packet.Id)!;
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "jobs.sqlite"),
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString()
        );
        db.Open();
        return db;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private sealed record ImageRequest(int Width, int Height, SKColor Center, string Sha256);

    private sealed class ServiceDouble(string reply = "valid", TimeSpan? timeout = null)
        : HttpMessageHandler,
            IHttpClientFactory
    {
        public int ReaderRequests { get; private set; }
        public int LegacyJevRequests { get; private set; }
        public List<ImageRequest> ClassifierRequests { get; } = [];
        public TaskCompletionSource BodyReading { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpClient CreateClient(string name) =>
            new(this, false) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            var body = json.RootElement;
            if (request.RequestUri!.AbsoluteUri == "https://reader.example.test/v1/responses")
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("synthetic-reader-fake-key", request.Headers.Authorization?.Parameter);
                Assert.False(request.Headers.Contains("TypeSafe-Danger-Zone-Images"));
                Assert.Equal("gpt-6.1-terra", body.GetProperty("model").GetString());
                var data = body.GetProperty("input")[0]
                    .GetProperty("content")[1]
                    .GetProperty("image_url")
                    .GetString();
                Assert.StartsWith("data:image/jpeg;base64,", data);
                ReaderRequests++;
                return JsonReply(
                    new
                    {
                        status = "completed",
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
                                        text = ReaderRequests == 1
                                            ? "Shipment ID: 000047"
                                            : "Shipment ID: 000017",
                                    },
                                },
                            },
                        },
                    }
                );
            }

            // System One v1 OpenAPI and image opt-in: https://docs.typesafe.ai/api/system-one.md
            // https://docs.typesafe.ai/images.md
            Assert.Equal("https://api.typesafe.ai/v1/systemone", request.RequestUri.AbsoluteUri);
            ProviderRequestContracts.JsonPost(request, "/v1/systemone");
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(SecretMarker, request.Headers.Authorization?.Parameter);
            var state = body.GetProperty("state");
            var questions = body.GetProperty("questions");
            if (body.GetProperty("model").GetString() == "jev-text-fixture")
            {
                LegacyJevRequests++;
                Assert.False(request.Headers.Contains("TypeSafe-Danger-Zone-Images"));
                Assert.False(body.TryGetProperty("assets", out _));
                Assert.Equal("Shipment ID: 000047", state.GetProperty("currentPage").GetString());
                return JsonReply(
                    new
                    {
                        model = "jev-text-fixture",
                        answers = new
                        {
                            documentType = new { choice = "receipt", confidence = .98 },
                            startsDocument = new { noul = .01 },
                        },
                    }
                );
            }

            Assert.Equal(Model, body.GetProperty("model").GetString());
            Assert.Equal(
                "true",
                Assert.Single(request.Headers.GetValues("TypeSafe-Danger-Zone-Images"))
            );
            Assert.Equal("", state.GetProperty("previousPageText").GetString());
            Assert.False(state.TryGetProperty("currentPage", out _));
            Assert.Equal(1, state.GetProperty("sourcePageNumber").GetInt32());
            var asset = Assert.Single(body.GetProperty("assets").EnumerateObject());
            Assert.True(Guid.TryParse(asset.Name, out _));
            Assert.Equal(asset.Name, state.GetProperty("currentPageImage").GetString());
            Assert.Equal("image", asset.Value.GetProperty("type").GetString());
            Assert.Equal("png", asset.Value.GetProperty("format").GetString());
            var bytes = Convert.FromBase64String(
                asset.Value.GetProperty("data_base64").GetString()!
            );
            Assert.True(bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
            using var raster = SKBitmap.Decode(bytes);
            Assert.NotNull(raster);
            ClassifierRequests.Add(
                new(
                    raster.Width,
                    raster.Height,
                    raster.GetPixel(raster.Width / 2, raster.Height / 2),
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))
                )
            );
            var documentType = questions.GetProperty("documentType");
            Assert.Equal("choice", documentType.GetProperty("type").GetString());
            Assert.Contains(
                "English receiving",
                documentType.GetProperty("instructions").GetString()
            );
            Assert.Equal(
                ["receipt", "unknown"],
                documentType.GetProperty("criteria").EnumerateObject().Select(item => item.Name)
            );
            Assert.Equal(
                "noul",
                questions.GetProperty("startsDocument").GetProperty("type").GetString()
            );
            if (reply == "stalled-body")
                return new(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallAfterJsonPrefix(BodyReading)),
                };
            if (reply == "malformed-answers")
                return JsonReply(new { model = Model, answers = ResponseMarker });
            if (reply == "overloaded")
            {
                var failure = new HttpResponseMessage((HttpStatusCode)529);
                failure.Headers.TryAddWithoutValidation("retry-after-ms", "60000");
                return failure;
            }

            var choice =
                reply == "unpublished-label" ? "invoice"
                : ClassifierRequests.Count == 1 ? "receipt"
                : "unknown";
            return JsonReply(
                new
                {
                    model = reply == "wrong-resolved-model" ? "jev-1.13.0" : Model,
                    answers = new
                    {
                        documentType = new
                        {
                            type = "choice",
                            choice,
                            confidence = .98,
                            probabilities = new { receipt = .49, unknown = .51 },
                        },
                        startsDocument = new { type = "noul", noul = .01 },
                    },
                    usage = new { input_tokens = 120, output_tokens = 8 },
                    extra = ResponseMarker,
                }
            );
        }

        private static HttpResponseMessage JsonReply(object value) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(value),
                    Encoding.UTF8,
                    "application/json"
                ),
            };
    }

    private sealed class StallAfterJsonPrefix(TaskCompletionSource reading) : Stream
    {
        private static readonly byte[] Prefix = "{\"answers\":"u8.ToArray();
        private int offset;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken ct = default
        )
        {
            if (offset < Prefix.Length)
            {
                int length = Math.Min(Prefix.Length - offset, buffer.Length);
                Prefix.AsMemory(offset, length).CopyTo(buffer);
                offset += length;
                return length;
            }
            reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
