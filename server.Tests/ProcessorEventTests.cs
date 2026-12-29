using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace paprika.Tests;

public sealed class ProcessorEventTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Receiver(params int[] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public HashSet<string> Accepted { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadAsStringAsync(ct);
            var item = JsonSerializer.Deserialize<ProcessorEvent>(body, Contract.Json)!;
            Assert.Equal(item.EventId, Assert.Single(request.Headers.GetValues("Idempotency-Key")));
            Bodies.Add(body);
            var status = responses[Bodies.Count - 1];
            if (status == 0 || status == 204)
                Accepted.Add(item.EventId);
            if (status == 0)
                throw new HttpRequestException("Acknowledgement lost.");
            return new((HttpStatusCode)status);
        }
    }

    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly IConfiguration config;
    private readonly Clock clock = new();
    private readonly Store store;
    private readonly OperationsPlatformStore operations;
    private readonly ProcessorClient client;
    private readonly VersionRef workflow;
    private const string ClientPath = "paprika:Processor:Clients:0:";
    private const string Connector = "paprika:Connectors:events:";

    public ProcessorEventTests()
    {
        config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["paprika:DataDirectory"] = root;
        config["paprika:Mode"] = "simulation";
        config["paprika:Operations:Mode"] = "shared";
        config["paprika:Operations:Retention:ExecutionEnabled"] = "true";
        config["paprika:Operations:Retention:PermanentDeletionEnabled"] = "true";
        config["paprika:Processor:Enabled"] = "true";
        store = new Store(config, clock: clock);
        operations = new(store, config, [new ProcessorRetention(), new EventRetention(store)]);
        workflow = store.Workflows.Catalog().DefaultWorkflow;
        client = new("source", [workflow.Id]);
        config[ClientPath + "Id"] = client.Id;
        config[ClientPath + "Token"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        config[ClientPath + "Workflows:0"] = workflow.Id;
        config[ClientPath + "NotificationConnector"] = "events";
        config[Connector + "Kind"] = "processorNotification";
        config[Connector + "Endpoint"] = "http://127.0.0.1/receive";
        config[Connector + "SupportsIdempotency"] = "true";
    }

    private Packet Submit(bool notify = false)
    {
        if (notify)
            config["paprika:Processor:NotificationsEnabled"] = "true";
        var attempt = new Packet
        {
            Name = "hidden-name",
            ProcessorSubmission = new(client, "hidden-key", "hidden-context"),
        };
        return store.Accept(attempt, null, new(workflow.Id, workflow.Version)).Packet!;
    }

    private ProcessorEventItem Only(Packet packet) =>
        Assert.Single(EventStore.Page(store, client, packet.Id, 0, 50)!.Items);

    [Fact]
    public void ReplaysOnlyCommittedTransitionsWithPacketLocalCursors()
    {
        var packet = Submit();
        Assert.Equal(packet.Id, Submit().Id);
        Assert.Equal("off", Only(packet).Delivery);
        using (var db = store.Open())
        using (var tx = db.BeginTransaction())
        using (var q = db.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "UPDATE packets SET json=json_set(json,'$.status','cancelled')";
            q.ExecuteNonQuery();
            tx.Rollback();
        }
        packet.Status = "processing";
        packet.Processing = new("reading", "hidden-model");
        store.Save(packet);
        store.Save(packet);
        packet.Processing = new("classifying");
        store.Save(packet);
        packet.Error = "hidden-error";
        packet.Status = "failed";
        store.Save(packet);
        packet.Status = "queued";
        store.Save(packet);
        packet.Status = "review";
        store.Save(packet);
        packet.Revision++;
        store.Save(packet);
        packet.Status = "approved";
        packet.Revision++;
        store.Save(packet);

        var first = EventStore.Page(store, client, packet.Id, 0, 3)!;
        Assert.True(first.HasMore);
        Assert.Equal(3L, first.NextAfter);
        var restarted = new Store(config);
        var last = EventStore.Page(restarted, client, packet.Id, first.NextAfter, 5)!;
        Assert.False(last.HasMore);
        var all = first.Items.Concat(last.Items).Select(i => i.Event).ToArray();
        Assert.Equal(
            new[]
            {
                "accepted",
                "progress",
                "progress",
                "failed",
                "requeued",
                "reviewRequired",
                "corrected",
                "approved",
            },
            all.Select(e => e.Kind)
        );
        Assert.Equal(Enumerable.Range(1, 8).Select(n => (long)n), all.Select(e => e.Sequence));
        Assert.Equal("classifying", all[2].Stage);
        Assert.Equal($"/?review={packet.Id}&revision=2", all[6].ReviewUrl);
        Assert.Null(all[7].ReviewUrl);
        Assert.Equal(3, all[7].Revision);
        Assert.DoesNotContain("hidden-", JsonSerializer.Serialize(all));
        Assert.Equal(
            all,
            EventStore.Page(restarted, client, packet.Id, 0, 100)!.Items.Select(i => i.Event)
        );
        Assert.Empty(EventStore.Page(store, client, packet.Id, last.NextAfter, 5)!.Items);
        Assert.Null(EventStore.Page(store, new("other", client.Workflows), packet.Id, 0, 1));
        Assert.Null(EventStore.Page(store, new(client.Id, []), packet.Id, 0, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartUpgradesPendingHoldTriggerWithoutReplayingHistory(bool enabled)
    {
        var packet = Submit(true);
        using var receiver = new Receiver(204);
        Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
        packet.Status = "review";
        store.Save(packet);
        var hold = new ClarificationDecision(2, "Check order.", "reviewer", clock.Now);
        packet.Clarification = new(hold);
        packet.Revision = 2;
        store.Save(packet);

        // Reproduce the old trigger's pending-hold branch for an edit before upgrade.
        using var db = store.Open();
        using var q = db.CreateCommand();
        q.CommandText = """
            DROP TRIGGER processor_transition;
            CREATE TRIGGER processor_transition AFTER UPDATE OF json ON packets
            WHEN NEW.json->>'$.clarification' IS NOT NULL
              AND NEW.json->>'$.clarification.resolution' IS NULL
            BEGIN
                INSERT INTO processor_events(packet_id,sequence,revision,kind,status,binding,delivery,due)
                SELECT NEW.id,sequence+1,NEW.json->>'$.revision','held','review',binding,'pending',0
                FROM processor_events WHERE packet_id=NEW.id ORDER BY sequence DESC LIMIT 1;
            END;
            """;
        q.ExecuteNonQuery();
        packet.Revision = 3;
        store.Save(packet);
        var history = EventStore.Page(store, client, packet.Id, 0, 50)!.Items;
        Assert.Equal("delivered", history[0].Delivery);
        Assert.Equal("held", history[^1].Event.Kind);
        Assert.Equal(3, history[^1].Event.Revision);

        config["paprika:Processor:Enabled"] = enabled.ToString();
        var upgraded = new Store(config);
        packet.Revision = 4;
        upgraded.Save(packet);
        if (!enabled)
            Assert.False(await NotificationWorker.DispatchAsync(upgraded, default, receiver));

        q.CommandText = "PRAGMA schema_version";
        var version = q.ExecuteScalar();
        EventStore.Initialize(db, enabled);
        Assert.Equal(version, q.ExecuteScalar());
        config["paprika:Processor:Enabled"] = "true";
        var restarted = new Store(config);
        var replay = EventStore.Page(restarted, client, packet.Id, 0, 50)!.Items;
        Assert.Equal(history, replay.Take(history.Length));
        Assert.Equal("corrected", Assert.Single(replay.Skip(history.Length)).Event.Kind);

        packet.Revision = 5;
        packet.Clarification = new(hold, new(5, "Checked.", "reviewer", clock.Now));
        restarted.Save(packet);
        packet.Revision = 6;
        restarted.Save(packet);
        var changes = EventStore.Page(restarted, client, packet.Id, history.Length, 50)!.Items;
        Assert.Equal(
            new[] { ("corrected", 4), ("resolved", 5), ("corrected", 6) },
            changes.Select(i => (i.Event.Kind, i.Event.Revision))
        );
        Assert.All(changes, i => Assert.Equal("pending", i.Delivery));
    }

    [Fact]
    public async Task OptInDoesNotEnrollOlderPacketsAndLiveLeasesProtectArchive()
    {
        var packet = Submit();
        config["paprika:Processor:NotificationsEnabled"] = "true";
        packet.Status = "failed";
        store.Save(packet);
        using var receiver = new Receiver(204);
        Assert.False(await NotificationWorker.DispatchAsync(store, default, receiver));
        Assert.All(EventStore.Page(store, client, packet.Id, 0, 10)!.Items, i =>
            Assert.Equal("off", i.Delivery)
        );
        var next = new Packet { ProcessorSubmission = new(client, "next", null) };
        store.Accept(next, null, new(workflow.Id, workflow.Version));
        next.CreatedAt = DateTimeOffset.UtcNow.AddDays(-120);
        next.Status = "failed";
        store.Save(next);
        Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
        Assert.Equal("failed", NotificationWorker.Claim(store)!.Event.Kind);
        var admin = new OperationsIdentity("operator", ["administrator"], []);
        Assert.Throws<OperationsConflict>(() =>
            operations.Archive(new(next.Id, next.Revision, true), admin)
        );
        clock.Now = clock.Now.AddSeconds(61);
        operations.Archive(new(next.Id, next.Revision, true), admin);
        Assert.False(await NotificationWorker.DispatchAsync(store, default, receiver));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FreshIntakeCannotStarveEligibleRecovery(bool interrupted)
    {
        var original = Submit(true);
        if (interrupted)
            Assert.NotNull(NotificationWorker.Claim(store));
        else
        {
            using var receiver = new Receiver(503);
            Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
        }
        Assert.Null(NotificationWorker.Claim(store));
        clock.Now = clock.Now.AddSeconds(61);
        var fresh = new Packet { ProcessorSubmission = new(client, "fresh", null) };
        Assert.Equal(200, store.Accept(fresh, null, new(workflow.Id, workflow.Version)).Code);
        var recovered = NotificationWorker.Claim(store)!;
        Assert.Equal(original.Id, recovered.Event.PacketId);
        Assert.Equal(2, recovered.Attempt);
        Assert.Equal(fresh.Id, NotificationWorker.Claim(store)!.Event.PacketId);
    }

    [Fact]
    public async Task LostAckAndExpiredLeaseReuseTheSamePayloadAfterRestart()
    {
        var packet = Submit(true);
        using var receiver = new Receiver(0, 204);
        Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
        Assert.Equal("pending", Only(packet).Delivery);
        Assert.False(await NotificationWorker.DispatchAsync(store, default, receiver));
        clock.Now = clock.Now.AddSeconds(5);
        Assert.NotNull(NotificationWorker.Claim(store));
        var restarted = new Store(config, clock: clock);
        Assert.False(await NotificationWorker.DispatchAsync(restarted, default, receiver));
        clock.Now = clock.Now.AddSeconds(61);
        Assert.True(await NotificationWorker.DispatchAsync(restarted, default, receiver));
        var item = Only(packet);
        Assert.Equal(3, item.Attempts);
        Assert.Equal("delivered", item.Delivery);
        Assert.Equal(item.Event.EventId, Assert.Single(receiver.Accepted));
        Assert.Equal(receiver.Bodies[0], receiver.Bodies[1]);
        Assert.DoesNotContain("hidden-", receiver.Bodies[0]);
        Assert.Equal(409, EventStore.Retry(store, client, packet.Id, 1));
    }

    [Fact]
    public async Task ExhaustionAndPermanentFailureRequireScopedExplicitRetry()
    {
        var packet = Submit(true);
        using var receiver = new Receiver(429, 503, 408, 500, 502, 302, 204);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
            Assert.False(await NotificationWorker.DispatchAsync(store, default, receiver));
            clock.Now = clock.Now.AddSeconds(5 << i);
        }
        Assert.Equal("failed", Only(packet).Delivery);
        Assert.False(await NotificationWorker.DispatchAsync(store, default, receiver));
        Assert.Equal(404, EventStore.Retry(store, new("other", client.Workflows), packet.Id, 1));
        Assert.Equal(404, EventStore.Retry(store, new(client.Id, []), packet.Id, 1));
        Assert.Equal(202, EventStore.Retry(store, client, packet.Id, 1));
        Assert.Equal(409, EventStore.Retry(store, client, packet.Id, 1));
        Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
        Assert.Equal("failed", Only(packet).Delivery);
        Assert.Equal(202, EventStore.Retry(store, client, packet.Id, 1));
        Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
        Assert.Equal("delivered", Only(packet).Delivery);
        Assert.Single(receiver.Bodies.Distinct());
    }

    [Theory]
    [InlineData(Connector + "Endpoint", "http://127.0.0.1/changed")]
    [InlineData(Connector + "SupportsIdempotency", "false")]
    [InlineData(ClientPath + "Workflows:0", "other")]
    [InlineData(ClientPath + "Id", "other")]
    public async Task ChangedAuthorityNeverSends(string setting, string value)
    {
        var packet = Submit(true);
        config[setting] = value;
        using var receiver = new Receiver();
        Assert.True(await NotificationWorker.DispatchAsync(store, default, receiver));
        Assert.Empty(receiver.Bodies);
        Assert.Equal("failed", Only(packet).Delivery);
    }

    [Fact]
    public async Task ArchiveSuppressesPendingWorkAndPurgeErasesItEvenWhenDisabled()
    {
        var packet = Submit(true);
        packet.CreatedAt = DateTimeOffset.UtcNow.AddDays(-120);
        packet.Status = "failed";
        store.Save(packet);
        var admin = new OperationsIdentity("operator", ["administrator"], []);
        operations.Archive(new(packet.Id, packet.Revision, true), admin);
        Assert.Null(EventStore.Page(store, client, packet.Id, 0, 1));
        Assert.Equal(404, EventStore.Retry(store, client, packet.Id, 1));
        using var receiver = new Receiver();
        Assert.False(await NotificationWorker.DispatchAsync(store, default, receiver));
        config["paprika:Processor:Enabled"] = "false";
        operations.Purge(new(packet.Id, packet.Revision, true), admin);
        using var db = store.Open();
        using var q = db.CreateCommand();
        q.CommandText = "SELECT count(*) FROM processor_events";
        Assert.Equal(0L, Convert.ToInt64(q.ExecuteScalar()));
    }

    private sealed class Factory(IConfiguration config) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddConfiguration(config));
    }

    [Theory]
    [InlineData("after=-1")]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    public async Task RouteRequiresMachineAccessAndBoundsPages(string query)
    {
        await using var host = new Factory(config);
        using var http = host.CreateClient();
        var path = "/api/processor/v1/submissions/unknown/events?" + query;
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(path)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Processor", config[ClientPath + "Token"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(path)).StatusCode);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }
}
