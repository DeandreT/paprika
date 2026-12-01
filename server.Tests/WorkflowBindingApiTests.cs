using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace paprika.Tests;

public sealed class WorkflowBindingApiTests
{
    private const string Endpoint = "paprika:OpenAiBaseUrl";
    private const string OriginalEndpoint = "https://original.example.test/v1";
    private const string CurrentEndpoint = "https://current.example.test/v1";
    private const string WorkflowId = "binding-fixture";
    private const string EditPath = "/api/workflows/catalog/workflow/" + WorkflowId + "/1";

    [Fact]
    public async Task APreviouslyMissingExplicitOpenAiDestinationRequiresConsentToBind()
    {
        await using var app = new App();
        using var client = app.Api();
        var store = app.Services.GetRequiredService<Store>();
        var config = app.Services.GetRequiredService<IConfiguration>();
        config[Endpoint] = "not-a-valid-destination";
        var draft = CreateDraft(store, "openai", "local", Simulation.Model);
        Assert.Equal("gpt-6-luna", draft.Workflow!.PageReaderModel);
        Assert.Null(draft.Workflow.PageReaderDestinationHash);
        var original = StoredJson(store);
        var previousDefault = store.Workflows.Catalog().DefaultWorkflow;

        config[Endpoint] = CurrentEndpoint;
        var catalogDraft = (
            await client.GetFromJsonAsync<WorkflowCatalogResponse>("/api/workflows")
        )!.Entries.Single(entry => entry.Id == WorkflowId);
        Assert.True(catalogDraft.PageReaderBindingUnavailable);
        using var ordinary = await client.PutAsJsonAsync(
            EditPath,
            catalogDraft with
            {
                Name = "Name only",
            }
        );
        Assert.Equal(HttpStatusCode.BadRequest, ordinary.StatusCode);
        var error = await ordinary.Content.ReadFromJsonAsync<ApiError>();
        Assert.Contains("pinned OpenAI page reader destination", error!.Error);
        Assert.Equal(original, StoredJson(store));
        Assert.Equal(previousDefault, store.Workflows.Catalog().DefaultWorkflow);

        var deliberate = new EditCatalogRequest(
            draft.Kind,
            draft.Id,
            draft.Version,
            draft.Revision,
            draft.Status,
            "Repaired",
            draft.Description,
            Workflow: draft.Workflow with
            {
                PageReaderDestinationHash = "ignored-client-hash",
            },
            RebindPageReader: true
        );
        using var repaired = await client.PutAsJsonAsync(EditPath, deliberate);
        repaired.EnsureSuccessStatusCode();
        var saved = (await repaired.Content.ReadFromJsonAsync<CatalogEntry>())!;
        Assert.Equal(draft.Revision + 1, saved.Revision);
        Assert.Equal(draft.Workflow.PageReaderModel, saved.Workflow!.PageReaderModel);
        Assert.Equal(
            new Settings(config).PageReaderDestinationHash("openai"),
            saved.Workflow.PageReaderDestinationHash
        );
        Assert.False(saved.PageReaderBindingUnavailable);
        Assert.DoesNotContain("rebindPageReader", StoredJson(store));
        using var published = await client.PostAsJsonAsync(
            EditPath + "/publish",
            new CatalogRevisionRequest(saved.Revision)
        );
        published.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("default")]
    public async Task LegacyClassifierDraftReturnsItsProjectionFromThePutWithoutStoringIt(
        string? alias
    )
    {
        await using var app = new App();
        using var client = app.Api();
        var store = app.Services.GetRequiredService<Store>();
        var draft = CreateDraft(store, null, "openai", "gpt-6-luna");
        using (var db = new SqliteConnection(store.ConnectionString))
        {
            db.Open();
            using var update = db.CreateCommand();
            update.CommandText = """
                UPDATE workflow_catalog SET json=json_set(json,'$.workflow.providerProfile',$alias)
                WHERE kind='workflow' AND id=$id AND version=1
                """;
            update.Parameters.AddWithValue("$alias", (object?)alias ?? DBNull.Value);
            update.Parameters.AddWithValue("$id", WorkflowId);
            Assert.Equal(1, update.ExecuteNonQuery());
        }
        using var edited = await client.PutAsJsonAsync(
            EditPath,
            draft with
            {
                Description = "Unrelated edit",
                Workflow = draft.Workflow! with { ProviderProfile = alias },
            }
        );
        edited.EnsureSuccessStatusCode();
        var response = (await edited.Content.ReadFromJsonAsync<CatalogEntry>())!;
        Assert.Equal(draft.Revision + 1, response.Revision);
        Assert.Equal("openai", response.ResolvedClassifierProvider);
        Assert.Equal(alias, response.Workflow!.ProviderProfile);
        using var raw = JsonDocument.Parse(StoredJson(store));
        Assert.Equal(
            alias,
            raw.RootElement.GetProperty("workflow").GetProperty("providerProfile").GetString()
        );
        Assert.False(raw.RootElement.TryGetProperty("resolvedClassifierProvider", out _));
    }

