using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace paprika.Tests;

public sealed class OperationsWorklistTests
{
    private const string Root = "/api/operations-platform";
    private static readonly OperationsIdentity Admin = new("manager", ["administrator"], []);
    private static readonly OperationsIdentity Reviewer = new(
        "reader",
        ["reviewer"],
        ["legacy-logistics", "letters"]
    );

    private static Packet Add(
        Store store,
        DateTimeOffset created,
        string? workflow = null,
        params string[] types
    )
    {
        var packet = new Packet
        {
            Status = "review",
            CreatedAt = created,
            Workflow = workflow is null ? null : WorkflowRegistry.Legacy() with { Id = workflow },
            Documents = types.Select(type => new Document { Type = type }).ToList(),
        };
        store.Save(packet);
        return packet;
    }

    [Fact]
    public async Task HttpFiltersOptionsCountsAndLinksUseOnlyReadableTasks()
    {
        await using var factory = new Factory();
        using var client = factory.CreateClient();
        const string path = Root + "/worklist";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token);
        var store = factory.Services.GetRequiredService<Store>();
        var operations = factory.Services.GetRequiredService<OperationsPlatformStore>();
        var now = DateTimeOffset.UtcNow;
        var legacy = Add(store, now);
        var held = Add(store, now.AddDays(-3), "letters", "note", "request", "note");
        held.Clarification = new(new(1, "Check the address", "operator", now));
        store.Save(held);
        var hidden = Add(store, now, "private", "restricted-type");
        var tasks = operations.Tasks(Admin);
        var mine = tasks.Single(t => t.PacketId == held.Id);
        operations.Change(mine.Id, new(mine.Revision), Reviewer, "claim");
        var other = tasks.Single(t => t.PacketId == hidden.Id);
        operations.Change(
            other.Id,
            new(other.Revision),
            new("restricted-actor", ["administrator"], []),
            "claim"
        );

