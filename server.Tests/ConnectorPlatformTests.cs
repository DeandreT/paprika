using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class ConnectorPlatformTests : IDisposable
{
    private readonly ConnectorTestFixture fixture = new();

    public void Dispose() => fixture.Dispose();

    [Fact]
    public async Task ActualFolderIntakeDeduplicatesAndExportsAtomically()
    {
        var intake = Path.Combine(fixture.Root, "input");
        var output = Path.Combine(fixture.Root, "output");
        Directory.CreateDirectory(intake);
        Directory.CreateDirectory(output);
        Pdfs.Synthetic(Path.Combine(intake, "synthetic.pdf"), ["Synthetic BOL 123"]);
        fixture.SetConnector("input", "folderIntake", intake);
        fixture.SetConnector("output", "folderExport", output);
        var intakeService = new PacketIntake(
            fixture.Store,
            new LibreOfficePacketRenderer(new ConfigurationBuilder().Build()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PacketIntake>.Instance
        );
        var importer = new ConnectorIntake(fixture.Catalog, intakeService);
        var imported = Assert.Single(await importer.ImportAsync("input", new(), default));
        Assert.Equal("imported", imported.Status);
        var duplicate = Assert.Single(await importer.ImportAsync("input", new(), default));
        Assert.Equal("duplicate", duplicate.Status);
        Assert.Equal(imported.PacketId, duplicate.PacketId);
        var packet = fixture.Ready();
        var queued = fixture.Deliveries.Queue("output", new(packet.Id, packet.Revision));
        Assert.Equal(
            queued.Id,
            fixture.Deliveries.Queue("output", new(packet.Id, packet.Revision)).Id
        );
        Assert.True(await fixture.Deliveries.ProcessNextAsync(default));
        var delivered = Assert.Single(fixture.Deliveries.All());
        Assert.Equal("delivered", delivered.Status);
        Assert.True(delivered.TransportAcknowledged);
        Assert.Equal("pending", delivered.BusinessStatus);
        var exported = Assert.Single(Directory.GetFiles(output));
        Assert.EndsWith(".zip", exported);
        Assert.Equal(delivered.ContentHash, Pdfs.SourceHash(exported));
        var receipt = fixture.Deliveries.Receipt(
            delivered.Id,
            new("accepted", "external-receipt"),
            "operator"
        );
        Assert.Equal("accepted", receipt.BusinessStatus);
        Assert.Equal("operator", receipt.ReceiptRecordedBy);
        Assert.Throws<InvalidOperationException>(() =>
            fixture.Deliveries.Receipt(delivered.Id, new("rejected", "other"))
        );
    }

    [Fact]
    public async Task ActualHttpDeliveryRecoversAmbiguousCancellationWithSameKeyAndBytes()
    {
        using var cancel = new CancellationTokenSource();
        var keys = new ConcurrentBag<string>();
        var hashes = new ConcurrentBag<string>();
        var receiver = new ConcurrentDictionary<string, string>();
        var attempt = 0;
        await using var server = new ConnectorHttpDouble(async context =>
        {
            var key = context.Request.Headers["Idempotency-Key"]!;
            using var body = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(body);
            var hash = Convert
                .ToHexString(System.Security.Cryptography.SHA256.HashData(body.ToArray()))
                .ToLowerInvariant();
            keys.Add(key);
            hashes.Add(hash);
            receiver.TryAdd(key, hash);
            if (Interlocked.Increment(ref attempt) == 1)
            {
                cancel.Cancel();
                context.Response.Abort();
            }
            else
            {
                context.Response.StatusCode = 202;
            }
        });
        fixture.SetConnector("delivery", "httpDelivery", endpoint: server.Url);
        fixture.Config["paprika:Connectors:delivery:SupportsIdempotency"] = "True";
        var packet = fixture.Ready();
        var job = fixture.Deliveries.Queue("delivery", new(packet.Id, packet.Revision));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Deliveries.ProcessNextAsync(cancel.Token)
        );
        var recovered = new ConnectorDeliveryStore(
            fixture.Store,
            fixture.Catalog,
            fixture.References
        );
        Assert.Equal("queued", Assert.Single(recovered.All()).Status);
        Assert.True(await recovered.ProcessNextAsync(default));
        var result = Assert.Single(recovered.All());
        Assert.Equal("delivered", result.Status);
        Assert.True(result.TransportAcknowledged);
        Assert.Equal("pending", result.BusinessStatus);
        Assert.Single(receiver);
        Assert.Equal(2, keys.Count);
        Assert.All(keys, key => Assert.Equal(job.IdempotencyKey, key));
        Assert.All(hashes, hash => Assert.Equal(job.ContentHash, hash));
    }

    [Fact]
    public async Task ConnectorCasingReusesFrozenJobAndOutputAcrossRestart()
    {
        var output = Directory.CreateDirectory(Path.Combine(fixture.Root, "out")).FullName;
        fixture.SetConnector("output", "folderExport", output);
        var packet = fixture.Ready();
        var request = new ConnectorDeliveryRequest(packet.Id, packet.Revision);
        var original = fixture.Deliveries.Queue("Output", request);
        Assert.Equal("Output", original.ConnectorId);
        Assert.Equal(fixture.Catalog.BindingHash("Output"), original.ConnectorBindingHash);
        var reopened = new ConnectorDeliveryStore(
            fixture.Store,
            new ConnectorCatalog(fixture.Config),
            fixture.References
        );
        Assert.Equal(original, reopened.Queue("output", request));
        Assert.True(await reopened.ProcessNextAsync(default));
        var delivered = reopened.Queue("OUTPUT", request);
        Assert.Equal("delivered", delivered.Status);
        Assert.Equal(original.IdempotencyKey, delivered.IdempotencyKey);
        Assert.Equal(delivered, Assert.Single(reopened.All()));
        Assert.False(await reopened.ProcessNextAsync(default));
        Assert.Equal(
            original.IdempotencyKey + ".zip",
            Path.GetFileName(Assert.Single(Directory.GetFiles(output)))
        );
    }

    [Fact]
    public async Task AmbiguousLegacyDeliveryKeysBlockQueueDispatchAndRetry()
    {
        var output = Directory.CreateDirectory(Path.Combine(fixture.Root, "out")).FullName;
        fixture.SetConnector("out", "folderExport", output);
        var packet = fixture.Ready();
        var request = new ConnectorDeliveryRequest(packet.Id, packet.Revision);
        var first = fixture.Deliveries.Queue("out", request);
        using (var connection = fixture.Store.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO connector_jobs
                SELECT 'other', 'OUT', packet_id, revision,
                    json_set(json,'$.id','other','$.connectorId','OUT','$.idempotencyKey','paperwork-other','$.connectorBindingHash',$binding),
                    payload,next_at FROM connector_jobs WHERE id=$id
                """;
            command.Parameters.AddWithValue("$id", first.Id);
            command.Parameters.AddWithValue("$binding", fixture.Catalog.BindingHash("OUT"));
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var reopened = new ConnectorDeliveryStore(
            fixture.Store,
            fixture.Catalog,
            fixture.References
        );
        Assert.Throws<InvalidDataException>(() => reopened.Queue("out", request));
        Assert.True(await reopened.ProcessNextAsync(default));
        Assert.True(await reopened.ProcessNextAsync(default));
        Assert.Equal(2, reopened.All().Length);
        Assert.All(reopened.All(), job => Assert.Equal("failed", job.Status));
        Assert.Throws<InvalidDataException>(() => reopened.Retry(first.Id));
        Assert.Empty(Directory.GetFiles(output));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("\"true\"", true)]
    [InlineData("\"True\"", true)]
    [InlineData("false", false)]
    [InlineData("\"invalid\"", false)]
    public async Task JsonReceiverApprovalIsConsistentAtQueueAndDispatch(
        string value,
        bool approved
    )
    {
        var json = $$"""
            { "paprika:Connectors:receiver": {
                "Kind": "httpDelivery", "Endpoint": "https://receiver.example.invalid/delivery",
                "SupportsIdempotency": {{value}}
            } }
            """;
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var config = new ConfigurationBuilder().AddJsonStream(input).Build();
        var calls = 0;
        var catalog = new ConnectorCatalog(config, TimeProvider.System, () => new Handler(_ =>
            {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }));
        var deliveries = new ConnectorDeliveryStore(fixture.Store, catalog, fixture.References);
        var packet = fixture.Ready();
        var request = new ConnectorDeliveryRequest(packet.Id, packet.Revision);
        if (!approved)
        {
            Assert.Throws<InvalidDataException>(() => deliveries.Queue("receiver", request));
            Assert.Empty(deliveries.All());
            const string setting = "paprika:Connectors:receiver:SupportsIdempotency";
            var refused = config[setting];
            config[setting] = "true";
            deliveries.Queue("receiver", request);
            config[setting] = refused;
            Assert.True(await deliveries.ProcessNextAsync(default));
            Assert.Equal("failed", Assert.Single(deliveries.All()).Status);
            Assert.Equal(0, calls);
            return;
        }
        var job = deliveries.Queue("receiver", request);
        Assert.Equal(job, deliveries.Queue("Receiver", request));
        Assert.True(await deliveries.ProcessNextAsync(default));
        Assert.True(Assert.Single(deliveries.All()).TransportAcknowledged);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryBodyDeadlineReleasesWriterAndPreservesReplay(bool shutdown)
    {
        using var stopping = new CancellationTokenSource();
        var clock = new DeadlineClock();
        var attempts = new List<(string Key, string Hash)>();
        fixture.SetConnector(
            "receiver",
            "httpDelivery",
            endpoint: "https://receiver.example.invalid/"
        );
        var catalog = new ConnectorCatalog(fixture.Config, clock, () => new Handler(request =>
            {
                using var bytes = request.Content!.ReadAsStream();
                attempts.Add(
                    (
                        request.Headers.GetValues("Idempotency-Key").Single(),
                        Convert
                            .ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))
                            .ToLowerInvariant()
                    )
                );
                return attempts.Count == 1
                    ? SlowBody(shutdown ? stopping.Cancel : clock.Expire)
                    : new HttpResponseMessage(HttpStatusCode.Accepted);
            }));
        var deliveries = new ConnectorDeliveryStore(fixture.Store, catalog, fixture.References);
        var packet = fixture.Ready();
        var job = deliveries.Queue("receiver", new(packet.Id, packet.Revision));
        if (shutdown)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                deliveries.ProcessNextAsync(stopping.Token)
            );
        else
            Assert.True(await deliveries.ProcessNextAsync(stopping.Token));
        var pending = Assert.Single(deliveries.All());
        Assert.Equal("queued", pending.Status);
        Assert.False(pending.TransportAcknowledged);
        Assert.Equal(shutdown ? 0 : 1, pending.Attempts);
        if (shutdown)
            Assert.Equal(job, pending);
        else
            Assert.NotNull(pending.Error);

        // A separate writer can immediately advance the backoff without waiting in real time.
        using (var connection = fixture.Store.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandTimeout = 1;
            command.CommandText = "UPDATE connector_jobs SET next_at='' WHERE id=$id";
            command.Parameters.AddWithValue("$id", job.Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.True(await deliveries.ProcessNextAsync(default));
        var delivered = Assert.Single(deliveries.All());
        Assert.True(delivered.TransportAcknowledged);
        Assert.Equal("pending", delivered.BusinessStatus);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, attempt =>
            Assert.Equal((job.IdempotencyKey, job.ContentHash), attempt)
        );
    }

    [Fact]
    public async Task LookupDeadlineCoversBodyAfterSuccessfulHeaders()
    {
        var clock = new DeadlineClock();
        fixture.SetConnector("lookup", "httpLookup", endpoint: "https://lookup.example.invalid/");
        var catalog = new ConnectorCatalog(fixture.Config, clock, () =>
            new Handler(_ => SlowBody(clock.Expire))
        );
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            catalog.LookupAsync("lookup", "order", default)
        );
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
    }

    private static HttpResponseMessage SlowBody(Action interrupt) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream(interrupt)) };

    private sealed class InterruptedStream(Action interrupt) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            interrupt();
            Assert.True(cancellationToken.IsCancellationRequested);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(respond(request));
    }

    private sealed class DeadlineClock : TimeProvider
    {
        private Action? expire;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            Assert.Equal(TimeSpan.FromSeconds(20), dueTime);
            expire = () => callback(state);
            return new OneShotTimer();
        }

        public void Expire() =>
            (expire ?? throw new InvalidOperationException("No deadline scheduled."))();

        private sealed class OneShotTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) =>
                throw new NotSupportedException();

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ReviewChangeBeforeDispatchPreventsExternalSideEffect()
    {
        var output = Path.Combine(fixture.Root, "output");
        Directory.CreateDirectory(output);
        fixture.SetConnector("out", "folderExport", output);
        var packet = fixture.Ready();
        fixture.Deliveries.Queue("out", new(packet.Id, packet.Revision));
        packet.Revision++;
        packet.Status = "review";
        fixture.Store.Save(packet);
        await fixture.Deliveries.ProcessNextAsync(default);
        Assert.Empty(Directory.GetFiles(output));
        Assert.Equal("failed", Assert.Single(fixture.Deliveries.All()).Status);
    }

    [Fact]
    public void TestRunsAndReceiversWithoutIdempotencyAreRejected()
    {
        fixture.SetConnector("http", "httpDelivery", endpoint: "http://127.0.0.1:1/never");
        fixture.Config["paprika:Connectors:http:SupportsIdempotency"] = "false";
        var packet = fixture.Ready();
        Assert.Throws<InvalidDataException>(() =>
            fixture.Deliveries.Queue("http", new(packet.Id, packet.Revision))
        );
        var output = Path.Combine(fixture.Root, "output");
        Directory.CreateDirectory(output);
        fixture.SetConnector("out", "folderExport", output);
        packet.TestRun = true;
        fixture.Store.Save(packet);
        Assert.Throws<InvalidOperationException>(() =>
            fixture.Deliveries.Queue("out", new(packet.Id, packet.Revision))
        );
    }
}

internal sealed class ConnectorTestFixture : IDisposable
{
    public string Root { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp",
            "opencode",
            "connector-tests-" + Guid.NewGuid().ToString("N")
        );
    public IConfigurationRoot Config { get; }
    public Store Store { get; }
    public ConnectorCatalog Catalog { get; }
    public ReferenceService References { get; }
    public ConnectorDeliveryStore Deliveries { get; }

    public ConnectorTestFixture()
    {
        Config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    { "paprika:DataDirectory", Path.Combine(Root, "data") },
                }
            )
            .Build();
        Store = new(Config);
        Catalog = new(Config);
        References = new(Store, Catalog);
        Deliveries = new(Store, Catalog, References);
    }

    public void SetConnector(string id, string kind, string? root = null, string? endpoint = null)
    {
        Config[$"paprika:Connectors:{id}:Kind"] = kind;
        Config[$"paprika:Connectors:{id}:Root"] = root;
        Config[$"paprika:Connectors:{id}:Endpoint"] = endpoint;
        Config[$"paprika:Connectors:{id}:SupportsIdempotency"] = "true";
    }

    public Packet Ready(ReferencePolicy? policy = null)
    {
        var packet = Worker.Demo(Store);
        packet.Documents = Worker.Assemble(packet.Pages);
        packet.Documents = [packet.Documents[0]];
        packet.Pages = packet.Pages.Where(p => packet.Documents[0].PageIds.Contains(p.Id)).ToList();
        packet.Status = "approved";
        packet.Workflow = WorkflowRegistry.Legacy("simulation") with
        {
            Capabilities = policy is null ? null : new(Reference: policy),
            Hash = ReferencePolicies.Hash(new { policy }),
        };
        Store.Save(packet);
        return packet;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(Root))
            Directory.Delete(Root, true);
    }
}

internal sealed class ConnectorHttpDouble : IAsyncDisposable
{
    private readonly HttpListener listener = new();
    private readonly Task loop;
    public string Url { get; }

    public ConnectorHttpDouble(Func<HttpListenerContext, Task> handle)
    {
        var portListener = new TcpListener(IPAddress.Loopback, 0);
        portListener.Start();
        var port = ((IPEndPoint)portListener.LocalEndpoint).Port;
        portListener.Stop();
        Url = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(Url);
        listener.Start();
        loop = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    break;
                }
                try
                {
                    await handle(context);
                }
                catch (Exception ex)
                    when (ex is HttpListenerException or IOException or ObjectDisposedException) { }
                finally
                {
                    try
                    {
                        context.Response.Close();
                    }
                    catch (Exception ex)
                        when (ex
                                is ObjectDisposedException
                                    or InvalidOperationException
                                    or HttpListenerException
                        ) { }
                }
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        listener.Stop();
        listener.Close();
        await loop;
    }
}
