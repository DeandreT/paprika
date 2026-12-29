using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace paprika.Tests;

public sealed class ProcessorSubmissionTests : IDisposable
{
    private const string PathBase = "/api/processor/v1/submissions";
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly string first = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string second = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly VersionRef workflow;
    private readonly Dictionary<string, string?> settings;

    public ProcessorSubmissionTests()
    {
        settings = new()
        {
            ["paprika:DataDirectory"] = root,
            ["paprika:Mode"] = "simulation",
            ["paprika:Operations:Mode"] = "shared",
            ["paprika:Operations:Retention:ExecutionEnabled"] = "true",
            ["paprika:Operations:Retention:PermanentDeletionEnabled"] = "true",
        };
        workflow = new Store(Config()).Workflows.Catalog().DefaultWorkflow;
        settings["paprika:Processor:Enabled"] = "true";
        settings["paprika:Processor:Clients:0:Id"] = "source-a";
        settings["paprika:Processor:Clients:0:Token"] = first;
        settings["paprika:Processor:Clients:0:Workflows:0"] = workflow.Id;
        settings["paprika:Processor:Clients:1:Id"] = "source-b";
        settings["paprika:Processor:Clients:1:Token"] = second;
        settings["paprika:Processor:Clients:1:Workflows:0"] = workflow.Id;
    }