        async Task<OperationsWorklistPage> Read(string query = "") =>
            (await client.GetFromJsonAsync<OperationsWorklistPage>(path + query))!;
        var all = await Read();
        Assert.Equal(new OperationsWorklistCounts(2, 1, 1, 1, 1, 0, 1, 0), all.Counts);
        Assert.Equal(new[] { "legacy-logistics", "letters" }, all.Workflows);
        Assert.Equal(new[] { "note", "request" }, all.DocumentTypes);
        Assert.Equal("reader", Assert.Single(all.Owners));
        Assert.Equal(legacy.Id, Assert.Single((await Read("?view=available")).Items).Task.PacketId);
        foreach (var view in new[] { "mine", "overdue", "clarification" })
        {
            var filtered = await Read(
                $"?view={view}&owner=reader&workflow=letters&documentType=request"
            );
            Assert.Equal(1, filtered.Total);
            Assert.Equal(1, filtered.Counts.Active);
            var item = Assert.Single(filtered.Items);
            Assert.Equal(held.Id, item.Task.PacketId);
            Assert.Equal(held.Revision, item.Task.PacketRevision);
            Assert.True(item.AwaitingClarification);
            Assert.True(item.Overdue);
        }
        foreach (
            var query in new[]
            {
                "?workflow=private",
                "?owner=restricted-actor",
                "?packetId=" + hidden.Id,
            }
        )
        {
            var result = await Read(query);
            Assert.Empty(result.Items);
            Assert.Equal(0, result.Counts.Active);
            Assert.DoesNotContain(
                "restricted-actor",
                System.Text.Json.JsonSerializer.Serialize(result)
            );
        }
        Assert.Empty(operations.Worklist(new("none", [], ["letters"]), new()).Items);
        Assert.Single(operations.Worklist(new("viewer", ["viewer"], ["letters"]), new()).Items);
        foreach (
            var query in new[]
            {
                "?pageSize=101",
                "?pageSize=0",
                "?page=-1",
                "?view=invalid",
                "?sort=other",
            }
        )
            Assert.Equal(
                HttpStatusCode.BadRequest,
                (await client.GetAsync(path + query)).StatusCode
            );
        var linked = Assert.Single(
            (await client.GetFromJsonAsync<OperationsTask[]>($"{Root}/tasks?packetId={held.Id}"))!
        );
        Assert.Equal(mine.Id, linked.Id);
        Assert.Equal(
            new OperationsTaskStats(2, 1, 1, 0, 1),
            await client.GetFromJsonAsync<OperationsTaskStats>($"{Root}/stats")
        );
    }

    [Fact]
    public async Task PagesBreakExactTiesAndRefreshAfterLeaseExpiryAndCorrections()
    {
        await using var factory = new Factory();
        var store = factory.Services.GetRequiredService<Store>();
        var now = DateTimeOffset.UtcNow;
        var packets = Enumerable
            .Range(0, 5)
            .Select(_ => Add(store, now, "letters", "note"))
            .ToArray();
        var operations = factory.Services.GetRequiredService<OperationsPlatformStore>();
        OperationsWorklistPage Page(int page, string view = "active", string sort = "priority") =>
            operations.Worklist(
                Reviewer,
                new(View: view, Sort: sort, Page: page, PageSize: 2),
                now
            );
        var tasks = operations.Tasks(Admin, now);
        var ids = tasks.Select(t => t.Id).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            ids,
            Enumerable.Range(1, 3).SelectMany(n => Page(n).Items.Select(i => i.Task.Id))
        );
        Assert.Equal(3, Page(int.MaxValue).Page);
        Assert.Single(Page(3).Items);
        var urgent = tasks.Last();
        var late = tasks[1];
        operations.Schedule(urgent.Id, new(urgent.Revision, 90, now.AddDays(3)), Admin);
        operations.Schedule(
            late.Id,
            new(late.Revision, 1, now.AddTicks(-1).ToOffset(TimeSpan.FromHours(2))),
            Admin
        );
        Assert.Equal(urgent.Id, Page(1).Items[0].Task.Id);
        Assert.Equal(late.Id, Page(1, sort: "deadline").Items[0].Task.Id);
        Assert.Equal(1, Page(1).Counts.Overdue);
        operations.Change(tasks[0].Id, new(tasks[0].Revision, 30), Reviewer, "claim", now);
        Assert.Equal(2, Page(3, "available").Page);
        now = now.AddSeconds(30);
        var expired = Page(1, "available");
        Assert.Equal(5, expired.Total);
        Assert.Empty(expired.Owners);
        Assert.Equal(0, expired.Counts.Mine);
        foreach (var packet in packets)
        {
            packet.Revision++;
            packet.Documents = [new Document { Type = "letter" }];
            store.Save(packet);
        }
        Assert.Equal(
            ids.Order().ToArray(),
            Enumerable
                .Range(1, 3)
                .SelectMany(n => Page(n, "history").Items.Select(i => i.Task.Id))
                .Order()
                .ToArray()
        );
        Assert.Equal(5, Page(1).Total);
        Assert.Equal("letter", Assert.Single(Page(1).DocumentTypes));
        Assert.All(Page(1).Items, item => Assert.Equal(2, item.Task.PacketRevision));
    }

    [Fact]
    public async Task ApprovalAndExplicitCorrectionRespectArchiveAndReopenBoundaries()
    {
        await using var factory = new Factory();
        var store = factory.Services.GetRequiredService<Store>();
        var ops = factory.Services.GetRequiredService<OperationsPlatformStore>();
        var packet = Add(store, DateTimeOffset.UtcNow.AddDays(-150));
        var task = Assert.Single(ops.Worklist(Reviewer, new()).Items).Task;
        packet.Status = "approved";
        packet.Revision++;
        store.Save(packet);
        Assert.Empty(ops.Worklist(Reviewer, new()).Items);
        var correction = ops.OpenReview(packet.Id, packet.Revision, Reviewer);
        Assert.Equal(correction.Id, Assert.Single(ops.Worklist(Reviewer, new()).Items).Task.Id);
        var claim = ops.Change(correction.Id, new(correction.Revision), Reviewer, "claim");
        ops.Change(claim.Id, new(claim.Revision, Outcome: "checked"), Reviewer, "complete");
        Assert.Equal(2, ops.Worklist(Reviewer, new(View: "history")).Total);
        ops.Archive(new(packet.Id, packet.Revision, true), Admin);
        Assert.Empty(ops.Worklist(Admin, new(View: "history")).Items);
        Assert.Contains(ops.Tasks(Admin), t => t.Id == task.Id);
    }

    private sealed class Factory : WebApplicationFactory<Program>
    {
        public string Token { get; } = Guid.NewGuid().ToString("N");
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "paprika-queue-" + Guid.NewGuid().ToString("N")
        );

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = root,
                            ["paprika:Operations:Mode"] = "shared",
                            ["paprika:Operations:Retention:ExecutionEnabled"] = "true",
                            ["paprika:Operations:Users:0:Name"] = Reviewer.Name,
                            ["paprika:Operations:Users:0:Token"] = Token,
                            ["paprika:Operations:Users:0:Roles:0"] = "reviewer",
                            ["paprika:Operations:Users:0:Workflows:0"] = "letters",
                            ["paprika:Operations:Users:0:Workflows:1"] = "legacy-logistics",
                        }
                    )
            );
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new Offline());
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

    private sealed class Offline : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("Offline queue test.");
    }
}
