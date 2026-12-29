using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class ClarificationTests
{
    private static readonly ClarificationChange Hold = new("hold", "Confirm the page order.");
    private static readonly ClarificationChange Resolve = new("resolve", "Checked against source.");

    [Fact]
    public void OnlyExplicitBoundedDecisionsOnSavedDataAreAccepted()
    {
        using var fixture = new ConnectorTestFixture();
        var packet = fixture.Ready();
        var store = fixture.Store;
        var request = new ReviewRequest(packet.Revision, packet.Documents, false, Hold);
        Assert.Equal(409, store.Review(packet.Id, request).Code);
        packet.Workflow = packet.EffectiveWorkflow with
        {
            Capabilities = new(Clarifications: true),
        };
        store.Save(packet);
        foreach (var reason in new[] { " ", "one\ntwo", new string('a', 501) })
        {
            var invalid = request with { Clarification = new("hold", reason) };
            Assert.Equal(400, store.Review(packet.Id, invalid).Code);
        }
        Assert.Equal(400, store.Review(packet.Id, request with { Approve = true }).Code);
        Assert.Equal(409, store.Review(packet.Id, request with { Clarification = Resolve }).Code);
        packet.Documents[0].BusinessReference = "changed";
        Assert.Equal(400, store.Review(packet.Id, request).Code);
        Assert.Null(store.Get(packet.Id)!.Clarification);
        Assert.Single(store.History(packet.Id)!);
    }

    [Fact]
    public async Task HeldRevisionInvalidatesApprovalAndAlreadyQueuedDelivery()
    {
        using var fixture = new ConnectorTestFixture();
        var store = fixture.Store;
        var packet = fixture.Ready();
        packet.Workflow = packet.EffectiveWorkflow with
        {
            Capabilities = new(Clarifications: true),
        };
        store.Save(packet);
        var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "output"));
        fixture.SetConnector("output", "folderExport", folder.FullName);
        fixture.Deliveries.Queue("output", new(packet.Id, packet.Revision));
        var request = new ReviewRequest(packet.Revision, packet.Documents, false, Hold);
        var held = store.Review(packet.Id, request, "reviewer").Packet!;
        Assert.Equal("review", held.Status);
        Assert.Null(held.Clarification!.Resolution);
        Assert.Equal(
            "clarification",
            fixture.References.Review(held.Id, held.Revision).ReleaseBlocker
        );
        Assert.Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(store, packet));
        Assert.Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(store, held));
        Assert.Equal(
            409,
            store.Reprocess(held.Id, held.Revision, new Settings(fixture.Config)).Code
        );
        Assert.True(await fixture.Deliveries.ProcessNextAsync(default));
        Assert.Equal("failed", Assert.Single(fixture.Deliveries.All()).Status);
        Assert.Empty(folder.GetFiles());

        var current = request with { Revision = held.Revision };
        Assert.Equal(409, store.Review(held.Id, current).Code);
        var approve = current with { Clarification = null, Approve = true };
        Assert.Equal(409, store.Review(held.Id, approve).Code);
        var resolve = current with { Clarification = Resolve };
        held.Documents[0].BusinessReference = "updated";
        var corrected = store.Review(held.Id, new(held.Revision, held.Documents, false)).Packet!;
        Assert.Equal(held.Clarification, corrected.Clarification);
        Assert.Equal(409, store.Review(held.Id, resolve).Code);
        var resolved = store
            .Review(
                held.Id,
                new(corrected.Revision, corrected.Documents, false, Resolve),
                "second-reviewer"
            )
            .Packet!;
        Assert.Equal("review", resolved.Status);
        Assert.Equal(held.Revision, resolved.Clarification!.Hold.Revision);
        Assert.Equal("second-reviewer", resolved.Clarification.Resolution!.Actor);
        Assert.Equal(resolved.Revision, resolved.Clarification.Resolution.Revision);
        var approved = store
            .Review(held.Id, new(resolved.Revision, resolved.Documents, true))
            .Packet!;
        Assert.Equal("approved", approved.Status);
        PlatformReleaseGate.Ensure(store, approved);
        Assert.Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(store, packet));
    }

    [Fact]
    public async Task ResolutionDoesNotWaiveRequiredReferenceEvidence()
    {
        using var fixture = new ConnectorTestFixture();
        var dataset = fixture.References.Create(
            new("examples", "Examples", true, [new("A", "1", "Example")])
        );
        var packet = fixture.Ready(
            new("local", dataset.Id, dataset.Version, dataset.Hash, RequireVerified: true)
        );
        packet.Workflow = packet.EffectiveWorkflow with
        {
            Capabilities = packet.EffectiveWorkflow.Capabilities! with { Clarifications = true },
        };
        packet.Documents[0].BusinessReference = "A";
        var store = fixture.Store;
        store.Save(packet);
        var held = store
            .Review(packet.Id, new(packet.Revision, packet.Documents, false, Hold))
            .Packet!;
        await fixture.References.LookupAsync(new(held.Id, held.Revision), default);
        var candidate = Assert.Single(fixture.References.Review(held.Id, held.Revision).Results);
        Assert.Equal("candidate", candidate.Status);
        var saved = store
            .Review(held.Id, new(held.Revision, held.Documents, false, Resolve))
            .Packet!;
        Assert.Throws<InvalidOperationException>(() =>
            fixture.References.Verify(
                new(saved.Id, held.Revision, candidate.DocumentId, candidate.ResultHash, "1"),
                "reviewer"
            )
        );
        var approved = store.Review(saved.Id, new(saved.Revision, saved.Documents, true)).Packet!;
        Assert.Equal(
            "references",
            fixture.References.Review(approved.Id, approved.Revision).ReleaseBlocker
        );
        Assert.Throws<WorkflowException>(() => PlatformReleaseGate.Ensure(store, approved));
    }

    [Fact]
    public async Task SharedRouteScopesDecisionsAndRequiresAFreshClaimForResolution()
    {
        await using var app = new ReviewFactory();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        var store = app.Services.GetRequiredService<Store>();
        Packet Create(string workflow)
        {
            var page = new Page();
            var packet = new Packet
            {
                Workflow = WorkflowRegistry.Legacy() with
                {
                    Id = workflow,
                    Capabilities = new(Clarifications: true),
                },
                Status = "review",
                Pages = [page],
                Documents = [new Document { PageIds = [page.Id] }],
            };
            store.Save(packet);
            return packet;
        }
        var allowed = Create("example");
        var hidden = Create("other");
        var path = $"/api/packets/{allowed.Id}/review";
        var hold = new ReviewRequest(allowed.Revision, allowed.Documents, false, Hold);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.PutAsJsonAsync(path, hold)).StatusCode
        );
        client.DefaultRequestHeaders.Authorization = new("Bearer", app.Token);
        var denied = await client.PutAsJsonAsync($"/api/packets/{hidden.Id}/review", hold);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, hold)).StatusCode);
        async Task Claim(int revision)
        {
            const string tasks = "/api/operations-platform/tasks";
            var rows = await client.GetFromJsonAsync<OperationsTask[]>(tasks);
            var task = Assert.Single(rows!, t =>
                t.PacketId == allowed.Id && t.PacketRevision == revision
            );
            var claim = await client.PostAsJsonAsync(
                $"{tasks}/{task.Id}/claim",
                new OperationsTaskChange(task.Revision)
            );
            claim.EnsureSuccessStatusCode();
        }
        await Claim(allowed.Revision);
        var response = await client.PutAsJsonAsync(path, hold);
        response.EnsureSuccessStatusCode();
        var held = (await response.Content.ReadFromJsonAsync<PacketResponse>())!;
        Assert.Equal("reviewer", held.Clarification!.Hold.Actor);
        Assert.Equal(Hold.Reason, held.Clarification.Hold.Reason);
        var resolve = hold with { Revision = held.Revision, Clarification = Resolve };
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await client.PutAsJsonAsync(path, resolve)).StatusCode
        );
        await Claim(held.Revision);
        (await client.PutAsJsonAsync(path, resolve)).EnsureSuccessStatusCode();
        Assert.Equal(Resolve.Reason, store.Get(allowed.Id)!.Clarification!.Resolution!.Reason);
        Assert.Null(store.Get(hidden.Id)!.Clarification);
    }

    private sealed class ReviewFactory : WebApplicationFactory<Program>
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
        public string Token { get; } = Guid.NewGuid().ToString("N");

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = root.FullName,
                            ["paprika:Operations:Mode"] = "shared",
                            ["paprika:Operations:Users:0:Name"] = "reviewer",
                            ["paprika:Operations:Users:0:Token"] = Token,
                            ["paprika:Operations:Users:0:Roles:0"] = "reviewer",
                            ["paprika:Operations:Users:0:Workflows:0"] = "example",
                        }
                    )
            );

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }
}
