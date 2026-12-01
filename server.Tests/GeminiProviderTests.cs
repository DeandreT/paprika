using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Xunit;

namespace paprika.Tests;

public sealed class GeminiProviderTests
{
    private const string ReaderKey = "gemini-fake-reader-key";
    private const string ClassifierKey = "gemini-fake-classifier-key";
    private const string PrivateMarker = "gemini-private-response-marker";
    private const string WorkflowId = "gemini-wire";
    private const string Transcription =
        "WAREHOUSE RECEIPT\nSHIPMENT ID: 000047\nSIGNED: [illegible]";

    [Theory]
    [InlineData("gemini-4-hydrogen", "gemini-4-neon")]
    [InlineData("gemini-4-neon", "gemini-4-carbon")]
    [InlineData("gemini-4-carbon", "gemini-4-argon")]
    [InlineData("gemini-4-argon", "gemini-4-hydrogen")]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task PinnedReaderSendsImageAndClassifiesItsExactTextSeparately(
        string readerModel,
        string classifierModel
    )
    {
        await using var app = new App(readerModel, classifierModel);
        using var client = app.Api();
        await Publish(client, readerModel, classifierModel);
        var accepted = await Upload(client, ("receipt.png", Image()));
        var finished = await Finished(client, accepted.Id);
        Assert.Null(app.Transport.Failure);
        Assert.Equal("review", finished.Status);
        Assert.Equal("gemini", finished.Workflow.PageReader);
        Assert.Equal(readerModel, finished.Workflow.PageReaderModel);
        Assert.Equal("gemini", finished.Workflow.ProviderProfile);
        Assert.Equal(classifierModel, finished.Workflow.Model);
        var page = Assert.Single(finished.Pages);
        Assert.Equal(Assert.Single(accepted.ReviewSources).Id, page.SourceId);
        Assert.Equal(1, page.PageNumber);
        Assert.Equal(Transcription, page.Text);
        Assert.Equal("receipt", page.PredictedType);
        Assert.Equal(1, page.StartProbability);
        var document = Assert.Single(finished.Documents);
        Assert.Equal(page.Id, Assert.Single(document.PageIds));
        Assert.Empty(document.BusinessReference);
        Assert.Equal("000047", Assert.Single(finished.IdentifierCandidates).Value);
        Assert.Equal(new[] { (true, readerModel), (false, classifierModel) }, app.Transport.Calls);
    }