    [Fact]
    public async Task ChangingConfigurationDuringEditCannotReplaceTheStoredDestination()
    {
        await using var app = new App();
        using var client = app.Api();
        var store = app.Services.GetRequiredService<Store>();
        var draft = CreateDraft(store, "openai", "local", Simulation.Model);
        var originalHash = draft.Workflow!.PageReaderDestinationHash;
        Assert.NotNull(originalHash);
        app.EndpointProvider.ChangeAfterNextRead();

        using var edited = await client.PutAsJsonAsync(
            EditPath,
            draft with
            {
                Name = "Unrelated edit",
            }
        );
        edited.EnsureSuccessStatusCode();
        var saved = (await edited.Content.ReadFromJsonAsync<CatalogEntry>())!;
        Assert.Equal(originalHash, saved.Workflow!.PageReaderDestinationHash);
        Assert.True(saved.PageReaderBindingUnavailable);
        using var raw = JsonDocument.Parse(StoredJson(store));
        Assert.Equal(
            originalHash,
            raw.RootElement.GetProperty("workflow")
                .GetProperty("pageReaderDestinationHash")
                .GetString()
        );
    }

    private static CatalogEntry CreateDraft(
        Store store,
        string? reader,
        string classifier,
        string model
    )
    {
        var seed = store
            .Workflows.Catalog()
            .Entries.Single(entry => entry.Id == "general-logistics");
        return store.Workflows.Create(
            new(
                "workflow",
                WorkflowId,
                "Binding fixture",
                "",
                Workflow: seed.Workflow! with
                {
                    Mode = "live",
                    ProviderProfile = classifier,
                    Model = model,
                    PageReader = reader,
                }
            )
        );
    }

    private static string StoredJson(Store store)
    {
        using var db = new SqliteConnection(store.ConnectionString);
        db.Open();
        using var read = db.CreateCommand();
        read.CommandText =
            "SELECT json FROM workflow_catalog WHERE kind='workflow' AND id=$id AND version=1";
        read.Parameters.AddWithValue("$id", WorkflowId);
        return (string)read.ExecuteScalar()!;
    }

    private sealed class App : WebApplicationFactory<Program>
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "paprika-workflow-binding-" + Guid.NewGuid().ToString("N")
        );
        public EndpointConfig EndpointProvider { get; } = new();

        public HttpClient Api()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration(
                (_, config) =>
                {
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = root,
                            ["paprika:Mode"] = "Simulation",
                            ["paprika:OpenAiApiKey"] = "",
                            ["OPENAI_API_KEY"] = "",
                        }
                    );
                    config.Add(EndpointProvider);
                }
            );

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private sealed class EndpointConfig : ConfigurationProvider, IConfigurationSource
    {
        private int readsUntilChange = -1;

        public EndpointConfig() => Set(Endpoint, OriginalEndpoint);

        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

        public void ChangeAfterNextRead() => readsUntilChange = 1;

        public override bool TryGet(string key, out string? value)
        {
            var found = base.TryGet(key, out value);
            if (
                readsUntilChange > 0
                && key.Equals(Endpoint, StringComparison.OrdinalIgnoreCase)
                && --readsUntilChange == 0
            )
                Set(Endpoint, CurrentEndpoint);
            return found;
        }
    }
}
