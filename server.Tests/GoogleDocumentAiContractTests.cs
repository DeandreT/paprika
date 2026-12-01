using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace paprika.Tests;

public sealed class GoogleDocumentAiContractTests : IDisposable
{
    internal const string ClassifierResource =
        "projects/paprika-fixture/locations/us/processors/0123456789abcdef/processorVersions/001a";
    internal const string SplitterResource =
        "projects/paprika-fixture/locations/eu/processors/fedcba9876543210/processorVersions/002b";
    internal const string ClassifierBinding = "classifier:" + ClassifierResource;
    internal const string SplitterBinding = "splitter:" + SplitterResource;
    internal const string ClassifierSetting = "paprika:GoogleDocumentAi:ClassifierProcessorVersion";
    internal const string SplitterSetting = "paprika:GoogleDocumentAi:SplitterProcessorVersion";
    internal const string Token = "fixture-google-bearer-secret";
    internal const string PrivateMarker = "fixture-private-diagnostic";
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "opencode",
        "paprika-document-ai-" + Guid.NewGuid().ToString("N")
    );

    [Theory]
    [InlineData("https://us-documentai.googleapis.com/v1/" + ClassifierResource)]
    [InlineData("projects/demo/locations/us/processors/processor")]
    [InlineData("projects/demo/locations/us/processors/processor/processorVersions/stable")]
    [InlineData("projects/demo/locations/us/processors/processor/processorVersions/rc")]
    [InlineData("projects/demo/locations/unknown/processors/processor/processorVersions/592a")]
    [InlineData(
        "projects/demo/locations/us/processors/processor/processorVersions/verse?key=secret"
    )]
    [InlineData("projects/demo/locations/us/processors/processor/processorVersions/a%2fb")]
    public void ChoicesRejectAliasesAndUnapprovedDestinations(string value)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ClassifierSetting] = value })
            .Build();
        Assert.Empty(GoogleDocumentAiProfile.Configured(config));
    }

    [Fact]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task WholeSourceRequestUsesVersionedRegionalRestAndOmittedPageZero()
    {
        var fixture = Prepare(true, 4);
        var handler = new Transport(
            """{"document":{"pages":[{"pageNumber":1},{"pageNumber":2},{"pageNumber":3},{"pageNumber":4}],"entities":[{"type":"POD","confidence":0.96,"pageAnchor":{"pageRefs":[{"page":3}]}},{"type":"packing-list","confidence":0.98,"pageAnchor":{"pageRefs":[{},{"page":"2"}]}}]}}"""
        );
        var auth = new FakeTokens();
        using var client = new HttpClient(handler);
        var groups = await Run(fixture, client, auth);

        Assert.Equal([new(1, 3, "packing_list", 0.98), new(4, 4, "pod", 0.96)], groups.ToArray());
        Assert.Equal(1, auth.Calls);
        AssertProcessRequest(fixture, handler, "eu", SplitterResource);
    }

    // Document AI v1 ProcessDocument proto at aa40d20bf5f2386cd39045bcefea48334017258d:
    // https://github.com/googleapis/googleapis/blob/aa40d20bf5f2386cd39045bcefea48334017258d/google/cloud/documentai/v1/document_processor_service.proto
    private static void AssertProcessRequest(
        Fixture fixture,
        Transport handler,
        string region,
        string version
    )
    {
        Assert.Equal(1, handler.Calls);
        Assert.Equal(
            new Uri($"https://{region}-documentai.googleapis.com/v1/{version}:process"),
            handler.Url
        );
        Assert.Equal("application/json", handler.MediaType);
        Assert.False(handler.Body.TryGetProperty("inlineDocument", out _));
        Assert.False(handler.Body.TryGetProperty("gcsDocument", out _));
        var raw = handler.Body.GetProperty("rawDocument");
        Assert.Equal("application/pdf", raw.GetProperty("mimeType").GetString());
        Assert.Equal(
            File.ReadAllBytes(fixture.Path),
            raw.GetProperty("content").GetBytesFromBase64()
        );
        Assert.Equal(
            "entities,pages.pageNumber",
            handler.Body.GetProperty("fieldMask").GetString()
        );
        Assert.True(handler.Body.GetProperty("skipHumanReview").GetBoolean());
    }

    [Theory]
    [InlineData("""{"type":"receipt","pageAnchor":{"pageRefs":[{},{"page":"2"}]}}""")]
    [InlineData(
        """{"type":"receipt","confidence":0.95,"pageAnchor":{"pageRefs":[{},{"page":"1"}]}}"""
    )]
    [InlineData(
        """{"type":"receipt","confidence":0.95,"pageAnchor":{"pageRefs":[{},{"page":"3"}]}}"""
    )]
    [InlineData(
        """{"type":"receipt","confidence":0.95,"pageAnchor":{"pageRefs":[{"page":null},{"page":"2"}]}}"""
    )]
    [InlineData(
        """{"type":"receipt","confidence":0.95,"pageAnchor":{"pageRefs":[{"page":"2"},{}]}}"""
    )]
    [InlineData(
        """{"type":"receipt","confidence":0.95,"pageAnchor":{"pageRefs":[{},{"page":"2"}]}},{"type":"pod","confidence":0.92,"pageAnchor":{"pageRefs":[{"page":"2"}]}}"""
    )]
    public async Task IncompleteOrAmbiguousSplitsKeepEveryPageInOneUnknownReviewGroup(
        string entities
    )
    {
        var fixture = Prepare(true, 3);
        using var client = new HttpClient(
            new Transport(
                $$$"""{"document":{"pages":[{"pageNumber":1},{"pageNumber":2},{"pageNumber":3}],"entities":[{{{entities}}}]}}"""
            )
        );
        var group = Assert.Single(await Run(fixture, client, new()));
        Assert.Equal((1, 3, "unknown"), (group.FirstPage, group.LastPage, group.Type));
        Assert.Contains("boundaries", group.ReviewReason);
    }

    [Fact]
    public async Task SplitterKeepsKnownCoverageWithUnknownTypeButRejectsMismatchedPageMembership()
    {
        const string entities = """
            [{"type":"unpublished_custom_label","confidence":0.9,"pageAnchor":{"pageRefs":[{}]}},
             {"type":"receipt","confidence":0.99,"pageAnchor":{"pageRefs":[{"page":"1"}]}}]
            """;
        var fixture = Prepare(true, 2);
        using var exact = new HttpClient(
            new Transport(
                $$$"""
                {"document":{"pages":[{"pageNumber":1},{"pageNumber":2}],"entities":{{{entities}}}
                }}
                """
            )
        );
        var groups = await Run(fixture, exact, new());
        Assert.Equal(["unknown", "receipt"], groups.Select(g => g.Type).ToArray());
        Assert.NotNull(groups[0].ReviewReason);

        using var misplaced = new HttpClient(
            new Transport(
                $$$"""
                {"document":{"pages":[{"pageNumber":2},{"pageNumber":1}],"entities":{{{entities}}}
                }}
                """
            )
        );
        var group = Assert.Single(await Run(fixture, misplaced, new()));
        Assert.Equal((1, 2, "unknown"), (group.FirstPage, group.LastPage, group.Type));
    }

    [Theory]
    [InlineData(
        """{"type":"pod","confidence":0.05},{"type":"receipt","confidence":0.91}""",
        "receipt"
    )]
    [InlineData(
        """{"type":"pod","confidence":0.89},{"type":"receipt","confidence":0.91}""",
        "unknown"
    )]
    [InlineData(
        """{"type":"unset","confidence":0.95},{"type":"receipt","confidence":0.75}""",
        "unknown"
    )]
    [InlineData("""{"type":"receipt"}""", "unknown")]
    public async Task ClassifierUsesTopUnambiguousTaxonomyLabelOnly(
        string entities,
        string expected
    )
    {
        var fixture = Prepare(false, 1);
        using var client = new HttpClient(
            new Transport(
                $$$"""{"document":{"pages":[{"pageNumber":1}],"entities":[{{{entities}}}]}}"""
            )
        );
        Assert.Equal(expected, Assert.Single(await Run(fixture, client, new())).Type);
    }

    [Fact]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task MultiPageClassificationDoesNotClaimBoundariesOrPerPageLabels()
    {
        var fixture = Prepare(false, 2);
        var handler = new Transport(
            """{"document":{"pages":[{"pageNumber":1},{"pageNumber":2}],"entities":[{"type":"receipt","confidence":0.96}]}}"""
        );
        using var client = new HttpClient(handler);
        var group = Assert.Single(await Run(fixture, client, new()));
        AssertProcessRequest(fixture, handler, "us", ClassifierResource);
        Assert.Equal(
            (1, 2, "unknown", 0d),
            (group.FirstPage, group.LastPage, group.Type, group.Confidence)
        );
        Assert.Contains("suggested 'receipt' for the entire source", group.ReviewReason);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TransientStatusStaysRetryableInTheDurableWorker(HttpStatusCode status)
    {
        var fixture = Prepare(false, 1);
        fixture.Store.Save(fixture.Packet);
        var transport = new Transport(PrivateMarker, status, retryAfter: "60");
        var token = new FakeTokens();
        using var client = new HttpClient(transport);
        var before = fixture.Store.Clock.GetUtcNow();
        var error = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            Run(fixture, client, token)
        );
        Assert.Equal(status, error.StatusCode);
        Assert.IsType<TransientWorkException>(Messaging.SafeFailure(error));
        Assert.DoesNotContain(PrivateMarker, error.ToString());
        var deferred = await Assert.ThrowsAsync<ProviderDeferredException>(() =>
            Run(fixture, client, token)
        );
        Assert.True(deferred.NotBefore >= before.AddSeconds(60));
        Assert.Equal(1, transport.Calls);
        Assert.Equal(1, token.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "HTTP 403")]
    [InlineData(HttpStatusCode.OK, "invalid processing response")]
    public async Task PermanentFailureIsDistinctFromAnUnknownPrediction(
        HttpStatusCode status,
        string message
    )
    {
        var fixture = Prepare(false, 1);
        using var client = new HttpClient(new Transport(PrivateMarker, status));
        var error = await Assert.ThrowsAsync<GoogleDocumentAiException>(() =>
            Run(fixture, client, new())
        );
        Assert.Contains(message, error.Message);
        Assert.DoesNotContain(PrivateMarker, error.ToString());
        Assert.DoesNotContain(Token, error.ToString());
    }

    [Fact]
    public async Task MissingAdcSurfacesASafeFailureBeforeProcessing()
    {
        var fixture = Prepare(false, 1);
        var transport = new Transport("{}");
        using var client = new HttpClient(transport);
        var auth = new FakeTokens(new InvalidOperationException(PrivateMarker));
        var error = await Assert.ThrowsAsync<GoogleDocumentAiException>(() =>
            Run(fixture, client, auth)
        );
        Assert.Contains("Application Default Credentials", error.Message);
        Assert.DoesNotContain(PrivateMarker, error.ToString());
        Assert.Equal(0, transport.Calls);
    }

    [Theory]
    [InlineData(".zip", 1)]
    [InlineData(".png", 1)]
    [InlineData(".pdf", 16)]
    public async Task SplitterDoesNotAuthorizeUnsupportedSources(string extension, int pages)
    {
        var fixture = Prepare(true, 0);
        fixture.Source.Extension = extension;
        fixture.Source.PageCount = pages;
        var transport = new Transport("{}");
        using var client = new HttpClient(transport);
        var auth = new FakeTokens();
        Assert.Equal("unknown", Assert.Single(await Run(fixture, client, auth)).Type);
        Assert.Equal(0, auth.Calls);
        Assert.Equal(0, transport.Calls);
    }

    [Theory]
    [InlineData("simulation", GoogleDocumentAiProfile.Id, false)]
    [InlineData("live", "gemini", false)]
    [InlineData("live", GoogleDocumentAiProfile.Id, true)]
    public async Task StaleOrUnselectedBindingDoesNotAuthorizeOrSend(
        string mode,
        string provider,
        bool revoke
    )
    {
        var fixture = Prepare(false, 1);
        fixture.Packet.Mode = mode;
        fixture.Packet.Workflow = fixture.Packet.Workflow! with { ProviderProfile = provider };
        if (revoke)
            fixture.Store.Configuration[ClassifierSetting] = null;
        var transport = new Transport("{}");
        using var client = new HttpClient(transport);
        var auth = new FakeTokens();
        await Assert.ThrowsAsync<GoogleDocumentAiException>(() => Run(fixture, client, auth));
        Assert.Equal(0, auth.Calls);
        Assert.Equal(0, transport.Calls);
    }

    private Fixture Prepare(bool splitter, int pages)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["paprika:DataDirectory"] = root,
                    [ClassifierSetting] = ClassifierResource,
                    [SplitterSetting] = SplitterResource,
                }
            )
            .Build();
        var store = new Store(config);
        var profile = Assert.Single(GoogleDocumentAiProfile.Configured(config), p =>
            p.IsSplitter == splitter
        );
        var packet = new Packet
        {
            Mode = "live",
            Workflow = WorkflowRegistry.Legacy("live") with
            {
                ProviderProfile = GoogleDocumentAiProfile.Id,
                Model = profile.Binding,
            },
        };
        var source = new Source { Extension = ".pdf", PageCount = pages };
        packet.Sources.Add(source);
        Directory.CreateDirectory(Path.Combine(store.Root, packet.Id));
        var path = store.SourcePath(packet, source);
        if (pages > 0)
            Pdfs.Synthetic(path, Enumerable.Repeat("FICTIONAL PAPERWORK", pages).ToArray());
        return new(store, packet, source, profile, path);
    }

    private static Task<IReadOnlyList<GoogleDocumentAiGroup>> Run(
        Fixture fixture,
        HttpClient client,
        FakeTokens tokens
    ) =>
        new GoogleDocumentAiClassifier(client, tokens).ClassifyAsync(
            fixture.Store,
            fixture.Packet,
            fixture.Source,
            fixture.Profile,
            CancellationToken.None
        );

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(root, "jobs.sqlite"),
                }.ToString()
            );
            SqliteConnection.ClearPool(connection);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record Fixture(
        Store Store,
        Packet Packet,
        Source Source,
        GoogleDocumentAiProfile Profile,
        string Path
    );

    internal sealed class FakeTokens(Exception? failure = null) : IGoogleDocumentAiTokenSource
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Task<(string AccessToken, string? QuotaProject)> GetAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            if (failure is not null)
                throw failure;
            return Task.FromResult<(string, string?)>((Token, "fixture-quota-project"));
        }
    }

    internal static void AssertAuthorization(HttpRequestMessage request)
    {
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(Token, request.Headers.Authorization?.Parameter);
        Assert.Equal(
            "fixture-quota-project",
            Assert.Single(request.Headers.GetValues("x-goog-user-project"))
        );
        Assert.False(request.Headers.Contains("x-goog-api-key"));
        Assert.Empty(request.RequestUri!.Query);
    }

    private sealed class Transport(
        string response,
        HttpStatusCode status = HttpStatusCode.OK,
        string? retryAfter = null
    ) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Uri? Url { get; private set; }
        public string? MediaType { get; private set; }
        public JsonElement Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            AssertAuthorization(request);
            Url = request.RequestUri;
            MediaType = request.Content?.Headers.ContentType?.MediaType;
            using var parsed = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            Body = parsed.RootElement.Clone();
            var reply = new HttpResponseMessage(status) { Content = new StringContent(response) };
            if (retryAfter is not null)
                reply.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return reply;
        }
    }
}