    [Fact]
    public async Task ClassifierContextStaysWithinSourceAndUnknownGoesToReview()
    {
        const string model = "gemini-4-hydrogen";
        await using var app = new App(model, model);
        app.Transport.SelectClassifierReply = (number, _) =>
            number switch
            {
                1 => """{"documentType":"receipt","boundary":"start"}""",
                2 => """{"documentType":"receipt","boundary":"continuation"}""",
                _ => """{"documentType":"unknown","boundary":"uncertain"}""",
            };
        using var client = app.Api();
        await Publish(client, model, model);
        var accepted = await Upload(client, ("two-pages.pdf", ScanPdf()), ("receipt.png", Image()));
        var finished = await Finished(client, accepted.Id);
        Assert.Null(app.Transport.Failure);
        Assert.Equal("review", finished.Status);
        Assert.Equal(new[] { 1, 2, 1 }, finished.Pages.Select(p => p.PageNumber));
        Assert.Equal(new[] { "", Transcription, "" }, app.Transport.PreviousTexts);
        Assert.Equal(new[] { 1d, 0d, 1d }, finished.Pages.Select(p => p.StartProbability));
        Assert.Equal(new[] { "receipt", "unknown" }, finished.Documents.Select(d => d.Type));
        Assert.Equal(finished.Pages.Take(2).Select(p => p.Id), finished.Documents[0].PageIds);
        Assert.Contains("Uncertain document type.", finished.Pages[2].ReviewReasons);
        Assert.Equal(
            new[] { true, true, true, false, false, false },
            app.Transport.Calls.Select(call => call.Reader)
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task OptionalRoleAndOpaqueVersionDoNotChangeTheRequestedModel(string? role)
    {
        const string model = "gemini-4-hydrogen";
        await using var app = new App(model, model);
        app.Transport.ResponseRole = role;
        app.Transport.ResponseModelVersion = "gemini-4-hydrogen-serving-canary";
        using var client = app.Api();
        await Publish(client, model, model);
        var accepted = await Upload(client, ("receipt.png", Image()));
        var finished = await Finished(client, accepted.Id);
        Assert.Null(app.Transport.Failure);
        Assert.Equal("review", finished.Status);
        Assert.Equal(model, finished.Workflow.PageReaderModel);
        Assert.Equal(model, finished.Workflow.Model);
        Assert.Equal(model, finished.Processing?.Model);
        Assert.Equal(Transcription, Assert.Single(finished.Pages).Text);
        Assert.Equal("receipt", Assert.Single(finished.Documents).Type);
        Assert.Equal(new[] { (true, model), (false, model) }, app.Transport.Calls);
    }

    [Theory]
    [InlineData("malformed", "invalid or unsupported response")]
    [InlineData("missing", "invalid or unsupported response")]
    [InlineData("ambiguous", "invalid or unsupported response")]
    [InlineData("tool-call", "invalid or unsupported response")]
    [InlineData("truncated", "truncated")]
    [InlineData("blocked-prompt", "blocked")]
    [InlineData("blocked-output", "blocked")]
    [InlineData("oversized", "invalid or unsupported response")]
    [InlineData("duplicate-fields", "invalid or unsupported response")]
    [InlineData("wrong-role", "invalid or unsupported response")]
    [InlineData("invalid-role-kind", "invalid or unsupported response")]
    [InlineData("no-usable-answer", "invalid or unsupported response")]
    public async Task ReaderRejectsUnusableResponsesWithoutSavingOrLeakingThem(
        string response,
        string expected
    )
    {
        const string model = "gemini-4-hydrogen";
        await using var app = new App(model, null);
        app.Transport.ReaderFault = response;
        using var client = app.Api();
        await Publish(client, model, null);
        var accepted = await Upload(client, ("receipt.png", Image()));
        var failed = await Finished(client, accepted.Id);
        Assert.Null(app.Transport.Failure);
        Assert.Equal("failed", failed.Status);
        Assert.Contains(expected, failed.Error);
        Assert.Empty(failed.Pages);
        Assert.Empty(failed.Documents);
        Assert.Equal((true, model), Assert.Single(app.Transport.Calls));
    }

    [Fact]
    public async Task InvalidClassifierLabelKeepsTheReadCheckpointForRetry()
    {
        const string model = "gemini-4-hydrogen";
        await using var app = new App(model, model);
        app.Transport.SelectClassifierReply = (number, _) =>
            number == 1
                ? """{"documentType":"unknown-provider-label","boundary":"start"}"""
                : """{"documentType":"receipt","boundary":"start"}""";
        using var client = app.Api();
        await Publish(client, model, model);
        var accepted = await Upload(client, ("receipt.png", Image()));
        var failed = await Finished(client, accepted.Id);
        Assert.Null(app.Transport.Failure);
        Assert.Equal("failed", failed.Status);
        var checkpoint = Assert.Single(failed.Pages);
        Assert.Equal(Transcription, checkpoint.Text);
        Assert.Empty(failed.Documents);
        Assert.DoesNotContain("unknown-provider-label", failed.Error);

        using var retry = await client.PostAsync($"/api/packets/{accepted.Id}/retry", null);
        retry.EnsureSuccessStatusCode();
        var finished = await Finished(client, accepted.Id);
        Assert.Null(app.Transport.Failure);
        Assert.Equal("review", finished.Status);
        Assert.Equal(checkpoint.Id, Assert.Single(finished.Pages).Id);
        Assert.Equal(new[] { true, false, false }, app.Transport.Calls.Select(call => call.Reader));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.PaymentRequired, false)]
    public async Task GoogleStatusDeterminesWhetherTheDurableWorkerRetries(
        HttpStatusCode status,
        bool retry
    )
    {
        const string model = "gemini-4-hydrogen";
        await using var app = new App(model, model);
        app.Transport.ClassifierTransientStatus = status;
        using var client = app.Api();
        await Publish(client, model, model);
        var accepted = await Upload(client, ("receipt.png", Image()));
        var finished = await Finished(client, accepted.Id);
        Assert.Null(app.Transport.Failure);
        if (!retry)
        {
            Assert.Equal("failed", finished.Status);
            Assert.Equal(ProviderRetry.QuotaMessage, finished.Error);
            Assert.Equal(new[] { true, false }, app.Transport.Calls.Select(call => call.Reader));
            return;
        }
        Assert.Equal("review", finished.Status);
        Assert.Equal("receipt", Assert.Single(finished.Documents).Type);
        Assert.Equal(new[] { true, false, false }, app.Transport.Calls.Select(call => call.Reader));
    }

    private static byte[] ScanPdf()
    {
        using var doc = new PdfSharp.Pdf.PdfDocument();
        using var input = new MemoryStream(Image());
        using var image = PdfSharp.Drawing.XImage.FromStream(input);
        for (int i = 0; i < 2; i++)
        {
            var page = doc.AddPage();
            using var canvas = PdfSharp.Drawing.XGraphics.FromPdfPage(page);
            canvas.DrawImage(image, 10, 20, 490, 200);
        }
        using var output = new MemoryStream();
        doc.Save(output, false);
        return output.ToArray();
    }

    private static async Task Publish(
        HttpClient client,
        string readerModel,
        string? classifierModel
    )
    {
        using var created = await client.PostAsJsonAsync(
            "/api/workflows/catalog",
            new CreateCatalogRequest(
                "workflow",
                WorkflowId,
                "Gemini wire fixture",
                "",
                Workflow: new(
                    new("logistics", 1),
                    "live",
                    classifierModel is null ? "local" : "gemini",
                    classifierModel ?? Simulation.Model,
                    "Keep source boundaries.",
                    new("classifier"),
                    ["shipment"],
                    [],
                    PageReader: "gemini",
                    PageReaderModel: readerModel
                )
            )
        );
        var draft = await Read<CatalogEntry>(created);
        using var published = await client.PostAsJsonAsync(
            $"/api/workflows/catalog/workflow/{WorkflowId}/1/publish",
            new CatalogRevisionRequest(draft.Revision)
        );
        Assert.Equal("published", (await Read<CatalogEntry>(published)).Status);
    }

    private static async Task<PacketResponse> Upload(
        HttpClient client,
        params (string Name, byte[] Bytes)[] files
    )
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(WorkflowId), "workflowId");
        form.Add(new StringContent("1"), "workflowVersion");
        foreach (var (name, bytes) in files)
            form.Add(new ByteArrayContent(bytes), "files", name);
        using var response = await client.PostAsync("/api/packets", form);
        return await Read<PacketResponse>(response);
    }

    private static async Task<PacketResponse> Finished(HttpClient client, string packetId)
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            using var response = await client.GetAsync($"/api/packets/{packetId}", ct.Token);
            var packet = await Read<PacketResponse>(response);
            if (packet.Status is "review" or "failed" or "approved")
                return packet;
            await Task.Delay(50, ct.Token);
        }
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
        Assert.DoesNotContain(ReaderKey, text);
        Assert.DoesNotContain(ClassifierKey, text);
        Assert.DoesNotContain(PrivateMarker, text);
        return JsonSerializer.Deserialize<T>(text, Contract.Json)!;
    }

    private static byte[] Image()
    {
        using var resource = typeof(GeminiProviderTests).Assembly.GetManifestResourceStream(
            "local-paperwork/receipt.png"
        )!;
        using var copy = new MemoryStream();
        resource.CopyTo(copy);
        return copy.ToArray();
    }

    private sealed class App(string readerModel, string? classifierModel)
        : WebApplicationFactory<Program>
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "opencode",
            "paprika-gemini-" + Guid.NewGuid().ToString("N")
        );
        public GeminiDouble Transport { get; } = new(readerModel, classifierModel);

        public HttpClient Api()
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
                            ["paprika:DataDirectory"] = root,
                            ["paprika:Mode"] = "simulation",
                            ["paprika:Gemini:ApiKey"] = "",
                            ["GEMINI_API_KEY"] = "",
                            ["paprika:Gemini:ReaderApiKey"] = ReaderKey,
                            ["paprika:Gemini:ClassifierApiKey"] = classifierModel is null
                                ? ""
                                : ClassifierKey,
                        }
                    )
            );
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(Transport);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private sealed class GeminiDouble(string readerModel, string? classifierModel)
        : HttpMessageHandler,
            IHttpClientFactory
    {
        private const string Api = "https://generativelanguage.googleapis.com/v1beta/models/";
        private int classifierCalls;
        public ConcurrentQueue<(bool Reader, string Model)> Calls { get; } = new();
        public ConcurrentQueue<string> PreviousTexts { get; } = new();
        public string? ReaderFault { get; set; }
        public string? ResponseRole { get; set; } = "model";
        public string? ResponseModelVersion { get; set; }
        public HttpStatusCode? ClassifierTransientStatus { get; set; }
        public Func<int, JsonElement, string> SelectClassifierReply { get; set; } =
            (_, _) => """{"documentType":"receipt","boundary":"start"}""";
        public Exception? Failure { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("providers", name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            try
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Null(request.Headers.Authorization);
                Assert.Empty(request.RequestUri!.Query);
                Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
                using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                var root = json.RootElement;
                Assert.False(root.GetProperty("store").GetBoolean());
                Assert.False(root.TryGetProperty("tools", out _));
                var generation = root.GetProperty("generationConfig");
                Assert.Equal(1, generation.GetProperty("candidateCount").GetInt32());
                var thinking = generation.GetProperty("thinkingConfig");
                Assert.Equal("low", thinking.GetProperty("thinkingLevel").GetString());
                Assert.False(thinking.GetProperty("includeThoughts").GetBoolean());
                var format = generation.GetProperty("responseFormat").GetProperty("text");
                Assert.Equal("APPLICATION_JSON", format.GetProperty("mimeType").GetString());
                var schema = format.GetProperty("schema");
                Assert.Equal("object", schema.GetProperty("type").GetString());
                Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
                var instructions = Assert
                    .Single(
                        root.GetProperty("systemInstruction").GetProperty("parts").EnumerateArray()
                    )
                    .GetProperty("text")
                    .GetString();
                var content = Assert.Single(root.GetProperty("contents").EnumerateArray());
                Assert.Equal("user", content.GetProperty("role").GetString());
                var part = Assert.Single(content.GetProperty("parts").EnumerateArray());
                var isReader = part.TryGetProperty("inlineData", out var image);
                var model = isReader ? readerModel : classifierModel!;
                // Generative Language API Discovery v1beta and the direct GenerateContent examples.
                // https://generativelanguage.googleapis.com/$discovery/rest?version=v1beta
                // https://aistudio.google.com/docs/structured-output?generate-content=true
                ProviderRequestContracts.JsonPost(
                    request,
                    $"/v1beta/models/{model}:generateContent"
                );
                Assert.Equal(Api + model + ":generateContent", request.RequestUri.AbsoluteUri);
                Assert.Equal(
                    isReader ? ReaderKey : ClassifierKey,
                    Assert.Single(request.Headers.GetValues("x-goog-api-key"))
                );
                Calls.Enqueue((isReader, model));
                var required = schema
                    .GetProperty("required")
                    .EnumerateArray()
                    .Select(field => field.GetString());
                if (isReader)
                {
                    Assert.Equal(new[] { "status", "text" }, required);
                    Assert.Equal(
                        ["transcribed", "no_text", "unreadable"],
                        schema
                            .GetProperty("properties")
                            .GetProperty("status")
                            .GetProperty("enum")
                            .EnumerateArray()
                            .Select(value => value.GetString())
                    );
                    Assert.Equal(8192, generation.GetProperty("maxOutputTokens").GetInt32());
                    Assert.Contains("leading zeros", instructions);
                    Assert.False(part.TryGetProperty("text", out _));
                    Assert.Equal("image/jpeg", image.GetProperty("mimeType").GetString());
                    var bytes = Convert.FromBase64String(image.GetProperty("data").GetString()!);
                    Assert.True(bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 }));
                    using var bitmap = SKBitmap.Decode(bytes);
                    Assert.NotNull(bitmap);
                    Assert.InRange(bitmap.Width, 300, 2200);
                    Assert.InRange(bitmap.Height, 200, 2200);
                    return ReaderResponse(model);
                }

                Assert.NotNull(classifierModel);
                Assert.Equal(new[] { "documentType", "boundary" }, required);
                Assert.Equal(
                    ["start", "continuation", "uncertain"],
                    schema
                        .GetProperty("properties")
                        .GetProperty("boundary")
                        .GetProperty("enum")
                        .EnumerateArray()
                        .Select(value => value.GetString())
                );
                Assert.Equal(4096, generation.GetProperty("maxOutputTokens").GetInt32());
                Assert.Contains("Keep source boundaries.", instructions);
                Assert.DoesNotContain("000047", instructions);
                Assert.Equal(
                    Contract.Types.Order(StringComparer.Ordinal),
                    schema
                        .GetProperty("properties")
                        .GetProperty("documentType")
                        .GetProperty("enum")
                        .EnumerateArray()
                        .Select(label => label.GetString())
                        .Order(StringComparer.Ordinal)
                );
                using var state = JsonDocument.Parse(part.GetProperty("text").GetString()!);
                Assert.Equal(
                    Transcription,
                    state.RootElement.GetProperty("currentPage").GetString()
                );
                var previous = state.RootElement.GetProperty("previousPage").GetString()!;
                Assert.Equal(
                    previous.Length == 0,
                    state.RootElement.GetProperty("firstPageOfSource").GetBoolean()
                );
                PreviousTexts.Enqueue(previous);
                var number = ++classifierCalls;
                if (number == 1 && ClassifierTransientStatus is { } status)
                {
                    var response = new HttpResponseMessage(status)
                    {
                        Content = new StringContent(PrivateMarker),
                    };
                    response.Headers.TryAddWithoutValidation("Retry-After", "2");
                    return response;
                }
                return Reply(model, Candidate(SelectClassifierReply(number, state.RootElement)));
            }
            catch (Exception ex)
            {
                Failure = ex;
                throw;
            }
        }

        private HttpResponseMessage ReaderResponse(string model)
        {
            var data = JsonSerializer.Serialize(
                new { status = "transcribed", text = Transcription }
            );
            return ReaderFault switch
            {
                null => Reply(model, Candidate(data)),
                "malformed" => Reply(model, Candidate(PrivateMarker)),
                "missing" => Reply(model),
                "ambiguous" => Reply(model, Candidate(data), Candidate(data)),
                "tool-call" => Reply(
                    model,
                    new
                    {
                        finishReason = "STOP",
                        content = new
                        {
                            role = "model",
                            parts = new[] { new { functionCall = new { name = PrivateMarker } } },
                        },
                    }
                ),
                "truncated" => Reply(model, Candidate(data, "MAX_TOKENS")),
                "blocked-prompt" => Json(
                    new
                    {
                        promptFeedback = new
                        {
                            blockReason = "SAFETY",
                            blockReasonMessage = PrivateMarker,
                        },
                    }
                ),
                "blocked-output" => Reply(model, Candidate(data, "SAFETY")),
                "oversized" => Reply(model, Candidate(PrivateMarker + new string('x', 600 * 1024))),
                "duplicate-fields" => Reply(
                    model,
                    Candidate("""{"status":"transcribed","text":"pass","text":"duplicate"}""")
                ),
                "wrong-role" => Reply(
                    model,
                    new
                    {
                        finishReason = "STOP",
                        content = new { role = "user", parts = new[] { new { text = data } } },
                    }
                ),
                "invalid-role-kind" => Reply(
                    model,
                    new
                    {
                        finishReason = "STOP",
                        content = new { role = 1, parts = new[] { new { text = data } } },
                    }
                ),
                "no-usable-answer" => Reply(
                    model,
                    new
                    {
                        finishReason = "STOP",
                        content = new
                        {
                            role = "model",
                            parts = new[] { new { thought = true, text = PrivateMarker } },
                        },
                    }
                ),
                _ => throw new InvalidOperationException("Unexpected fixture setting."),
            };
        }

        private object Candidate(string value, string finishReason = "STOP")
        {
            var content = new Dictionary<string, object>
            {
                ["parts"] = new object[]
                {
                    new { thought = true, text = PrivateMarker },
                    new { text = value[..(value.Length / 2)] },
                    new { text = value[(value.Length / 2)..] },
                },
            };
            if (ResponseRole is not null)
                content["role"] = ResponseRole;
            return new
            {
                finishReason,
                finishMessage = PrivateMarker,
                content,
            };
        }

        private HttpResponseMessage Reply(string model, params object[] candidates) =>
            Json(new { modelVersion = ResponseModelVersion ?? model, candidates });

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(body),
                    Encoding.UTF8,
                    "application/json"
                ),
            };
    }
}
