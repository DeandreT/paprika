using System.Net;
using System.Text.Json;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class ConnectorDeliveryHistoryTests : IDisposable
{
    private readonly ConnectorTestFixture fixture = new();
    private readonly Clock clock = new();

    public void Dispose() => fixture.Dispose();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Receiver(Func<HttpRequestMessage, HttpResponseMessage> reply)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(reply(request));
    }

    private ConnectorDeliveryStore Open(Func<HttpRequestMessage, HttpResponseMessage> reply)
    {
        fixture.SetConnector(
            "receiver",
            "httpDelivery",
            endpoint: "https://receiver.example.invalid/"
        );
        var catalog = new ConnectorCatalog(fixture.Config, TimeProvider.System, () =>
            new Receiver(reply)
        );
        return new(fixture.Store, catalog, fixture.References, clock);
    }

    [Fact]
    public async Task RetryScheduleSurvivesRestartAndManualRetryKeepsOriginalIdentity()
    {
        var packet = fixture.Ready();
        var calls = new List<(string Key, string Hash)>();
        HttpResponseMessage Reply(HttpRequestMessage request)
        {
            calls.Add(
                (
                    request.Headers.GetValues("Idempotency-Key").Single(),
                    request.Headers.GetValues("X-Content-SHA256").Single()
                )
            );
            clock.Now = clock.Now.AddMilliseconds(150);
            if (calls.Count <= 5)
                throw new HttpRequestException("private diagnostic");
            return new(HttpStatusCode.Accepted);
        }
        var store = Open(Reply);
        var job = store.Queue("receiver", new(packet.Id, packet.Revision), "operator");
        Assert.Equal(job, store.Queue("Receiver", new(packet.Id, packet.Revision)));
        var first = Assert.Single(store.History(job.Id).Events);
        Assert.Equal("queued", first.Kind);
        Assert.Equal("operator", first.Actor);
        Assert.Throws<InvalidOperationException>(() => store.Retry(job.Id));
        foreach (var delay in new[] { 2, 4, 8, 16 })
        {
            var start = clock.Now;
            Assert.True(await store.ProcessNextAsync(default));
            store = Open(Reply);
            var page = store.History(job.Id);
            var latest = page.Events[0];
            Assert.Equal("retryScheduled", latest.Kind);
            Assert.Equal(start, latest.StartedAt);
            Assert.Equal(clock.Now, latest.At);
            Assert.Equal(delay, latest.BackoffSeconds);
            Assert.Equal(clock.Now.AddSeconds(delay), latest.NextAttemptAt);
            Assert.Equal(latest.NextAttemptAt, page.NextAttemptAt);
            Assert.DoesNotContain("private diagnostic", JsonSerializer.Serialize(page));
            clock.Now = clock.Now.AddSeconds(delay).AddTicks(-1);
            Assert.False(await store.ProcessNextAsync(default));
            clock.Now = clock.Now.AddTicks(1);
        }
        Assert.True(await store.ProcessNextAsync(default));
        var failed = store.History(job.Id);
        Assert.Equal("failed", failed.Events[0].Kind);
        Assert.Null(failed.NextAttemptAt);
        Assert.Null(failed.Events[0].BackoffSeconds);
        Assert.False(await store.ProcessNextAsync(default));
        store.Retry(job.Id, "reviewer");
        Assert.True(await store.ProcessNextAsync(default));
        Assert.False(await store.ProcessNextAsync(default));
        Assert.Equal(6, calls.Count);
        Assert.All(calls, call => Assert.Equal((job.IdempotencyKey, job.ContentHash), call));
        var head = store.History(job.Id, limit: 2);
        Assert.False(head.Legacy);
        Assert.Null(head.NextAttemptAt);
        Assert.Equal("transportAck", head.Events[0].Kind);
        Assert.Equal("manualRetry", head.Events[1].Kind);
        Assert.Equal("reviewer", head.Events[1].Actor);
        Assert.Equal(7L, head.NextBefore);
        var tail = store.History(job.Id, head.NextBefore);
        Assert.Equal(new long[] { 6, 5, 4, 3, 2, 1 }, tail.Events.Select(e => e.Sequence));
        Assert.Null(tail.NextBefore);
        Assert.Throws<InvalidDataException>(() => store.History(job.Id, limit: 101));
        Assert.Throws<InvalidDataException>(() => store.History(job.Id, before: 0));
        Assert.Throws<KeyNotFoundException>(() => store.History("missing"));
    }

    [Fact]
    public async Task CancellationRollsBackAndFirstBusinessReceiptIsImmutable()
    {
        using var stop = new CancellationTokenSource();
        var packet = fixture.Ready();
        var store = Open(_ =>
        {
            stop.Cancel();
            return new(HttpStatusCode.Accepted);
        });
        var job = store.Queue("receiver", new(packet.Id, packet.Revision));
        var receipt = new ConnectorReceiptRequest("rejected", "sample-receipt");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ProcessNextAsync(stop.Token)
        );
        store = Open(_ => new(HttpStatusCode.Accepted));
        var recovered = store.History(job.Id);
        Assert.Equal(job, recovered.Delivery);
        Assert.Single(recovered.Events);
        Assert.Throws<InvalidOperationException>(() => store.Receipt(job.Id, receipt));
        Assert.True(await store.ProcessNextAsync(default));
        Assert.Equal("pending", store.History(job.Id).Delivery.BusinessStatus);
        var recorded = store.Receipt(job.Id, receipt, "first");
        var at = clock.Now;
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal(recorded, store.Receipt(job.Id, receipt, "second"));
        Assert.Throws<InvalidOperationException>(() =>
            store.Receipt(job.Id, receipt with { BusinessStatus = "accepted" })
        );
        Assert.Throws<InvalidOperationException>(() =>
            store.Receipt(job.Id, receipt with { ReceiptId = "another" })
        );
        var page = store.History(job.Id);
        Assert.Equal(3, page.Events.Length);
        Assert.Equal("receipt", page.Events[0].Kind);
        Assert.Equal(at, page.Events[0].At);
        Assert.Equal("first", page.Events[0].Actor);
        Assert.Equal("rejected", page.Events[0].BusinessStatus);
        Assert.Equal("first", page.Delivery.ReceiptRecordedBy);
        Assert.Equal(1, page.Delivery.Attempts);
        Assert.True(page.Delivery.TransportAcknowledged);
        using var c = fixture.Store.Open();
        using var tx = c.BeginTransaction();
        Assert.NotEmpty(new ConnectorDeliveryHistoryRetention().Blockers(c, tx, packet));
    }

    [Fact]
    public void LegacyDeliveryDoesNotGainInventedAttemptsOrCompletionTime()
    {
        var packet = fixture.Ready();
        var job = new ConnectorDelivery(
            "legacy",
            "receiver",
            packet.Id,
            packet.Revision,
            "sample-key",
            "sample-hash",
            "delivered",
            3,
            true,
            "pending",
            null,
            clock.Now,
            null
        );
        using (var c = fixture.Store.Open())
        using (var q = c.CreateCommand())
        {
            q.CommandText =
                "INSERT INTO connector_jobs VALUES('legacy','receiver',$packet,$revision,$json,X'00',$next)";
            q.Parameters.AddWithValue("$packet", packet.Id);
            q.Parameters.AddWithValue("$revision", packet.Revision);
            q.Parameters.AddWithValue("$json", JsonSerializer.Serialize(job, Contract.Json));
            q.Parameters.AddWithValue("$next", clock.Now.AddDays(5).ToString("O"));
            q.ExecuteNonQuery();
        }
        var store = Open(_ => throw new InvalidOperationException());
        var page = store.History(job.Id);
        Assert.True(page.Legacy);
        Assert.Empty(page.Events);
        Assert.Null(page.NextAttemptAt);
        Assert.Equal(job, page.Delivery);
        store.Receipt(job.Id, new("accepted", "sample"));
        page = store.History(job.Id);
        Assert.True(page.Legacy);
        Assert.Equal("receipt", Assert.Single(page.Events).Kind);
        Assert.Null(page.NextAttemptAt);
    }
}
