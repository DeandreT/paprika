using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace paprika.Tests;

public sealed class ProviderRetryTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "paprika-provider-retry-" + Guid.NewGuid().ToString("N")
    );

    [Theory]
    [InlineData("60", 60)]
    [InlineData("Mon, 30 Nov 2026 12:01:00 GMT", 60)]
    [InlineData("broken", null)]
    [InlineData("-3", null)]
    [InlineData("3.5", null)]
    [InlineData("Mon, 30 Nov 2026 11:59:59 GMT", null)]
    public void StandardHeaderIsAValidatedAbsoluteMinimum(string header, int? seconds)
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        using var reply = Reply(HttpStatusCode.TooManyRequests, header);
        Assert.Equal(
            seconds is { } wait ? now.AddSeconds(wait) : (DateTimeOffset?)null,
            ProviderRetry.ReadHint(reply.Headers, ProviderRoute.OpenAi, now).NotBefore
        );
    }

    [Fact]
    public void VeryLargeHintIsHeldAndTypeSafeMillisecondsDoNotApplyToOtherProviders()
    {
        var now = DateTimeOffset.UtcNow;
        using var large = Reply(HttpStatusCode.TooManyRequests, "999999999999999999999999999999");
        var overflow = ProviderRetry.ReadHint(large.Headers, ProviderRoute.OpenAi, now);
        Assert.True(overflow.RecoveryRequired);
        Assert.Null(overflow.NotBefore);
        using var last = Reply(HttpStatusCode.TooManyRequests, "1");
        var representable = ProviderRetry.ReadHint(
            last.Headers,
            ProviderRoute.OpenAi,
            DateTimeOffset.MaxValue.AddSeconds(-1)
        );
        Assert.False(representable.RecoveryRequired);
        Assert.Equal(DateTimeOffset.MaxValue, representable.NotBefore);
        using var reply = Reply(HttpStatusCode.TooManyRequests, "5");
        reply.Headers.TryAddWithoutValidation("retry-after-ms", "6500");
        Assert.Equal(
            now.AddMilliseconds(6500),
            ProviderRetry.ReadHint(reply.Headers, ProviderRoute.TypeSafe, now).NotBefore
        );
        Assert.Equal(
            now.AddSeconds(5),
            ProviderRetry.ReadHint(reply.Headers, ProviderRoute.Gemini, now).NotBefore
        );
    }

    [Fact]
    public void ExistingSentinelMigratesToRecoveryFlagWithoutChangingFiniteRows()
    {
        Directory.CreateDirectory(root);
        using (
            var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={Path.Combine(root, "jobs.sqlite")}"
            )
        )
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE provider_waits(packet_id TEXT PRIMARY KEY, not_before_utc_ticks INTEGER NOT NULL);
                INSERT INTO provider_waits VALUES('legacy-overflow',$overflow),('finite',$finite);
                """;
            cmd.Parameters.AddWithValue("$overflow", DateTimeOffset.MaxValue.UtcTicks);
            cmd.Parameters.AddWithValue("$finite", DateTimeOffset.UnixEpoch.UtcTicks);
            cmd.ExecuteNonQuery();
        }
        var store = new Store(Config());
        using var read = store.Open();
        Assert.Equal(
            new ProviderWait(RecoveryRequired: true),
            ProviderRetry.ReadWait(read, null, "legacy-overflow")
        );
        Assert.Equal(
            new ProviderWait(DateTimeOffset.UnixEpoch),
            ProviderRetry.ReadWait(read, null, "finite")
        );
    }

    [Theory]
    [InlineData("OpenAi", """{"error":{"code":"credit_balance_exhausted"}}""", null, false, true)]
    [InlineData(
        "OpenAi",
        """{"error":{"code":"organization_spend_limit_exceeded"}}""",
        null,
        false,
        true
    )]
    [InlineData(
        "OpenAi",
        """{"error":{"code":"project_spend_limit_exceeded"}}""",
        null,
        false,
        true
    )]
    [InlineData(
        "OpenAi",
        """{"error":{"code":"organization_usage_limit_exceeded"}}""",
        null,
        false,
        true
    )]
    [InlineData("OpenAi", """{"error":{"type":"insufficient_quota"}}""", null, false, true)]
    [InlineData(
        "OpenAi",
        """{"error":{"code":"slow_down","message":"insufficient_quota"}}""",
        null,
        true,
        false
    )]
    [InlineData("OpenAi", """{"error":{"code":"future_code"}}""", null, true, false)]
    [InlineData(
        "Claude",
        """{"error":{"details":{"error_code":"enforced_spend_limit_reached"}}}""",
        "true",
        false,
        true
    )]
    [InlineData("Claude", """{"error":{"type":"rate_limit_error"}}""", "false", false, false)]
    [InlineData("Claude", """{"error":{"type":"rate_limit_error"}}""", null, true, false)]
    [InlineData("TypeSafe", """{"error":{"code":"insufficient_quota"}}""", "false", true, false)]
    [InlineData("Gemini", """{"error":{"status":"RESOURCE_EXHAUSTED"}}""", null, true, false)]
    [InlineData("DocumentAi", """{"error":{"status":"RESOURCE_EXHAUSTED"}}""", null, true, false)]
    [InlineData("Custom", """{"error":{"code":"insufficient_quota"}}""", null, true, false)]
    public async Task RetryabilityUsesOnlyTheMatchingProviderSignal(
        string route,
        string body,
        string? retryDirective,
        bool retryable,
        bool quota
    )
    {
        using var reply = Reply(HttpStatusCode.TooManyRequests, "60", body);
        if (retryDirective is not null)
            reply.Headers.TryAddWithoutValidation("x-should-retry", retryDirective);
        var now = DateTimeOffset.UtcNow;
        var result = await ProviderRetry.ReadFailure(
            reply,
            Enum.Parse<ProviderRoute>(route),
            now,
            default
        );
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(quota, result.Quota);
        Assert.Equal(retryable ? now.AddSeconds(60) : (DateTimeOffset?)null, result.NotBefore);
        Assert.Null(result.InnerException);
        Assert.DoesNotContain("future_code", result.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderMinimumSurvivesRestartAndLeavesAnotherPacketRunnable(bool useDate)
    {
        var config = Config();
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var clock = new ManualClock(now);
        var store = new Store(config, clock: clock);
        var packet = DecisionsPacket(store);
        var transport = new Transport(request =>
        {
            Assert.Equal("/v1/decisions", request.RequestUri!.AbsolutePath);
            return Reply(
                HttpStatusCode.TooManyRequests,
                useDate ? now.AddSeconds(60).ToString("R", CultureInfo.InvariantCulture) : "60"
            );
        });
        using (
            var host = MessagingTestHost.Create(store, new(new Settings(config), store, transport))
        )
        {
            await host.StartAsync();
            Assert.Equal(now.AddSeconds(60), await ScheduledAt(store));
            Assert.Equal(now.AddSeconds(60), Wait(store, packet));
            await host.StopAsync();
        }
        // Force an early durable delivery from this fixture DB. The packet wait, not just the
        // envelope due time, must prevent another provider call and restore the schedule.
        using (var connection = store.Open())
        using (var update = connection.CreateCommand())
        {
            update.CommandText =
                "UPDATE wolverine_incoming_envelopes SET execution_time=$early WHERE status='Scheduled'";
            update.Parameters.AddWithValue(
                "$early",
                DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")
            );
            Assert.Equal(1, update.ExecuteNonQuery());
        }
        store = new Store(config, clock: clock);
        using (
            var host = MessagingTestHost.Create(store, new(new Settings(config), store, transport))
        )
        {
            await host.StartAsync();
            var offline = Worker.Demo(store);
            await Until(() => store.Get(offline.Id)!.Status == "review");
            Assert.Equal(now.AddSeconds(60), await ScheduledAt(store));
            Assert.Equal(1, transport.Calls);
            Assert.Equal(409, store.Retry(packet.Id).Code);
            await host.StopAsync();
        }
        transport.Dispose();
    }

    [Fact]
    public async Task PermanentQuotaStopsImmediatelyAndOperatorCanRetryAfterRepair()
    {
        var config = Config();
        var store = new Store(config);
        var packet = DecisionsPacket(store);
        var repaired = false;
        using var transport = new Transport(_ =>
            repaired
                ? Decision()
                : Reply(
                    HttpStatusCode.TooManyRequests,
                    "60",
                    """{"error":{"code":"insufficient_quota","message":"hidden-example-content"}}"""
                )
        );
        using var host = MessagingTestHost.Create(
            store,
            new(new Settings(config), store, transport)
        );
        await host.StartAsync();
        await Until(() => store.Get(packet.Id)!.Status == "failed");
        Assert.Equal(ProviderRetry.QuotaMessage, store.Get(packet.Id)!.Error);
        Assert.Null(Wait(store, packet));
        Assert.Equal(1, transport.Calls);
        repaired = true;
        Assert.Equal(200, store.Retry(packet.Id).Code);
        await Until(() => store.Get(packet.Id)!.Status == "review");
        Assert.Equal(2, transport.Calls);
        await host.StopAsync();
    }

    [Fact]
    public async Task TooLongDeadlineCannotBeBypassedByRetryOrReplay()
    {
        var config = Config();
        var store = new Store(config);
        var packet = DecisionsPacket(store);
        using var transport = new Transport(_ =>
            Reply(HttpStatusCode.ServiceUnavailable, "172800")
        );
        using var host = MessagingTestHost.Create(
            store,
            new(new Settings(config), store, transport)
        );
        await host.StartAsync();
        var messaging = host.Services.GetRequiredService<MessagingOperations>();
        await Until(() => messaging.Read(default).GetAwaiter().GetResult().DeadLetters.Length == 1);
        Assert.Contains("Retry is available", store.Get(packet.Id)!.Error);
        Assert.Equal(409, store.Retry(packet.Id).Code);
        var letter = Assert.Single((await messaging.Read(default)).DeadLetters);
        Assert.Equal(409, await messaging.Replay(Guid.Parse(letter.Id), default));
        Assert.Equal(
            409,
            await messaging.Replay(
                Guid.Parse(letter.Id),
                default,
                acknowledgeUnrepresentableDelay: true
            )
        );
        Assert.Equal(1, transport.Calls);
        await host.StopAsync();
    }

    [Fact]
    public async Task AzurePendingPollsDoNotSpendRetriesAndPollSameAcceptedOperation()
    {
        var config = Config(azure: true);
        var store = new Store(config);
        var packet = DecisionsPacket(store, useAzure: true);
        int polls = 0;
        const string operation = "https://ocr.example.test/analyzeResults/mock";
        using var transport = new Transport(
            request =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Contains("prebuilt-read:analyze", request.RequestUri!.AbsolutePath);
                    var accepted = Reply(HttpStatusCode.Accepted);
                    accepted.Headers.Add("Operation-Location", operation);
                    return accepted;
                }
                Assert.Equal(operation, request.RequestUri!.ToString());
                return Interlocked.Increment(ref polls) switch
                {
                    1 or 2 => Reply(HttpStatusCode.OK, body: """{"status":"running"}"""),
                    3 or 4 => Reply(HttpStatusCode.TooManyRequests, "2"),
                    _ => Reply(
                        HttpStatusCode.OK,
                        body: """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"SYNTHETIC INVOICE"}]}]}}"""
                    ),
                };
            },
            Decision
        );
        using var host = MessagingTestHost.Create(
            store,
            new(new Settings(config), store, transport)
        );
        await host.StartAsync();
        await Until(() => store.Get(packet.Id)!.Status == "review");
        Assert.Equal(5, polls);
        Assert.Equal(7, transport.Calls); // One submit, five polls, one Decisions call.
        Assert.Equal(operation, store.Get(packet.Id)!.Sources[0].OperationUrl);
        await host.StopAsync();
    }

    [Fact]
    public async Task LostAzurePollResponseKeepsTheTwoSecondFloorAndNeverResubmits()
    {
        const string operation = "https://ocr.example.test/analyzeResults/accepted";
        var config = Config(azure: true);
        var store = new Store(config);
        var packet = DecisionsPacket(store, useAzure: true, acceptedOperation: operation);
        var requests = new List<DateTimeOffset>();
        using var transport = new Transport(
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(operation, request.RequestUri!.ToString());
                requests.Add(DateTimeOffset.UtcNow);
                if (requests.Count == 1)
                {
                    Assert.True(store.Get(packet.Id)!.Sources[0].AzureNextPollAt > requests[0]);
                    throw new HttpRequestException("Synthetic reset before headers");
                }
                return AzureSucceeded();
            },
            Decision
        );
        using var host = MessagingTestHost.Create(
            store,
            new(new Settings(config), store, transport)
        );
        await host.StartAsync();
        await Until(() => store.Get(packet.Id)!.Status == "review");
        Assert.Equal(2, requests.Count);
        Assert.True(requests[1] - requests[0] >= TimeSpan.FromSeconds(2));
        Assert.Equal(3, transport.Calls); // Two GETs, one Decisions request, no new Analyze POST.
        await host.StopAsync();
    }

    [Fact]
    public async Task AdministratorReplayAcknowledgesOnlyOverflowAndKeepsAnIndependentFiniteWait()
    {
        const string operation = "https://ocr.example.test/analyzeResults/accepted";
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var config = Config(azure: true);
        var repaired = false;
        using var transport = new Transport(
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(operation, request.RequestUri!.ToString());
                return repaired
                    ? AzureSucceeded()
                    : Reply(HttpStatusCode.ServiceUnavailable, "999999999999999999999");
            },
            Decision
        );
        using var baseApp = new WebApplicationFactory<Program>();
        using var app = baseApp.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(
                (_, configuration) => configuration.AddInMemoryCollection(config.AsEnumerable())
            );
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services
                    .AddHttpClient("providers")
                    .ConfigurePrimaryHttpMessageHandler(() => transport);
            });
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        var store = app.Services.GetRequiredService<Store>();
        var messaging = app.Services.GetRequiredService<MessagingOperations>();
        var packet = DecisionsPacket(store, useAzure: true, acceptedOperation: operation);
        await Until(() => messaging.Read(default).GetAwaiter().GetResult().DeadLetters.Length == 1);
        var dead = Assert.Single((await messaging.Read(default)).DeadLetters);
        var retry = $"/api/packets/{packet.Id}/retry";
        var replay = $"/api/messaging/deadletters/{dead.Id}/replay";
        var acknowledged = replay + "?acknowledgeUnrepresentableDelay=true";
        Assert.Contains("administrator dead-letter replay", store.Get(packet.Id)!.Error);
        Assert.Equal(operation, store.Get(packet.Id)!.Sources[0].OperationUrl);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(retry, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(replay, null)).StatusCode);

        // The server can know a finite wait as well as the overflow, e.g. a separate in-flight call.
        var finite = clock.GetUtcNow().AddSeconds(60);
        store.SaveProviderWait(packet.Id, new(finite));
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await client.PostAsync(acknowledged, null)).StatusCode
        );
        Assert.Equal(finite, Wait(store, packet));
        Assert.Equal(1, transport.Calls);
        repaired = true;
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(acknowledged, null)).StatusCode);
        await Until(() => store.Get(packet.Id)!.Status == "review");
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await client.PostAsync(acknowledged, null)).StatusCode
        );
        Assert.Equal(3, transport.Calls);
        Assert.Equal(operation, store.Get(packet.Id)!.Sources[0].OperationUrl);
    }

    private IConfiguration Config(bool azure = false) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["paprika:DataDirectory"] = root,
                    ["paprika:Operations:Mode"] = "local",
                    ["paprika:OpenAiApiKey"] = "mock-key",
                    ["paprika:OpenAiBaseUrl"] = "https://mock.example.test/v1",
                    ["paprika:AzureEndpoint"] = azure ? "https://ocr.example.test" : null,
                    ["paprika:AzureKey"] = azure ? "mock-azure-key" : null,
                }
            )
            .Build();

    private static Packet DecisionsPacket(
        Store store,
        bool useAzure = false,
        string? acceptedOperation = null
    )
    {
        var packet = new Packet
        {
            Mode = "live",
            Workflow = WorkflowRegistry.Legacy("live", "gpt-6-luna"),
        };
        var source = new Source
        {
            Extension = ".pdf",
            PageCount = 1,
            OperationUrl = acceptedOperation,
        };
        var path = store.SourcePath(packet, source);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Pdfs.Synthetic(path, ["SYNTHETIC INVOICE"]);
        source.Sha256 = Pdfs.SourceHash(path);
        if (!useAzure)
            source.OcrJson = """{"openAi":["SYNTHETIC INVOICE"]}""";
        packet.Sources.Add(source);
        Assert.Equal(200, store.Accept(packet, null).Code);
        return packet;
    }

    private static HttpResponseMessage Reply(
        HttpStatusCode status,
        string? hint = null,
        string body = ""
    )
    {
        var reply = new HttpResponseMessage(status) { Content = new StringContent(body) };
        if (hint is not null)
            reply.Headers.TryAddWithoutValidation("Retry-After", hint);
        return reply;
    }

    private static HttpResponseMessage Decision() =>
        Reply(
            HttpStatusCode.OK,
            body: """{"model":"gpt-6-luna","answers":[{"name":"documentType","type":"choice","choice":"invoice","confidence":0.9},{"name":"startsDocument","type":"predicate","probability":1}]}"""
        );

    private static HttpResponseMessage AzureSucceeded() =>
        Reply(
            HttpStatusCode.OK,
            body: """{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"SYNTHETIC INVOICE"}]}]}}"""
        );

    private static DateTimeOffset? Wait(Store store, Packet packet)
    {
        using var c = store.Open();
        return ProviderRetry.ReadWait(c, null, packet.Id).NotBefore;
    }

    private static async Task<DateTimeOffset?> ScheduledAt(Store store)
    {
        DateTimeOffset? result = null;
        await Until(() =>
        {
            using var c = store.Open();
            using var q = c.CreateCommand();
            q.CommandText =
                "SELECT execution_time FROM wolverine_incoming_envelopes WHERE received_at='local://processing/' AND status='Scheduled'";
            if (
                q.ExecuteScalar() is not string persisted
                || !DateTimeOffset.TryParse(
                    persisted,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var due
                )
                || due <= DateTimeOffset.UtcNow
            )
                return false;
            result = due;
            return true;
        });
        return result;
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (!condition())
            await Task.Delay(40, timeout.Token);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private long utcTicks = now.UtcTicks;

        public override DateTimeOffset GetUtcNow() =>
            new(Interlocked.Read(ref utcTicks), TimeSpan.Zero);

        internal void Advance(TimeSpan time) => Interlocked.Add(ref utcTicks, time.Ticks);
    }

    private sealed class Transport(
        Func<HttpRequestMessage, HttpResponseMessage> reply,
        Func<HttpResponseMessage>? decisions = null
    ) : HttpMessageHandler, IHttpClientFactory
    {
        private int calls;
        internal int Calls => Volatile.Read(ref calls);

        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(
                decisions is not null && request.RequestUri!.AbsolutePath == "/v1/decisions"
                    ? decisions()
                    : reply(request)
            );
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }
}