    private IConfiguration Config() =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private sealed class Factory(Dictionary<string, string?> values)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(values));
    }

    private async Task<HttpResponseMessage> Submit(
        HttpClient client,
        string? key = "event-1",
        string context = "series-1",
        string? target = null,
        int? version = null,
        bool reorder = false,
        bool changeBytes = false,
        bool draft = false
    )
    {
        var png = UploadWorkflowTests.MakePng();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(target ?? workflow.Id), "workflowId");
        form.Add(new StringContent((version ?? workflow.Version).ToString()), "workflowVersion");
        form.Add(new StringContent(context), "context");
        if (draft)
            form.Add(new StringContent("true"), "testRun");
        form.Add(new ByteArrayContent(png), "files", "sheet.png");
        form.Add(new ByteArrayContent(png), "files", reorder ? "extra.png" : "sheet.png");
        form.Add(
            new ByteArrayContent(changeBytes ? [1] : png),
            "files",
            reorder ? "sheet.png" : "extra.png"
        );
        using var request = new HttpRequestMessage(HttpMethod.Post, PathBase) { Content = form };
        request.Headers.Add("X-paprika", "1");
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task RepeatedOriginalsKeepOrderAndIdentityAcrossLostResponseAndConflicts()
    {
        await using var host = new Factory(settings);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Processor", first);
        using (var lost = await Submit(client))
            lost.EnsureSuccessStatusCode();
        using var replay = await Submit(client);
        replay.EnsureSuccessStatusCode();
        Assert.DoesNotContain("series-1", await replay.Content.ReadAsStringAsync());
        var receipt = (await replay.Content.ReadFromJsonAsync<SubmissionReceipt>())!;
        Assert.Equal("event-1", receipt.OccurrenceKey);
        Assert.Equal(workflow.Id, receipt.WorkflowId);
        Assert.Equal(workflow.Version, receipt.WorkflowVersion);
        Assert.Equal(new[] { 1, 2, 3 }, receipt.Originals.Select(o => o.Occurrence));
        Assert.Equal(3, receipt.Originals.Select(o => o.AttachmentId).Distinct().Count());
        Assert.Single(receipt.Originals.Select(o => o.Sha256).Distinct());
        var uri = $"{PathBase}/{receipt.PacketId}";
        var saved = (await client.GetFromJsonAsync<SubmissionReceipt>(uri))!;
        Assert.Equal(receipt.Originals, saved.Originals);
        Assert.Equal(HttpStatusCode.Conflict, (await Submit(client, context: "other")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Submit(client, reorder: true)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Submit(client, changeBytes: true)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Submit(client, version: 42)).StatusCode);
        var store = host.Services.GetRequiredService<Store>();
        Assert.Equal(receipt.PacketId, Assert.Single(store.All()).Id);
        client.DefaultRequestHeaders.Authorization = new("Processor", second);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(uri)).StatusCode);
        using var independent = await Submit(client);
        independent.EnsureSuccessStatusCode();
        Assert.NotEqual(
            receipt.PacketId,
            (await independent.Content.ReadFromJsonAsync<SubmissionReceipt>())!.PacketId
        );
    }

    [Fact]
    public async Task RegisteredJourneyFromRetryThroughClaimedCorrectionAndRelease()
    {
        var registry = new Store(Config()).Workflows;
        var template = registry
            .Catalog()
            .Entries.Single(e =>
                e.Kind == "workflow" && e.Id == workflow.Id && e.Version == workflow.Version
            );
        var draft = registry.Create(
            new(
                "workflow",
                "page-review",
                "Page review",
                "Review the order of pages.",
                Workflow: template.Workflow! with
                {
                    Capabilities = new(Clarifications: true),
                }
            )
        );
        registry.Publish(draft.Kind, draft.Id, draft.Version, draft.Revision);
        settings["paprika:Processor:Clients:0:Workflows:0"] = draft.Id;
        settings["paprika:Operations:Users:0:Name"] = "reviewer";
        var reviewerToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        settings["paprika:Operations:Users:0:Token"] = reviewerToken;
        settings["paprika:Operations:Users:0:Roles:0"] = "reviewer";
        settings["paprika:Operations:Users:0:Workflows:0"] = draft.Id;
        await using var host = new Factory(settings);
        using var source = host.CreateClient();
        source.DefaultRequestHeaders.Authorization = new("Processor", first);
        using var reviewer = host.CreateClient();
        reviewer.DefaultRequestHeaders.Authorization = new("Bearer", reviewerToken);
        reviewer.DefaultRequestHeaders.Add("X-paprika", "1");
        using var submitted = await Submit(source, target: draft.Id);
        submitted.EnsureSuccessStatusCode();
        var receipt = (await submitted.Content.ReadFromJsonAsync<SubmissionReceipt>())!;
        using var retry = await Submit(source, target: draft.Id);
        retry.EnsureSuccessStatusCode();
        Assert.Equal(
            receipt.PacketId,
            (await retry.Content.ReadFromJsonAsync<SubmissionReceipt>())!.PacketId
        );
        var path = $"{PathBase}/{receipt.PacketId}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await reviewer.GetAsync(path)).StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (receipt.Status is "queued" or "processing")
        {
            await Task.Delay(50, deadline.Token);
            receipt = (await source.GetFromJsonAsync<SubmissionReceipt>(path, deadline.Token))!;
        }
        Assert.Equal("review", receipt.Status);
        Assert.Equal($"/?review={receipt.PacketId}&revision={receipt.Revision}", receipt.ReviewUrl);
        var packetPath = $"/api/packets/{receipt.PacketId}";
        var current = (await reviewer.GetFromJsonAsync<PacketResponse>(packetPath))!;
        const string tasks = "/api/operations-platform/tasks";
        async Task Claim()
        {
            var rows = await reviewer.GetFromJsonAsync<OperationsTask[]>(tasks);
            var task = Assert.Single(rows!, t =>
                t.PacketId == current.Id && t.PacketRevision == current.Revision
            );
            using var claim = await reviewer.PostAsJsonAsync(
                $"{tasks}/{task.Id}/claim",
                new OperationsTaskChange(task.Revision)
            );
            claim.EnsureSuccessStatusCode();
        }
        async Task Save(bool approve, ClarificationChange? decision = null)
        {
            using var response = await reviewer.PutAsJsonAsync(
                packetPath + "/review",
                new ReviewRequest(current.Revision, current.Documents, approve, decision)
            );
            response.EnsureSuccessStatusCode();
            current = (await response.Content.ReadFromJsonAsync<PacketResponse>())!;
        }
        await Claim();
        await Save(false, new("hold", "Check page order."));
        await Claim();
        using var denied = await reviewer.PutAsJsonAsync(
            packetPath + "/review",
            new ReviewRequest(current.Revision, current.Documents, true)
        );
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        current.Documents.Clear();
        current.Documents.Add(
            new Document
            {
                Type = "unknown",
                PageIds = current.Pages.Select(p => p.Id).Reverse().ToList(),
            }
        );
        await Save(false);
        Assert.NotNull(current.Clarification);
        var held = await source.GetFromJsonAsync<ProcessorResult>(
            $"{path}/results/{current.Revision}"
        );
        Assert.Equal("blocked", held!.State);
        await Claim();
        await Save(false, new("resolve", "Order checked."));
        var resolved = await source.GetFromJsonAsync<ProcessorResult>(
            $"{path}/results/{current.Revision}"
        );
        Assert.Equal("blocked", resolved!.State);
        await Claim();
        await Save(true);
        var result = (
            await source.GetFromJsonAsync<ProcessorResult>($"{path}/results/{current.Revision}")
        )!;
        Assert.Equal("approved", result.State);
        var document = Assert.Single(result.Documents);
        Assert.Equal(new[] { 3, 2, 1 }, document.Pages.Select(p => p.AttachmentOccurrence));
        var bytes = await source.GetByteArrayAsync(document.PdfUrl);
        Assert.True(bytes.AsSpan().StartsWith("%PDF-"u8));
        Assert.Equal(bytes, await source.GetByteArrayAsync(document.PdfUrl));
        var feed = (await source.GetFromJsonAsync<ProcessorEventPage>(path + "/events"))!;
        Assert.Equal(
            new[]
            {
                ("accepted", 1),
                ("progress", 1),
                ("progress", 1),
                ("reviewRequired", 1),
                ("held", 2),
                ("corrected", 3),
                ("resolved", 4),
                ("approved", 5),
            },
            feed.Items.Select(i => (i.Event.Kind, i.Event.Revision))
        );
        using var opened = await reviewer.PostAsJsonAsync(
            tasks + "/open",
            new OperationsOpenReview(current.Id, current.Revision)
        );
        opened.EnsureSuccessStatusCode();
        await Claim();
        current.Documents[0].PageIds.Reverse();
        await Save(false);
        Assert.Equal(HttpStatusCode.Conflict, (await source.GetAsync(document.PdfUrl)).StatusCode);
        var changes = await source.GetFromJsonAsync<ProcessorEventPage>(
            $"{path}/events?after={feed.NextAfter}"
        );
        Assert.Equal("corrected", Assert.Single(changes!.Items).Event.Kind);
    }

    [Fact]
    public async Task OnlyExplicitWorkflowAndMachineRoutesAreAllowed()
    {
        await using var host = new Factory(settings);
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Submit(client)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Processor", first);
        Assert.Equal(HttpStatusCode.Forbidden, (await Submit(client, target: "other")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit(client, key: null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Submit(client, draft: true)).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await Submit(client, context: new string('a', 2049))).StatusCode
        );
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await Submit(client, changeBytes: true)).StatusCode
        );
        Assert.Empty(host.Services.GetRequiredService<Store>().All());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/packets")).StatusCode);
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.PostAsync("/api/packets", null)).StatusCode
        );
    }

    [Theory]
    [InlineData("local", true)]
    [InlineData("shared", false)]
    [InlineData("local", false)]
    public async Task NoImplicitAccessOrLegacyFallback(string mode, bool enabled)
    {
        settings["paprika:Operations:Mode"] = mode;
        if (!enabled)
            settings.Remove("paprika:Processor:Enabled");
        await using var host = new Factory(settings);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Processor", first);
        Assert.Equal(HttpStatusCode.NotFound, (await Submit(client)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync(PathBase + "/unknown")).StatusCode
        );
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/packets")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", first);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/packets")).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        if (mode == "local")
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/packets")).StatusCode);
    }

    [Fact]
    public void DisabledProcessorDoesNotRequireTablesToArchiveAndPurgeLegacyPackets()
    {
        settings.Remove("paprika:Processor:Enabled");
        var config = Config();
        var store = new Store(config);
        using var db = store.Open();
        using var q = db.CreateCommand();
        q.CommandText = """
            SELECT 1 FROM sqlite_schema
            WHERE name IN ('processor_submissions','processor_events','processor_transition')
            """;
        Assert.Null(q.ExecuteScalar());
        var operations = new OperationsPlatformStore(
            store,
            config,
            [new ProcessorRetention(), new EventRetention(store)]
        );
        var packet = new Packet
        {
            Status = "failed",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-120),
        };
        store.Save(packet);
        var admin = new OperationsIdentity("operator", ["administrator"], []);
        operations.Archive(new(packet.Id, packet.Revision, true), admin);
        operations.Purge(new(packet.Id, packet.Revision, true), admin);
        Assert.Null(store.Get(packet.Id));
    }

    [Fact]
    public async Task IndependentWritersRestartAndRetentionShareOneDurableBinding()
    {
        var config = Config();
        var store = new Store(config);
        var operations = new OperationsPlatformStore(
            store,
            config,
            [new ProcessorRetention(), new EventRetention(store)]
        );
        var owner = new ProcessorClient("source-a", [workflow.Id]);
        var selection = new WorkflowSelection(workflow.Id, workflow.Version);
        var bytes = UploadWorkflowTests.MakePng();
        Packet Attempt(bool stage = true)
        {
            var original = new PacketAttachment
            {
                Name = "sheet.png",
                Occurrence = 1,
                Extension = ".png",
                SizeBytes = bytes.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            };
            var attempt = new Packet
            {
                ProcessorSubmission = new(owner, "item-1", "section-1"),
                Attachments = [original],
            };
            Directory.CreateDirectory(Path.Combine(root, attempt.Id));
            if (stage)
                File.WriteAllBytes(store.AttachmentPath(attempt, original), bytes);
            return attempt;
        }
        // Publishing a missing original fails after the receipt insert. The key must roll back.
        Assert.ThrowsAny<IOException>(() => store.Accept(Attempt(false), null, selection));
        var attempts = await Task.WhenAll(
            Enumerable
                .Range(0, 4)
                .Select(_ => Task.Run(() => new Store(config).Accept(Attempt(), null, selection)))
        );
        var packet = Assert.Single(store.All());
        Assert.All(attempts, attempt => Assert.Equal(packet.Id, attempt.Packet!.Id));
        Assert.Equal(packet.Id, new Store(config).Accept(Attempt(), null, selection).Packet!.Id);
        Assert.Null(SubmissionStore.Read(store, new(owner.Id, []), packet.Id));
        packet.Status = "review";
        packet.Revision++;
        store.Save(packet);
        var current = SubmissionStore.Read(store, owner, packet.Id)!;
        Assert.Equal(
            $"/?review={packet.Id}&revision=2",
            SubmissionReceipt.From(current, "item-1").ReviewUrl
        );
        packet.Status = "failed";
        packet.CreatedAt = DateTimeOffset.UtcNow.AddDays(-120);
        store.Save(packet);
        var admin = new OperationsIdentity("operator", ["administrator"], []);
        operations.Archive(new(packet.Id, packet.Revision, true), admin);
        Assert.Null(SubmissionStore.Read(store, owner, packet.Id));
        Assert.Equal(409, store.Accept(Attempt(), null, selection).Code);
        operations.Purge(new(packet.Id, packet.Revision, true), admin);
        Assert.Equal(409, store.Accept(Attempt(), null, selection).Code);
        Assert.Empty(store.All());
        using var db = store.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT count(*) FROM processor_submissions WHERE packet_id IS NULL
            AND client_id IS NULL AND occurrence_key IS NULL AND context IS NULL
            """;
        Assert.Equal(1L, Convert.ToInt64(query.ExecuteScalar()));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }
}
