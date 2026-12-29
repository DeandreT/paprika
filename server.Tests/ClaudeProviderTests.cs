using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using SkiaSharp;
using Xunit;

namespace paprika.Tests;

public sealed class ClaudeProviderTests
{
    private const string ReaderModel = "claude-sonnet-5-5";
    private const string ClassifierModel = "claude-haiku-5-5";
    private const string OpusModel = "claude-opus-5-5";
    private const string RetiredHaiku = "claude-haiku-4-5-20251001";
    private const string RetiredSonnet = "claude-sonnet-4-6";
    private const string RetiredOpus = "claude-opus-4-6";
    private const string JevImageModel = "jev-1.14.0";
    private const string AzureEndpoint = "https://ocr.example.test";
    private const string AzureOperation = AzureEndpoint + "/operations/fixture";
    private const string ReaderKey = "fake-claude-reader-key";
    private const string ClassifierKey = "fake-claude-classifier-key";
    private const string ReadText =
        "WAREHOUSE RECEIPT\nDOCUMENT NUMBER: R-1006\nSHIPMENT ID: 000047\nRECEIVED TWO CRATES\nNO DAMAGE NOTED";
    private const string Type = "warehouse-receipt";
    private const string WorkflowId = "claude-mixed";
    private const string TessDirectoryVariable = "PAPRIKA_TEST_TESSERACT_DIRECTORY";
    private const string TessVersionVariable = "PAPRIKA_TEST_TESSERACT_VERSION";
    private const string TessShipment = "00824751";

    [Theory]
    [InlineData("ReaderModel", "")]
    [InlineData("ReaderModel", "claude-unsupported")]
    [InlineData("ReaderAllowedModels", OpusModel + ",claude-unsupported")]
    public void InvalidExplicitReaderConfigurationDoesNotEnableChoices(string setting, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["paprika:Anthropic:ApiKey"] = ReaderKey,
                    [$"paprika:Anthropic:{setting}"] = value,
                }
            )
            .Build();
        var settings = new Settings(configuration);
        Assert.Empty(settings.ClaudeReaderModels);
        Assert.False(settings.ClaudeReaderConfigured);
        Assert.True(settings.ClaudeClassifierConfigured);
        Assert.True(settings.AllowsClaudeClassifierModel(OpusModel));
    }

    [Fact]
    public async Task CatalogOffersOnlyTheThreeCurrentModelsAndDefaultsBothStagesToHaiku()
    {
        await using var app = new App(sharedClaudeKey: true);
        using var client = app.CreateApiClient();
        var config = app.Services.GetRequiredService<IConfiguration>();
        config["paprika:Anthropic:ReaderModel"] = null;
        config["paprika:Anthropic:ClassifierModel"] = null;
        var catalog = await Get(client, "/api/workflows");
        foreach (var collection in new[] { "pageReaders", "classifierProviders" })
        {
            var stage = FindProvider(catalog, collection, "claude");
            Assert.Equal(ClassifierModel, Text(stage, "model"));
            Assert.Equal(
                new[] { ClassifierModel, ReaderModel, OpusModel },
                List(stage, "models").Select(model => model.GetString())
            );
            Assert.True(stage.GetProperty("configured").GetBoolean());
        }
        Assert.Equal(0, app.Transport.RequestCount);
    }

    [Theory]
    [InlineData("Reader", "Model", RetiredHaiku)]
    [InlineData("Classifier", "Model", RetiredSonnet)]
    [InlineData("Reader", "AllowedModels", RetiredOpus)]
    [InlineData("Classifier", "AllowedModels", ClassifierModel + "," + RetiredHaiku)]
    public async Task RetiredServerSettingsFailClosedWithoutAdvertisingTheOldId(
        string stage,
        string setting,
        string value
    )
    {
        await using var app = new App(sharedClaudeKey: true);
        using var client = app.CreateApiClient();
        app.Services.GetRequiredService<IConfiguration>()[$"paprika:Anthropic:{stage}{setting}"] =
            value;
        var catalog = await Get(client, "/api/workflows");
        bool reader = stage == "Reader";
        var blocked = FindProvider(
            catalog,
            reader ? "pageReaders" : "classifierProviders",
            "claude"
        );
        var unaffected = FindProvider(
            catalog,
            reader ? "classifierProviders" : "pageReaders",
            "claude"
        );
        Assert.False(blocked.GetProperty("configured").GetBoolean());
        Assert.Empty(List(blocked, "models"));
        Assert.True(unaffected.GetProperty("configured").GetBoolean());
        Assert.Equal(3, List(unaffected, "models").Length);
        Assert.DoesNotContain(RetiredHaiku, catalog.GetRawText());
        Assert.DoesNotContain(RetiredSonnet, catalog.GetRawText());
        Assert.DoesNotContain(RetiredOpus, catalog.GetRawText());
        using var reject = await client.PostAsJsonAsync(
            "/api/workflows/catalog",
            WorkflowRequest(
                WorkflowId,
                "claude",
                "claude",
                release: "logistics",
                claudeReaderModel: ReaderModel,
                claudeModel: ClassifierModel
            )
        );
        Assert.Equal(HttpStatusCode.BadRequest, reject.StatusCode);
        Assert.Equal(0, app.Transport.RequestCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OmittedOrNullClaudeModelsUseStageDefaultsAndStaySaved(bool omit)
    {
        await using var app = new App(sharedClaudeKey: true);
        using var client = app.CreateApiClient();
        var body = JsonSerializer
            .SerializeToNode(
                WorkflowRequest(WorkflowId, "claude", "claude", release: "logistics"),
                Contract.Json
            )!
            .AsObject();
        var config = body["workflow"]!.AsObject();
        foreach (var property in new[] { "model", "pageReaderModel" })
        {
            if (omit)
                config.Remove(property);
            else
                config[property] = null;
        }
        using var created = await client.PostAsJsonAsync("/api/workflows/catalog", body);
        var draft = await Read(created);
        AssertClaudePins(draft, ReaderModel, ClassifierModel);

        var configuration = app.Services.GetRequiredService<IConfiguration>();
        configuration["paprika:Anthropic:ReaderModel"] = OpusModel;
        configuration["paprika:Anthropic:ClassifierModel"] = OpusModel;
        var catalog = await Get(client, "/api/workflows");
        var reader = FindProvider(catalog, "pageReaders", "claude");
        var classifier = FindProvider(catalog, "classifierProviders", "claude");
        foreach (var stage in new[] { reader, classifier })
        {
            Assert.Equal(OpusModel, Text(stage, "model"));
            Assert.Equal(
                new[] { ClassifierModel, ReaderModel, OpusModel },
                List(stage, "models").Select(model => model.GetString())
            );
            Assert.True(stage.GetProperty("configured").GetBoolean());
        }
        Assert.False(FindProvider(catalog, "pageReaders", "azure").TryGetProperty("models", out _));
        Assert.False(
            FindProvider(catalog, "classifierProviders", "jev").TryGetProperty("models", out _)
        );
        var reopened = FindWorkflow(catalog, WorkflowId);
        AssertClaudePins(reopened, ReaderModel, ClassifierModel);
        Assert.False(reopened.TryGetProperty("pageReaderBindingUnavailable", out _));
        Assert.False(reopened.TryGetProperty("classifierBindingUnavailable", out _));

        var edited = JsonNode.Parse(reopened.GetRawText())!;
        edited["description"] = "An unrelated edit after the defaults changed.";
        var path = $"/api/workflows/catalog/workflow/{WorkflowId}/1";
        using var saved = await client.PutAsJsonAsync(path, edited);
        var savedDraft = await Read(saved);
        AssertClaudePins(savedDraft, ReaderModel, ClassifierModel);
        var published = await CatalogAction(client, path, "publish", savedDraft);
        AssertClaudePins(published, ReaderModel, ClassifierModel);
        Assert.Empty(app.Transport.Calls);
    }

    [Fact]
    public async Task ExistingDraftWithoutModelFieldsUsesCurrentDefaultsAtPublication()
    {
        await using var app = new App();
        using var client = app.CreateApiClient();
        using var created = await client.PostAsJsonAsync(
            "/api/workflows/catalog",
            WorkflowRequest(WorkflowId, "claude", "claude", release: "logistics")
        );
        var draft = await Read(created);
        using (var db = OpenDatabase(app))
        using (var change = db.CreateCommand())
        {
            change.CommandText = """
                UPDATE workflow_catalog
                SET json = json_remove(json, '$.workflow.model', '$.workflow.pageReaderModel')
                WHERE id = $id AND kind = 'workflow' AND version = 1
                """;
            change.Parameters.AddWithValue("$id", WorkflowId);
            Assert.Equal(1, change.ExecuteNonQuery());
        }
        var reopened = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId);
        Assert.False(reopened.TryGetProperty("pageReaderBindingUnavailable", out _));
        Assert.False(reopened.TryGetProperty("classifierBindingUnavailable", out _));
        var published = await CatalogAction(
            client,
            $"/api/workflows/catalog/workflow/{WorkflowId}/1",
            "publish",
            draft
        );
        AssertClaudePins(published, ReaderModel, ClassifierModel);
        Assert.Empty(app.Transport.Calls);
    }

    [Theory]
    [InlineData("claude", OpusModel)]
    [InlineData("jev", "jev-latest")]
    public async Task StoredRepairFlagAllowsAnExplicitApprovedClaudeSelection(
        string previousClassifier,
        string previousModel
    )
    {
        await using var app = new App(sharedClaudeKey: true);
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", previousClassifier, claudeModel: previousModel);
        var original = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId);
        var configuration = app.Services.GetRequiredService<IConfiguration>();
        configuration["paprika:JevModel"] = "jev-updated";
        var path = $"/api/workflows/catalog/workflow/{WorkflowId}";
        await CatalogAction(client, path + "/1", "versions", original);
        // Older servers marked copied drafts for repair when their pin differed from the default.
        if (previousClassifier == "claude")
        {
            using var db = OpenDatabase(app);
            using var change = db.CreateCommand();
            change.CommandText = """
                UPDATE workflow_catalog
                SET json = json_set(json, '$.classifierBindingNeedsRepair', json('true'))
                WHERE id = $id AND kind = 'workflow' AND version = 2
                """;
            change.Parameters.AddWithValue("$id", WorkflowId);
            Assert.Equal(1, change.ExecuteNonQuery());
        }
        configuration["paprika:Anthropic:ClassifierAllowedModels"] =
            $"{ClassifierModel},{ReaderModel}";
        var blocked = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId, version: 2);
        Assert.True(blocked.GetProperty("classifierBindingNeedsRepair").GetBoolean());
        Assert.Equal(previousModel, Text(blocked.GetProperty("workflow"), "model"));

        var edit = JsonNode.Parse(blocked.GetRawText())!;
        edit["workflow"]!["providerProfile"] = "claude";
        edit["workflow"]!.AsObject().Remove("model");
        using var omitted = await client.PutAsJsonAsync(path + "/2", edit);
        Assert.Equal(HttpStatusCode.BadRequest, omitted.StatusCode);
        edit["workflow"]!["model"] = OpusModel;
        using var disallowed = await client.PutAsJsonAsync(path + "/2", edit);
        Assert.Equal(HttpStatusCode.BadRequest, disallowed.StatusCode);

        edit["workflow"]!["model"] = ReaderModel;
        using var repaired = await client.PutAsJsonAsync(path + "/2", edit);
        var saved = await Read(repaired);
        AssertClaudePins(saved, ReaderModel, ReaderModel);
        Assert.False(saved.TryGetProperty("classifierBindingNeedsRepair", out _));
        var published = await CatalogAction(client, path + "/2", "publish", saved);
        AssertClaudePins(published, ReaderModel, ReaderModel);
        var retained = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId);
        Assert.Equal(
            original.GetProperty("workflow").GetRawText(),
            retained.GetProperty("workflow").GetRawText()
        );
        Assert.Equal(
            original.GetProperty("revision").GetInt32(),
            retained.GetProperty("revision").GetInt32()
        );
        Assert.Empty(app.Transport.Calls);
    }

    [Theory]
    [InlineData("local", Simulation.Model)]
    [InlineData("jev-image", JevImageModel)]
    public async Task FlaggedDraftUsesNormalValidationForExplicitClassifierWithClaudeReader(
        string classifier,
        string model
    )
    {
        await using var app = new App(readerKey: true, jevImage: true);
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "jev");
        var original = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId);
        app.Services.GetRequiredService<IConfiguration>()["paprika:JevModel"] = "jev-updated";
        var path = $"/api/workflows/catalog/workflow/{WorkflowId}";
        await CatalogAction(client, path + "/1", "versions", original);
        var draft = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId, version: 2);
        Assert.True(draft.GetProperty("classifierBindingNeedsRepair").GetBoolean());

        var edit = JsonNode.Parse(draft.GetRawText())!;
        var config = edit["workflow"]!.AsObject();
        config["model"] = model;
        foreach (var invalidProfile in new string?[] { null, "default", "unknown" })
        {
            config["providerProfile"] = invalidProfile;
            using var invalid = await client.PutAsJsonAsync(path + "/2", edit);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        config["providerProfile"] = classifier;
        config.Remove("pageReader");
        config.Remove("pageReaderModel");
        using var missingReader = await client.PutAsJsonAsync(path + "/2", edit);
        Assert.Equal(HttpStatusCode.BadRequest, missingReader.StatusCode);
        Assert.Contains("explicit page reader", await missingReader.Content.ReadAsStringAsync());

        config["pageReader"] = "claude";
        config["pageReaderModel"] = ReaderModel;
        using var repaired = await client.PutAsJsonAsync(path + "/2", edit);
        var saved = await Read(repaired);
        Assert.False(saved.TryGetProperty("classifierBindingNeedsRepair", out _));
        var published = await CatalogAction(client, path + "/2", "publish", saved);
        Assert.Equal(ReaderModel, Text(published.GetProperty("workflow"), "pageReaderModel"));
        Assert.Equal(classifier, Text(published.GetProperty("workflow"), "providerProfile"));
        Assert.Equal(model, Text(published.GetProperty("workflow"), "model"));
        Assert.Equal(
            original.GetRawText(),
            FindWorkflow(await Get(client, "/api/workflows"), WorkflowId).GetRawText()
        );
        Assert.Empty(app.Transport.Calls);
    }

    [Fact]
    public async Task DifferentWorkflowsAndVersionsUseTheirOwnPinsOnTheSameServer()
    {
        const string other = "distinct-selected-models";
        await using var app = new App(sharedClaudeKey: true);
        using var client = app.CreateApiClient();
        await PublishWorkflow(
            client,
            "claude",
            "claude",
            claudeModel: OpusModel,
            claudeReaderModel: OpusModel
        );
        await PublishWorkflow(
            client,
            "claude",
            "claude",
            id: other,
            claudeModel: ReaderModel,
            claudeReaderModel: ClassifierModel
        );
        app.Transport.ExpectedReaderModel = OpusModel;
        app.Transport.ExpectedClassifierModel = OpusModel;
        app.Transport.CombinedResponse = (call, _) =>
            call == 1
                ? new("temporary refusal", "refusal")
                : new(
                    JsonSerializer.Serialize(
                        new
                        {
                            status = "transcribed",
                            text = ReadText,
                            documentType = Type,
                            boundary = "start",
                        }
                    )
                );
        var image = ReceiptImage();
        var first = await Upload(client, WorkflowId, ("receipt.png", image));
        var firstId = Text(first, "id");
        var failed = await Finish(client, firstId);
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains("refused", Text(failed, "error"));
        AssertClaudePins(failed, OpusModel, OpusModel);

        var configuration = app.Services.GetRequiredService<IConfiguration>();
        configuration["paprika:Anthropic:ReaderModel"] = ClassifierModel;
        configuration["paprika:Anthropic:ClassifierModel"] = ReaderModel;
        var saved = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId);
        AssertClaudePins(saved, OpusModel, OpusModel);
        var path = $"/api/workflows/catalog/workflow/{WorkflowId}";
        var next = await CatalogAction(client, path + "/1", "versions", saved);
        AssertClaudePins(next, OpusModel, OpusModel);
        var nextBody = JsonNode.Parse(next.GetRawText())!;
        nextBody["workflow"]!["pageReaderModel"] = ClassifierModel;
        nextBody["workflow"]!["model"] = ReaderModel;
        using var edit = await client.PutAsJsonAsync(path + "/2", nextBody);
        var publishedNext = await CatalogAction(client, path + "/2", "publish", await Read(edit));
        AssertClaudePins(publishedNext, ClassifierModel, ReaderModel);

        using var retry = await client.PostAsync($"/api/packets/{firstId}/retry", null);
        retry.EnsureSuccessStatusCode();
        var finished = await Finish(client, firstId);
        Assert.Equal("review", Text(finished, "status"));
        AssertClaudePins(finished, OpusModel, OpusModel);
        Assert.DoesNotContain("private-mock", finished.GetRawText());
        Assert.Equal(
            failed.GetProperty("workflow").GetRawText(),
            finished.GetProperty("workflow").GetRawText()
        );
        using var reprocess = await client.PostAsJsonAsync(
            $"/api/packets/{firstId}/reprocess",
            new { revision = finished.GetProperty("revision").GetInt32() }
        );
        var retained = await Finish(client, Text(await Read(reprocess), "id"));
        Assert.Equal("review", Text(retained, "status"));
        AssertClaudePins(retained, OpusModel, OpusModel);
        Assert.Equal(Text(finished, "workflowSha256"), Text(retained, "workflowSha256"));
        Assert.Equal(
            Text(finished.GetProperty("workflow"), "hash"),
            Text(retained.GetProperty("workflow"), "hash")
        );

        app.Transport.ExpectedReaderModel = ClassifierModel;
        app.Transport.ExpectedClassifierModel = ReaderModel;
        var different = await Upload(client, other, ("receipt.png", image));
        var otherFinished = await Finish(client, Text(different, "id"));
        Assert.Equal("review", Text(otherFinished, "status"));
        AssertClaudePins(otherFinished, ClassifierModel, ReaderModel);
        using var form = UploadForm(WorkflowId, [("receipt.png", image)], version: 2);
        using var accepted = await client.PostAsync("/api/packets", form);
        var latest = await Finish(client, Text(await Read(accepted), "id"));
        Assert.Equal("review", Text(latest, "status"));
        AssertClaudePins(latest, ClassifierModel, ReaderModel);
        Assert.Equal(2, latest.GetProperty("workflow").GetProperty("version").GetInt32());
        Assert.Equal(
            new[]
            {
                "claude-combined",
                "claude-combined",
                "claude-combined",
                "claude-reader",
                "claude-classifier",
                "claude-reader",
                "claude-classifier",
            },
            app.Transport.Calls
        );
        Assert.Null(app.Transport.Failure);
    }

    [Theory]
    [InlineData("pageReaderModel", "claude-arbitrary", "reader", false)]
    [InlineData("pageReaderModel", OpusModel, "reader", true)]
    [InlineData("model", "gpt-6-luna", "classifier", false)]
    [InlineData("model", OpusModel, "classifier", true)]
    [InlineData("pageReaderModel", RetiredHaiku, "reader", false)]
    [InlineData("pageReaderModel", RetiredSonnet, "reader", false)]
    [InlineData("model", RetiredHaiku, "classifier", false)]
    [InlineData("model", RetiredSonnet, "classifier", false)]
    [InlineData("model", RetiredOpus, "classifier", false)]
    [InlineData("model", "claude-haiku-4-5", "classifier", false)]
    public async Task DraftWritesRejectUnsupportedOrForbiddenIds(
        string property,
        string value,
        string stage,
        bool restrict
    )
    {
        await using var app = new App(sharedClaudeKey: true);
        using var client = app.CreateApiClient();
        var configuration = app.Services.GetRequiredService<IConfiguration>();
        if (restrict)
        {
            configuration["paprika:Anthropic:ReaderAllowedModels:0"] = ReaderModel;
            configuration["paprika:Anthropic:ClassifierAllowedModels"] = ClassifierModel;
        }
        var body = JsonSerializer.SerializeToNode(
            WorkflowRequest(WorkflowId, "claude", "claude", release: "logistics"),
            Contract.Json
        )!;
        body["workflow"]![property] = value;
        using var rejectedCreate = await client.PostAsJsonAsync("/api/workflows/catalog", body);
        await AssertModelRejection(rejectedCreate);

        body["workflow"]![property] = property == "model" ? ClassifierModel : ReaderModel;
        using var created = await client.PostAsJsonAsync("/api/workflows/catalog", body);
        var saved = await Read(created);
        var edit = JsonNode.Parse(saved.GetRawText())!;
        edit["workflow"]![property] = value;
        using var rejectedEdit = await client.PutAsJsonAsync(
            $"/api/workflows/catalog/workflow/{WorkflowId}/1",
            edit
        );
        await AssertModelRejection(rejectedEdit);
        var reopened = FindWorkflow(await Get(client, "/api/workflows"), WorkflowId);
        Assert.Equal(saved.GetRawText(), reopened.GetRawText());
        Assert.Equal(0, app.Transport.RequestCount);

        async Task AssertModelRejection(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains(stage, Text(error.RootElement, "error"));
            Assert.DoesNotContain(value, error.RootElement.GetRawText());
        }
    }

    [Fact]
    public async Task RetiredPublishedPinsBlockNewWorkAndRemainAvailableForReviewAndRepair()
    {
        await using var app = new App(readerKey: true, classifierKey: true);
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "claude");
        var image = ReceiptImage();
        var existing = await Upload(client, WorkflowId, ("receipt.png", image));
        var existingId = Text(existing, "id");
        var review = await Finish(client, existingId);
        Assert.Equal("review", Text(review, "status"));
        var store = app.Services.GetRequiredService<Store>();
        var packet = store.Get(existingId)!;
        var legacy = WorkflowRegistry.WithHash(
            packet.EffectiveWorkflow with
            {
                PageReaderModel = RetiredHaiku,
                Model = RetiredSonnet,
            }
        );
        packet.Workflow = legacy;
        store.Save(packet);
        // Emulate a catalog row saved before the upgrade without teaching this API to create old pins.
        using (var db = OpenDatabase(app))
        using (var change = db.CreateCommand())
        {
            change.CommandText = """
                UPDATE workflow_catalog
                SET json = json_set(json, '$.workflow.pageReaderModel', $reader, '$.workflow.model', $classifier)
                WHERE kind = 'workflow' AND id = $id AND version = 1
                """;
            change.Parameters.AddWithValue("$reader", RetiredHaiku);
            change.Parameters.AddWithValue("$classifier", RetiredSonnet);
            change.Parameters.AddWithValue("$id", WorkflowId);
            Assert.Equal(1, change.ExecuteNonQuery());
        }
        var retryable = new Packet
        {
            Name = "Pending historical packet",
            Status = "failed",
            Mode = "live",
            Workflow = legacy,
            Sources = packet.Sources,
        };
        store.Save(retryable);
        int requestsBefore = app.Transport.RequestCount;
        var catalog = await Get(client, "/api/workflows");
        var previousDefault = catalog.GetProperty("defaultWorkflow").GetRawText();
        var original = FindWorkflow(catalog, WorkflowId);
        AssertClaudePins(original, RetiredHaiku, RetiredSonnet);
        Assert.True(original.GetProperty("pageReaderBindingUnavailable").GetBoolean());
        Assert.True(original.GetProperty("classifierBindingUnavailable").GetBoolean());
        using var retiredDefault = await client.PutAsJsonAsync(
            "/api/workflows/default",
            new VersionRef(WorkflowId, 1)
        );
        Assert.Equal(HttpStatusCode.BadRequest, retiredDefault.StatusCode);
        Assert.Contains(
            "pinned Claude reader model",
            await retiredDefault.Content.ReadAsStringAsync()
        );
        Assert.Equal(
            previousDefault,
            (await Get(client, "/api/workflows")).GetProperty("defaultWorkflow").GetRawText()
        );
        using var upload = UploadForm(WorkflowId, [("receipt.png", image)]);
        using var denied = await client.PostAsync("/api/packets", upload);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        using var deniedReplay = await client.PostAsJsonAsync(
            $"/api/packets/{existingId}/reprocess",
            new { revision = packet.Revision }
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, deniedReplay.StatusCode);
        using var retry = await client.PostAsync($"/api/packets/{retryable.Id}/retry", null);
        retry.EnsureSuccessStatusCode();
        var failed = await Finish(client, retryable.Id);
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains("pinned Claude reader model", Text(failed, "error"));
        AssertClaudePins(failed, RetiredHaiku, RetiredSonnet);
        Assert.Equal(requestsBefore, app.Transport.RequestCount);

        using var approval = await client.PutAsJsonAsync(
            $"/api/packets/{existingId}/review",
            new ReviewRequest(packet.Revision, packet.Documents, true)
        );
        var approved = await Read(approval);
        Assert.Equal("approved", Text(approved, "status"));
        AssertClaudePins(approved, RetiredHaiku, RetiredSonnet);
        Assert.Equal(legacy.Hash, Text(approved.GetProperty("workflow"), "hash"));
        using var export = await client.GetAsync($"/api/packets/{existingId}/export");
        export.EnsureSuccessStatusCode();
        Assert.Equal("application/zip", export.Content.Headers.ContentType?.MediaType);

        var path = $"/api/workflows/catalog/workflow/{WorkflowId}";
        var draft = await CatalogAction(client, path + "/1", "versions", original);
        AssertClaudePins(draft, RetiredHaiku, RetiredSonnet);
        using var stalePublish = await client.PostAsJsonAsync(
            path + "/2/publish",
            new { revision = 1 }
        );
        Assert.Equal(HttpStatusCode.BadRequest, stalePublish.StatusCode);
        var edit = JsonNode.Parse(draft.GetRawText())!;
        edit["workflow"]!["pageReaderModel"] = null;
        edit["workflow"]!["model"] = null;
        using var implicitRepair = await client.PutAsJsonAsync(path + "/2", edit);
        Assert.Equal(HttpStatusCode.BadRequest, implicitRepair.StatusCode);
        edit["workflow"]!["pageReaderModel"] = ReaderModel;
        edit["workflow"]!["model"] = RetiredSonnet;
        using var incompleteRepair = await client.PutAsJsonAsync(path + "/2", edit);
        Assert.Equal(HttpStatusCode.BadRequest, incompleteRepair.StatusCode);
        edit["workflow"]!["model"] = ClassifierModel;
        using var bothRepaired = await client.PutAsJsonAsync(path + "/2", edit);
        var published = await CatalogAction(
            client,
            path + "/2",
            "publish",
            await Read(bothRepaired)
        );
        AssertClaudePins(published, ReaderModel, ClassifierModel);
        using var newDefault = await client.PutAsJsonAsync(
            "/api/workflows/default",
            new VersionRef(WorkflowId, 2)
        );
        newDefault.EnsureSuccessStatusCode();
        var updatedCatalog = await Get(client, "/api/workflows");
        Assert.Equal(
            new VersionRef(WorkflowId, 2),
            updatedCatalog.GetProperty("defaultWorkflow").Deserialize<VersionRef>(Contract.Json)
        );
        Assert.Equal(original.GetRawText(), FindWorkflow(updatedCatalog, WorkflowId).GetRawText());
        Assert.Equal(requestsBefore, app.Transport.RequestCount);

        using var rerun = await client.PostAsJsonAsync(
            $"/api/packets/{existingId}/reprocess",
            new
            {
                revision = approved.GetProperty("revision").GetInt32(),
                workflowId = WorkflowId,
                workflowVersion = 2,
            }
        );
        var repaired = await Finish(client, Text(await Read(rerun), "id"));
        Assert.Equal("review", Text(repaired, "status"));
        AssertClaudePins(repaired, ReaderModel, ClassifierModel);
        Assert.Equal(requestsBefore + 2, app.Transport.RequestCount);
        var retained = await Get(client, $"/api/packets/{existingId}");
        Assert.Equal(
            approved.GetProperty("workflow").GetRawText(),
            retained.GetProperty("workflow").GetRawText()
        );
        Assert.Equal(Text(approved, "workflowSha256"), Text(retained, "workflowSha256"));
        Assert.Null(app.Transport.Failure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExcludedDefaultRequiresASelectionAndBlocksOnlyTheRevokedStage(
        bool restrictReader
    )
    {
        await using var app = new App(sharedClaudeKey: true, sameClaudeModel: true);
        app.Transport.CombinedResponse = (_, _) => new("temporary refusal", "refusal");
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "claude", claudeModel: ReaderModel);
        var selected = new VersionRef(WorkflowId, 1);
        using var originalDefault = await client.PutAsJsonAsync("/api/workflows/default", selected);
        originalDefault.EnsureSuccessStatusCode();
        var image = ReceiptImage();
        var accepted = await Upload(client, WorkflowId, ("receipt.png", image));
        var id = Text(accepted, "id");
        var failed = await Finish(client, id);
        Assert.Contains("refused", Text(failed, "error"));

        var stage = restrictReader ? "Reader" : "Classifier";
        app.Services.GetRequiredService<IConfiguration>()[
            $"paprika:Anthropic:{stage}AllowedModels"
        ] = OpusModel;
        var catalog = await Get(client, "/api/workflows");
        Assert.Equal(
            selected,
            catalog.GetProperty("defaultWorkflow").Deserialize<VersionRef>(Contract.Json)
        );
        using var blockedDefault = await client.PutAsJsonAsync("/api/workflows/default", selected);
        Assert.Equal(HttpStatusCode.BadRequest, blockedDefault.StatusCode);
        Assert.Contains(
            $"pinned Claude {stage.ToLowerInvariant()} model",
            await blockedDefault.Content.ReadAsStringAsync()
        );
        var stageInfo = FindProvider(
            catalog,
            restrictReader ? "pageReaders" : "classifierProviders",
            "claude"
        );
        Assert.Equal(ReaderModel, Text(stageInfo, "model"));
        Assert.True(stageInfo.GetProperty("configured").GetBoolean());
        Assert.Equal(OpusModel, Assert.Single(List(stageInfo, "models")).GetString());
        var pinned = FindWorkflow(catalog, WorkflowId);
        AssertClaudePins(pinned, ReaderModel, ReaderModel);
        Assert.Equal(restrictReader, pinned.TryGetProperty("pageReaderBindingUnavailable", out _));
        Assert.Equal(!restrictReader, pinned.TryGetProperty("classifierBindingUnavailable", out _));

        var newBody = JsonSerializer.SerializeToNode(
            WorkflowRequest("needs-choice", "claude", "claude", claudeModel: ReaderModel),
            Contract.Json
        )!;
        var field = restrictReader ? "pageReaderModel" : "model";
        newBody["workflow"]![field] = null;
        using var noDefault = await client.PostAsJsonAsync("/api/workflows/catalog", newBody);
        Assert.Equal(HttpStatusCode.BadRequest, noDefault.StatusCode);
        Assert.Contains("approved", await noDefault.Content.ReadAsStringAsync());

        using var staleForm = UploadForm(WorkflowId, [("receipt.png", image)]);
        using var staleIntake = await client.PostAsync("/api/packets", staleForm);
        Assert.Equal(
            restrictReader ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadRequest,
            staleIntake.StatusCode
        );
        using var retry = await client.PostAsync($"/api/packets/{id}/retry", null);
        retry.EnsureSuccessStatusCode();
        var blocked = await Finish(client, id);
        Assert.Equal("failed", Text(blocked, "status"));
        Assert.Contains($"pinned Claude {stage.ToLowerInvariant()} model", Text(blocked, "error"));
        AssertClaudePins(blocked, ReaderModel, ReaderModel);
        Assert.Equal("claude-combined", Assert.Single(app.Transport.Calls));

        var path = $"/api/workflows/catalog/workflow/{WorkflowId}";
        var draft = await CatalogAction(client, path + "/1", "versions", pinned);
        var staleDraftField = restrictReader
            ? "pageReaderBindingUnavailable"
            : "classifierBindingUnavailable";
        Assert.True(draft.GetProperty(staleDraftField).GetBoolean());
        using var stalePublish = await client.PostAsJsonAsync(
            path + "/2/publish",
            new { revision = 1 }
        );
        Assert.Equal(HttpStatusCode.BadRequest, stalePublish.StatusCode);
        var repaired = JsonNode.Parse(draft.GetRawText())!;
        repaired["workflow"]![field] = OpusModel;
        using var edit = await client.PutAsJsonAsync(path + "/2", repaired);
        var published = await CatalogAction(client, path + "/2", "publish", await Read(edit));
        var expectedReader = restrictReader ? OpusModel : ReaderModel;
        var expectedClassifier = restrictReader ? ReaderModel : OpusModel;
        AssertClaudePins(published, expectedReader, expectedClassifier);
        app.Transport.ExpectedReaderModel = expectedReader;
        app.Transport.ExpectedClassifierModel = expectedClassifier;
        using var eligibleForm = UploadForm(WorkflowId, [("receipt.png", image)], version: 2);
        using var eligibleIntake = await client.PostAsync("/api/packets", eligibleForm);
        var finished = await Finish(client, Text(await Read(eligibleIntake), "id"));
        Assert.Equal("review", Text(finished, "status"));
        AssertClaudePins(finished, expectedReader, expectedClassifier);
        Assert.Equal(
            new[] { "claude-combined", "claude-reader", "claude-classifier" },
            app.Transport.Calls
        );
        Assert.Null(app.Transport.Failure);
    }

    [Theory]
    [InlineData("claude", "local", "claude-reader")]
    [InlineData("claude", "jev", "claude-reader,jev")]
    [InlineData("claude", "jev-image", "claude-reader,jev-image")]
    [InlineData("azure", "claude", "azure-submit,azure-poll,claude-classifier")]
    [InlineData("openai", "claude", "openai-reader,claude-classifier")]
    [InlineData("claude", "claude", "claude-reader,claude-classifier")]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task PublishedStagesMixIndependently(
        string reader,
        string classifier,
        string expectedCalls
    )
    {
        await using var app = new App(
            readerKey: reader == "claude",
            classifierKey: classifier == "claude",
            jev: classifier == "jev",
            openAi: reader == "openai",
            azure: reader == "azure",
            jevImage: classifier == "jev-image"
        );
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, reader, classifier);
        var catalog = await Get(client, "/api/workflows");
        var claudeReader = FindProvider(catalog, "pageReaders", "claude");
        var claudeClassifier = FindProvider(catalog, "classifierProviders", "claude");
        Assert.Equal(reader == "claude", claudeReader.GetProperty("configured").GetBoolean());
        Assert.Equal(
            classifier == "claude",
            claudeClassifier.GetProperty("configured").GetBoolean()
        );
        Assert.Equal(ReaderModel, Text(claudeReader, "model"));
        Assert.Equal(ClassifierModel, Text(claudeClassifier, "model"));
        AssertSecretsAbsent(catalog);

        var packet = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var finished = await Finish(client, Text(packet, "id"));
        Assert.Equal("review", Text(finished, "status"));
        var page = Assert.Single(List(finished, "pages"));
        Assert.Equal(ReadText, Text(page, "text"));
        Assert.Equal(Type, Text(Assert.Single(List(finished, "documents")), "type"));
        Assert.Contains(List(finished, "identifierCandidates"), candidate =>
            Text(candidate, "kind") == "shipment" && Text(candidate, "value") == "000047"
        );
        Assert.Equal("", Text(Assert.Single(List(finished, "documents")), "businessReference"));
        var pinned = finished.GetProperty("workflow");
        Assert.Equal(reader, Text(pinned, "pageReader"));
        Assert.Equal(classifier, Text(pinned, "providerProfile"));
        if (reader == "claude")
            Assert.Equal(ReaderModel, Text(pinned, "pageReaderModel"));
        if (classifier == "claude")
            Assert.Equal(ClassifierModel, Text(pinned, "model"));
        AssertSecretsAbsent(finished);
        Assert.Equal(expectedCalls.Split(','), app.Transport.Calls);
        Assert.Null(app.Transport.Failure);

        if (classifier == "claude")
        {
            Assert.Equal(ReadText, Assert.Single(app.Transport.CurrentTexts));
            var store = app.Services.GetRequiredService<Store>();
            var saved = store.Get(Text(packet, "id"))!;
            using var db = new SqliteConnection(store.ConnectionString);
            db.Open();
            using var tx = db.BeginTransaction();
            var prediction = Assert.Single(PagePredictionEvidence.Read(db, tx, saved));
            Assert.Equal(Text(page, "id"), prediction.PageId);
            Assert.Equal(Text(pinned, "hash"), prediction.WorkflowHash);
            Assert.Equal("claude", prediction.Provider);
            Assert.Equal(ClassifierModel, prediction.RequestedModel);
            Assert.Equal(ClassifierModel, prediction.Model);
            Assert.Null(prediction.Confidence);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", ProviderRequestContracts.Category)]
    public async Task SharedClaudeConnectionReadsAndClassifiesEachMissingPageOnce(
        bool retryAfterFailure
    )
    {
        await using var app = new App(sharedClaudeKey: true, sameClaudeModel: true);
        app.Transport.CombinedResponse = (number, context) =>
        {
            var previous = Text(context, "previousPage");
            if (retryAfterFailure && number == 2)
                return new("""{"status":"transcribed","text":"uncommitted text"}""");
            return new(
                JsonSerializer.Serialize(
                    new
                    {
                        status = "transcribed",
                        text = ReadText,
                        documentType = number == (retryAfterFailure ? 4 : 3) ? "unknown" : Type,
                        boundary = previous.Length == 0 ? "start" : "continuation",
                    }
                )
            );
        };
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "claude", claudeModel: ReaderModel);
        var image = ReceiptImage();
        var accepted = await Upload(
            client,
            WorkflowId,
            ("two-scan-pages.pdf", ScannedPdf(image)),
            ("receipt.png", image)
        );
        var id = Text(accepted, "id");
        var finished = await Finish(client, id);
        string? checkpointId = null;
        if (retryAfterFailure)
        {
            Assert.Equal("failed", Text(finished, "status"));
            Assert.Contains("invalid or unsupported", Text(finished, "error"));
            var checkpoint = Assert.Single(List(finished, "pages"));
            Assert.Equal(ReadText, Text(checkpoint, "text"));
            Assert.Equal(Type, Text(checkpoint, "predictedType"));
            checkpointId = Text(checkpoint, "id");
            Assert.DoesNotContain("uncommitted text", finished.GetRawText());
            using var retry = await client.PostAsync($"/api/packets/{id}/retry", null);
            retry.EnsureSuccessStatusCode();
            finished = await Finish(client, id);
        }

        Assert.Equal("review", Text(finished, "status"));
        var pages = List(finished, "pages");
        Assert.Equal(new[] { 1, 2, 1 }, pages.Select(p => p.GetProperty("pageNumber").GetInt32()));
        Assert.Equal(Text(pages[0], "sourceId"), Text(pages[1], "sourceId"));
        Assert.NotEqual(Text(pages[0], "sourceId"), Text(pages[2], "sourceId"));
        Assert.All(pages, page => Assert.Equal(ReadText, Text(page, "text")));
        if (checkpointId is not null)
            Assert.Equal(checkpointId, Text(pages[0], "id"));
        var docs = List(finished, "documents");
        Assert.Equal(new[] { Type, "unknown" }, docs.Select(d => Text(d, "type")));
        Assert.Equal(
            pages.Take(2).Select(p => Text(p, "id")),
            List(docs[0], "pageIds").Select(p => p.GetString())
        );
        Assert.Equal(Text(pages[2], "id"), Assert.Single(List(docs[1], "pageIds")).GetString());
        Assert.Contains(List(finished, "identifierCandidates"), candidate =>
            Text(candidate, "kind") == "shipment" && Text(candidate, "value") == "000047"
        );
        Assert.Equal(
            Enumerable.Repeat("claude-combined", retryAfterFailure ? 4 : 3),
            app.Transport.Calls
        );
        Assert.Equal(
            retryAfterFailure ? new[] { "", ReadText, ReadText, "" } : new[] { "", ReadText, "" },
            app.Transport.PreviousTexts
        );
        using var db = OpenDatabase(app);
        using var tx = db.BeginTransaction(deferred: true);
        var saved = app.Services.GetRequiredService<Store>().Get(id)!;
        var receipts = PagePredictionEvidence.Read(db, tx, saved);
        Assert.Equal(pages.Select(p => Text(p, "id")), receipts.Select(r => r.PageId));
        Assert.All(receipts, receipt =>
        {
            Assert.Equal("claude", receipt.Provider);
            Assert.Equal(ReaderModel, receipt.RequestedModel);
            Assert.Equal(ReaderModel, receipt.Model);
            Assert.Equal("claude-read-and-classify", receipt.Operation);
        });
        Assert.Null(app.Transport.Failure);
    }

    [Fact]
    public async Task SameClaudeModelUsesBothScopedKeysWhenTheyDiffer()
    {
        await using var app = new App(readerKey: true, classifierKey: true, sameClaudeModel: true);
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "claude", claudeModel: ReaderModel);
        var accepted = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var finished = await Finish(client, Text(accepted, "id"));
        Assert.Equal("review", Text(finished, "status"));
        Assert.Equal(Type, Text(Assert.Single(List(finished, "documents")), "type"));
        Assert.Equal(new[] { "claude-reader", "claude-classifier" }, app.Transport.Calls);
        Assert.Equal(ReadText, Assert.Single(app.Transport.CurrentTexts));
        Assert.Null(app.Transport.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedReadCanBeClassifiedOnlyWhileItsReaderPinIsAllowed(bool revokeReader)
    {
        await using var app = new App(sharedClaudeKey: true, sameClaudeModel: true);
        app.Transport.CombinedResponse = (_, _) => new("refused private output", "refusal");
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "claude", claudeModel: ReaderModel);
        var accepted = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var id = Text(accepted, "id");
        var failed = await Finish(client, id);
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains("refused", Text(failed, "error"));
        Assert.DoesNotContain("refused private output", failed.GetRawText());
        Assert.Empty(List(failed, "pages"));

        // Recreate the durable page shape written by a successful reader-only checkpoint.
        var store = app.Services.GetRequiredService<Store>();
        var saved = store.Get(id)!;
        var checkpoint = Worker.MakePage(saved, Assert.Single(saved.Sources), 1, ReadText);
        saved.Pages.Add(checkpoint);
        store.Save(saved);
        if (revokeReader)
            app.Services.GetRequiredService<IConfiguration>()[
                "paprika:Anthropic:ReaderAllowedModels"
            ] = OpusModel;

        using var retry = await client.PostAsync($"/api/packets/{id}/retry", null);
        retry.EnsureSuccessStatusCode();
        var finished = await Finish(client, id);
        var retainedPage = Assert.Single(List(finished, "pages"));
        Assert.Equal(checkpoint.Id, Text(retainedPage, "id"));
        Assert.Equal(ReadText, Text(retainedPage, "text"));
        if (revokeReader)
        {
            Assert.Equal("failed", Text(finished, "status"));
            Assert.Contains("pinned Claude reader model", Text(finished, "error"));
            Assert.Equal("claude-combined", Assert.Single(app.Transport.Calls));
            Assert.Empty(app.Transport.CurrentTexts);
        }
        else
        {
            Assert.Equal("review", Text(finished, "status"));
            Assert.Equal(new[] { "claude-combined", "claude-classifier" }, app.Transport.Calls);
            Assert.Equal(ReadText, Assert.Single(app.Transport.CurrentTexts));
        }
        Assert.Null(app.Transport.Failure);
    }

    [Theory]
    [InlineData(false, "classifier")]
    [InlineData(true, "reader")]
    public async Task RetryBlocksRetiredClaudePinsBeforeAnyOtherProviderWork(
        bool readerRetired,
        string expectedStage
    )
    {
        await using var app = new App(azure: true, jev: true, readerKey: true, classifierKey: true);
        app.Transport.RejectAnyRequest = true;
        using var client = app.CreateApiClient();
        var store = app.Services.GetRequiredService<Store>();
        var settings = app.Services.GetRequiredService<Settings>();
        var workflow = WorkflowRegistry.WithHash(
            WorkflowRegistry.Legacy("live") with
            {
                PageReader = readerRetired ? "claude" : "azure",
                PageReaderModel = readerRetired ? RetiredHaiku : null,
                PageReaderDestinationHash = readerRetired
                    ? null
                    : settings.PageReaderDestinationHash("azure"),
                ProviderProfile = readerRetired ? "jev" : "claude",
                Model = readerRetired ? "jev-latest" : RetiredSonnet,
            }
        );
        var source = new Source
        {
            Name = "receipt.png",
            Extension = ".png",
            PageCount = 1,
        };
        var packet = new Packet
        {
            Name = "Legacy resume",
            Mode = "live",
            Status = "failed",
            Workflow = workflow,
            Sources = [source],
        };
        if (readerRetired)
            packet.Pages.Add(Worker.MakePage(packet, source, 1, ReadText));
        var sourcePath = store.SourcePath(packet, source);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllBytesAsync(sourcePath, ReceiptImage());
        store.Save(packet);
        using var retry = await client.PostAsync($"/api/packets/{packet.Id}/retry", null);
        retry.EnsureSuccessStatusCode();
        var failed = await Finish(client, packet.Id);
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains($"pinned Claude {expectedStage} model", Text(failed, "error"));
        var retained = store.Get(packet.Id)!;
        Assert.Equal(
            JsonSerializer.Serialize(packet.Pages, Contract.Json),
            JsonSerializer.Serialize(retained.Pages, Contract.Json)
        );
        Assert.Equal(
            JsonSerializer.Serialize(packet.Sources, Contract.Json),
            JsonSerializer.Serialize(retained.Sources, Contract.Json)
        );
        Assert.Equal(workflow.Hash, retained.EffectiveWorkflow.Hash);
        Assert.Equal(0, app.Transport.RequestCount);
        Assert.Null(app.Transport.Failure);
    }

    private static SqliteConnection OpenDatabase(App app)
    {
        var db = new SqliteConnection(app.Services.GetRequiredService<Store>().ConnectionString);
        db.Open();
        return db;
    }

    [Fact]
    public async Task ScannedPagesResumeWithoutRepeatingReadsOrChangingGroups()
    {
        await using var app = new App(readerKey: true, classifierKey: true);
        app.Transport.ReaderResponse = number =>
            number == 2
                ? new("""{"status":"transcribed","text":"partial private text"}""", "max_tokens")
                : new(JsonSerializer.Serialize(new { status = "transcribed", text = ReadText }));
        app.Transport.ClassifierResponse = (number, state) =>
            number switch
            {
                1 => new("""{"documentType":"warehouse-receipt","boundary":"start"}"""),
                2 => new("""{"documentType":"warehouse-receipt","boundary":"continuation"}"""),
                _ => new("""{"documentType":"unknown","boundary":"uncertain"}"""),
            };
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "claude");
        var image = ReceiptImage();
        var accepted = await Upload(
            client,
            WorkflowId,
            ("two-scan-pages.pdf", ScannedPdf(image)),
            ("receipt.png", image)
        );
        var id = Text(accepted, "id");
        var failed = await Finish(client, id);
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains("truncated", Text(failed, "error"));
        Assert.DoesNotContain("partial private text", failed.GetRawText());
        var checkpoint = Assert.Single(List(failed, "pages"));
        Assert.Equal(1, checkpoint.GetProperty("pageNumber").GetInt32());
        Assert.Equal(ReadText, Text(checkpoint, "text"));
        Assert.Empty(List(failed, "documents"));

        using var retried = await client.PostAsync($"/api/packets/{id}/retry", null);
        retried.EnsureSuccessStatusCode();
        var finished = await Finish(client, id);
        Assert.Equal("review", Text(finished, "status"));
        var pages = List(finished, "pages");
        Assert.Equal(3, pages.Length);
        Assert.Equal(Text(checkpoint, "id"), Text(pages[0], "id"));
        var documents = List(finished, "documents");
        Assert.Equal(2, documents.Length);
        Assert.Equal(Type, Text(documents[0], "type"));
        Assert.Equal(
            pages.Take(2).Select(p => Text(p, "id")),
            List(documents[0], "pageIds").Select(p => p.GetString())
        );
        Assert.Equal("unknown", Text(documents[1], "type"));
        Assert.Contains(List(pages[2], "reviewReasons"), reason =>
            reason.GetString() == "Uncertain document type."
        );
        Assert.Equal(
            new[]
            {
                "claude-reader",
                "claude-reader",
                "claude-reader",
                "claude-reader",
                "claude-classifier",
                "claude-classifier",
                "claude-classifier",
            },
            app.Transport.Calls
        );
        Assert.Equal(new[] { "", ReadText, "" }, app.Transport.PreviousTexts);
        Assert.Null(app.Transport.Failure);

        app.Services.GetRequiredService<IConfiguration>()["paprika:Anthropic:ReaderAllowedModels"] =
            OpusModel;
        using var reprocessed = await client.PostAsJsonAsync(
            $"/api/packets/{id}/reprocess",
            new { revision = finished.GetProperty("revision").GetInt32() }
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reprocessed.StatusCode);
        Assert.Equal(
            ReaderModel,
            Text(
                (await Get(client, $"/api/packets/{id}")).GetProperty("workflow"),
                "pageReaderModel"
            )
        );
        Assert.Equal(7, app.Transport.Calls.Count);
    }

    [Theory]
    [InlineData("claude", "local", false, true)]
    [InlineData("openai", "claude", true, false)]
    public async Task OnlySelectedStagesCanBlockIntake(
        string reader,
        string classifier,
        bool readerKey,
        bool classifierKey
    )
    {
        await using var app = new App(readerKey, classifierKey, openAi: reader == "openai");
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, reader, classifier);
        using var form = UploadForm(WorkflowId, [("receipt.png", ReceiptImage())]);
        using var response = await client.PostAsync("/api/packets", form);
        Assert.Equal(
            reader == "claude" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadRequest,
            response.StatusCode
        );
        await using var body = await response.Content.ReadAsStreamAsync();
        using var json = await JsonDocument.ParseAsync(body);
        Assert.Contains(
            reader == "claude" ? "reader" : "classifier",
            Text(json.RootElement, "error"),
            StringComparison.OrdinalIgnoreCase
        );
        Assert.Empty(app.Transport.Calls);
    }

    [Theory]
    [InlineData("refusal", """{"status":"transcribed","text":"untrusted response"}""", "refused")]
    [InlineData("max_tokens", """{"status":"transcribed","text":"private partial"}""", "truncated")]
    [InlineData(
        "model_context_window_exceeded",
        """{"status":"transcribed","text":"private partial"}""",
        "truncated"
    )]
    [InlineData("end_turn", """{"status":"transcribed"}""", "invalid or unsupported")]
    [InlineData("end_turn", """{"status":"unreadable","text":""}""", "could not read")]
    [InlineData("end_turn", """{"status":"transcribed","text":""}""", "invalid or unsupported")]
    public async Task ReaderFailureDoesNotInventAPage(string stop, string output, string error)
    {
        await using var app = new App(readerKey: true);
        app.Transport.ReaderResponse = _ => new(output, stop);
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "local");
        var packet = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var failed = await Finish(client, Text(packet, "id"));
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains(error, Text(failed, "error"));
        Assert.Empty(List(failed, "pages"));
        Assert.Empty(List(failed, "documents"));
        Assert.Equal("claude-reader", Assert.Single(app.Transport.Calls));
        Assert.Null(app.Transport.Failure);
    }

    [Fact]
    public async Task MessagesSpendCapStopsNormalPacketWorkerWithoutRetry()
    {
        await using var app = new App(readerKey: true);
        app.Transport.ReaderSpendCap = true;
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "local");
        var packet = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var failed = await Finish(client, Text(packet, "id"));
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Equal(ProviderRetry.QuotaMessage, Text(failed, "error"));
        Assert.Equal("claude-reader", Assert.Single(app.Transport.Calls));
        Assert.Null(app.Transport.Failure);
    }

    [Theory]
    [InlineData("no text")]
    [InlineData("two text blocks")]
    [InlineData("tool use")]
    public async Task OpusRequiresOneUnambiguousStructuredResult(string response)
    {
        await using var app = new App(readerKey: true);
        app.Transport.ExpectedReaderModel = OpusModel;
        var result = new
        {
            type = "text",
            text = """{"status":"transcribed","text":"private partial"}""",
        };
        var thinking = new
        {
            type = "thinking",
            thinking = "private reasoning",
            signature = "mock",
        };
        object[] blocks = response switch
        {
            "no text" => [thinking],
            "two text blocks" => [thinking, result, result],
            _ => [thinking, new { type = "tool_use", input = new { } }, result],
        };
        app.Transport.ReaderResponse = _ => new("", Content: blocks);
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "local", claudeReaderModel: OpusModel);
        var accepted = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var failed = await Finish(client, Text(accepted, "id"));
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains("invalid or unsupported", Text(failed, "error"));
        Assert.Empty(List(failed, "pages"));
        Assert.DoesNotContain("private", failed.GetRawText());
        Assert.Equal(1, app.Transport.RequestCount);
        Assert.Null(app.Transport.Failure);
    }

    [Fact]
    public async Task OutOfTaxonomyClassifierResultFailsAndRetryReusesReadPage()
    {
        await using var app = new App(readerKey: true, classifierKey: true);
        app.Transport.ClassifierResponse = (number, _) =>
            number == 1
                ? new("""{"documentType":"invoice","boundary":"start"}""")
                : new("""{"documentType":"warehouse-receipt","boundary":"start"}""");
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "claude");
        var packet = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var id = Text(packet, "id");
        var failed = await Finish(client, id);
        Assert.Equal("failed", Text(failed, "status"));
        Assert.Contains("invalid or unsupported", Text(failed, "error"));
        Assert.Empty(List(failed, "documents"));
        var page = Assert.Single(List(failed, "pages"));
        Assert.Empty(List(page, "reviewReasons"));
        Assert.Equal(ReadText, Text(page, "text"));
        using var retry = await client.PostAsync($"/api/packets/{id}/retry", null);
        retry.EnsureSuccessStatusCode();
        var finished = await Finish(client, id);
        Assert.Equal("review", Text(finished, "status"));
        Assert.Equal(Text(page, "id"), Text(Assert.Single(List(finished, "pages")), "id"));
        Assert.Equal(Type, Text(Assert.Single(List(finished, "documents")), "type"));
        Assert.Equal(
            new[] { "claude-reader", "claude-classifier", "claude-classifier" },
            app.Transport.Calls
        );
        Assert.Null(app.Transport.Failure);
    }

    [Fact]
    public async Task ConfiguredClaudeDoesNotChangeDefaultSimulationOrItsReplay()
    {
        await using var app = new App(readerKey: true, classifierKey: true);
        using var client = app.CreateApiClient();
        var uploaded = await Upload(client, null, ("receipt.png", ReceiptImage()));
        var id = Text(uploaded, "id");
        var finished = await Finish(client, id);
        CheckSimulation(finished);
        using var replay = await client.PostAsJsonAsync(
            $"/api/packets/{id}/reprocess",
            new { revision = finished.GetProperty("revision").GetInt32() }
        );
        var replayPacket = await Read(replay);
        var next = await Finish(client, Text(replayPacket, "id"));
        CheckSimulation(next);
        Assert.Equal(id, Text(next, "parentPacketId"));
        Assert.Empty(app.Transport.Calls);
        Assert.Null(app.Transport.Failure);

        static void CheckSimulation(JsonElement packet)
        {
            Assert.Equal("review", Text(packet, "status"));
            Assert.Equal("simulation", Text(packet, "mode"));
            var workflow = packet.GetProperty("workflow");
            Assert.False(workflow.TryGetProperty("pageReader", out _));
            Assert.Equal("default", Text(workflow, "providerProfile"));
            Assert.Empty(Text(Assert.Single(List(packet, "pages")), "text"));
            Assert.Equal("unknown", Text(Assert.Single(List(packet, "documents")), "type"));
        }
    }

    [Fact]
    public async Task ConfiguredClaudeDoesNotReplaceExistingUnselectedLiveProviders()
    {
        await using var app = new App(
            readerKey: true,
            classifierKey: true,
            jev: true,
            openAi: true,
            mode: "Live"
        );
        app.Transport.JevType = "receipt";
        using var client = app.CreateApiClient();
        var accepted = await Upload(client, null, ("receipt.png", ReceiptImage()));
        var finished = await Finish(client, Text(accepted, "id"));
        Assert.Equal("review", Text(finished, "status"));
        Assert.Equal("receipt", Text(Assert.Single(List(finished, "documents")), "type"));
        Assert.Equal(new[] { "openai-reader", "jev" }, app.Transport.Calls);
        Assert.Null(app.Transport.Failure);
    }

    [Fact]
    public async Task ExplicitBlankReaderResultRemainsUnknownForReview()
    {
        await using var app = new App(readerKey: true);
        app.Transport.ReaderResponse = _ => new("""{"status":"no_text","text":""}""");
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "claude", "local");
        var accepted = await Upload(client, WorkflowId, ("receipt.png", ReceiptImage()));
        var finished = await Finish(client, Text(accepted, "id"));
        Assert.Equal("review", Text(finished, "status"));
        Assert.Empty(Text(Assert.Single(List(finished, "pages")), "text"));
        Assert.Equal("unknown", Text(Assert.Single(List(finished, "documents")), "type"));
        Assert.Equal("claude-reader", Assert.Single(app.Transport.Calls));
        Assert.Null(app.Transport.Failure);
    }

    public sealed class LocalTesseractFactAttribute : FactAttribute
    {
        public LocalTesseractFactAttribute()
        {
            if (
                Environment.GetEnvironmentVariable(TessDirectoryVariable) is null
                && Environment.GetEnvironmentVariable(TessVersionVariable) is null
            )
                Skip =
                    $"Set {TessDirectoryVariable} and {TessVersionVariable} to run the portable Tesseract combination.";
        }
    }

    [LocalTesseractFact]
    public async Task TesseractCanRunOfflineOrFeedOnlyTextToExplicitClaudeClassifier()
    {
        await using var app = new App(classifierKey: true, tesseract: true);
        app.Transport.ExpectedShipment = TessShipment;
        app.Transport.ClassifierResponse = (_, _) =>
            new("""{"documentType":"unknown","boundary":"start"}""");
        using var client = app.CreateApiClient();
        await PublishWorkflow(client, "tesseract", "default", "simulation", "tesseract-offline");
        await PublishWorkflow(client, "tesseract", "claude");
        // This synthetic, legible scan is also used in the native Tesseract qualification.
        var bytes = FixtureImage("tesseract/delivery.png");
        var offline = await Upload(client, "tesseract-offline", ("delivery.png", bytes));
        var local = await Finish(client, Text(offline, "id"));
        Assert.Equal("review", Text(local, "status"));
        Assert.Contains(TessShipment, Text(Assert.Single(List(local, "pages")), "text"));
        Assert.Empty(app.Transport.Calls);
        var connected = await Upload(client, WorkflowId, ("delivery.png", bytes));
        var finished = await Finish(client, Text(connected, "id"));
        Assert.Equal("review", Text(finished, "status"));
        Assert.Equal("unknown", Text(Assert.Single(List(finished, "documents")), "type"));
        Assert.Equal("claude-classifier", Assert.Single(app.Transport.Calls));
        var actualOcr = Text(Assert.Single(List(finished, "pages")), "text");
        Assert.Contains(TessShipment, actualOcr);
        Assert.Equal(actualOcr, Assert.Single(app.Transport.CurrentTexts));
        var candidate = Assert.Single(List(finished, "identifierCandidates"), item =>
            Text(item, "kind") == "shipment"
        );
        Assert.Equal(TessShipment, Text(candidate, "value"));
        Assert.Null(app.Transport.Failure);
    }

    private static byte[] ReceiptImage() => FixtureImage("local-paperwork/receipt.png");

    private static byte[] FixtureImage(string resource)
    {
        using var asset = typeof(ClaudeProviderTests).Assembly.GetManifestResourceStream(resource)!;
        using var copy = new MemoryStream();
        asset.CopyTo(copy);
        return copy.ToArray();
    }

    private static byte[] ScannedPdf(byte[] bytes)
    {
        using var pdf = new PdfDocument();
        using var encoded = new MemoryStream(bytes);
        using var image = XImage.FromStream(encoded);
        for (int i = 0; i < 2; i++)
        {
            var page = pdf.AddPage();
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(image, 12, 20, 520, 350);
        }
        using var result = new MemoryStream();
        pdf.Save(result, false);
        return result.ToArray();
    }

    private static async Task PublishWorkflow(
        HttpClient client,
        string reader,
        string classifier,
        string mode = "live",
        string id = WorkflowId,
        string? claudeModel = null,
        string? claudeReaderModel = null
    )
    {
        if (
            !(await Get(client, "/api/workflows"))
                .GetProperty("entries")
                .EnumerateArray()
                .Any(entry => Text(entry, "id") == "warehouse-taxonomy")
        )
        {
            await CreateAndPublish(
                client,
                new
                {
                    kind = "type",
                    id = Type,
                    name = "Warehouse receipt",
                    description = "Acknowledgement at a warehouse",
                    documentType = new
                    {
                        keywords = new[] { "WAREHOUSE RECEIPT" },
                        instructions = "The heading identifies this warehouse receipt.",
                        split = new SplitPolicy(),
                    },
                }
            );
            await CreateAndPublish(
                client,
                new
                {
                    kind = "release",
                    id = "warehouse-taxonomy",
                    name = "Warehouse test taxonomy",
                    description = "",
                    release = new
                    {
                        types = new[] { new VersionRef(Type, 1), new VersionRef("unknown", 1) },
                    },
                }
            );
        }
        await CreateAndPublish(
            client,
            WorkflowRequest(
                id,
                reader,
                classifier,
                mode,
                claudeModel: claudeModel,
                claudeReaderModel: claudeReaderModel
            )
        );
    }

    private static object WorkflowRequest(
        string id,
        string reader,
        string classifier,
        string mode = "live",
        string release = "warehouse-taxonomy",
        string? claudeModel = null,
        string? claudeReaderModel = null
    ) =>
        new
        {
            kind = "workflow",
            id,
            name = "Warehouse workflow",
            description = "",
            workflow = new
            {
                release = new VersionRef(release, 1),
                mode,
                providerProfile = classifier,
                model = classifier switch
                {
                    "claude" => claudeModel ?? ClassifierModel,
                    "jev" => "jev-latest",
                    "jev-image" => JevImageModel,
                    _ => Simulation.Model,
                },
                pageReader = reader,
                pageReaderModel = claudeReaderModel,
                instructions = "",
                defaultSplit = new SplitPolicy("classifier"),
                identifierKinds = new[] { "shipment" },
                requiredIdentifierKinds = Array.Empty<string>(),
            },
        };

    private static async Task<JsonElement> CatalogAction(
        HttpClient client,
        string path,
        string action,
        JsonElement draft
    )
    {
        using var response = await client.PostAsJsonAsync(
            $"{path}/{action}",
            new { revision = draft.GetProperty("revision").GetInt32() }
        );
        return await Read(response);
    }

    private static async Task CreateAndPublish(HttpClient client, object request)
    {
        using var created = await client.PostAsJsonAsync("/api/workflows/catalog", request);
        var draft = await Read(created);
        var kind = Text(draft, "kind");
        var path = $"/api/workflows/catalog/{kind}/{Text(draft, "id")}/1";
        if (kind == "workflow")
        {
            var editorBody = JsonNode.Parse(draft.GetRawText())!;
            editorBody["workflow"]!["instructions"] = "Separate unrelated records.";
            using var edited = await client.PutAsJsonAsync(path, editorBody);
            draft = await Read(edited);
        }
        Assert.Equal(
            "published",
            Text(await CatalogAction(client, path, "publish", draft), "status")
        );
    }

    private static async Task<JsonElement> Upload(
        HttpClient client,
        string? workflow,
        params (string Name, byte[] Bytes)[] files
    )
    {
        using var form = UploadForm(workflow, files);
        using var response = await client.PostAsync("/api/packets", form);
        return await Read(response);
    }

    private static MultipartFormDataContent UploadForm(
        string? workflow,
        (string Name, byte[] Bytes)[] files,
        int version = 1
    )
    {
        var form = new MultipartFormDataContent();
        if (workflow is not null)
        {
            form.Add(new StringContent(workflow), "workflowId");
            form.Add(new StringContent(version.ToString()), "workflowVersion");
        }
        foreach (var file in files)
        {
            var part = new ByteArrayContent(file.Bytes);
            part.Headers.ContentType = new(
                file.Name.EndsWith(".pdf", StringComparison.Ordinal)
                    ? "application/pdf"
                    : "image/png"
            );
            form.Add(part, "files", file.Name);
        }
        return form;
    }

    private static async Task<JsonElement> Finish(HttpClient client, string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (true)
        {
            using var response = await client.GetAsync($"/api/packets/{id}", deadline.Token);
            var packet = await Read(response);
            if (Text(packet, "status") is "review" or "failed" or "approved")
                return packet;
            await Task.Delay(100, deadline.Token);
        }
    }

    private static async Task<JsonElement> Get(HttpClient client, string uri)
    {
        using var response = await client.GetAsync(uri);
        return await Read(response);
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {raw}");
        using var result = JsonDocument.Parse(raw);
        return result.RootElement.Clone();
    }

    private static string Text(JsonElement value, string field) =>
        value.GetProperty(field).GetString()!;

    private static JsonElement[] List(JsonElement value, string field) =>
        value.GetProperty(field).EnumerateArray().ToArray();

    private static JsonElement FindProvider(JsonElement catalog, string providers, string id) =>
        Assert.Single(List(catalog, providers), candidate => Text(candidate, "id") == id);

    private static JsonElement FindWorkflow(JsonElement catalog, string id, int version = 1) =>
        Assert.Single(List(catalog, "entries"), entry =>
            Text(entry, "kind") == "workflow"
            && Text(entry, "id") == id
            && entry.GetProperty("version").GetInt32() == version
        );

    private static void AssertClaudePins(
        JsonElement entry,
        string readerModel,
        string classifierModel
    )
    {
        var workflow = entry.GetProperty("workflow");
        Assert.Equal("claude", Text(workflow, "pageReader"));
        Assert.Equal("claude", Text(workflow, "providerProfile"));
        Assert.Equal(readerModel, Text(workflow, "pageReaderModel"));
        Assert.Equal(classifierModel, Text(workflow, "model"));
    }

    private static void AssertSecretsAbsent(JsonElement value)
    {
        Assert.DoesNotContain(ReaderKey, value.GetRawText());
        Assert.DoesNotContain(ClassifierKey, value.GetRawText());
        Assert.DoesNotContain("api.anthropic.com", value.GetRawText());
    }

    private sealed class App(
        bool readerKey = false,
        bool classifierKey = false,
        bool jev = false,
        bool openAi = false,
        bool tesseract = false,
        string mode = "Simulation",
        bool azure = false,
        bool jevImage = false,
        bool sameClaudeModel = false,
        bool sharedClaudeKey = false
    ) : WebApplicationFactory<Program>
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "opencode",
            "paprika-claude-" + Guid.NewGuid().ToString("N")
        );
        public FakeTransport Transport { get; } =
            new()
            {
                ExpectedClassifierModel = sameClaudeModel ? ReaderModel : ClassifierModel,
                ExpectedClassifierKey = sharedClaudeKey ? ReaderKey : ClassifierKey,
            };

        public HttpClient CreateApiClient()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            string? tessDirectory = tesseract
                ? Environment.GetEnvironmentVariable(TessDirectoryVariable)
                : null;
            var tessVersion = tesseract
                ? Environment.GetEnvironmentVariable(TessVersionVariable)
                : "5.4.0.20240606";
            if (tesseract)
            {
                Assert.False(string.IsNullOrWhiteSpace(tessDirectory));
                Assert.False(string.IsNullOrWhiteSpace(tessVersion));
            }
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = root,
                            ["paprika:Mode"] = mode,
                            ["paprika:AzureEndpoint"] = azure ? AzureEndpoint : "",
                            ["paprika:AzureKey"] = azure ? "fake-azure-key" : "",
                            ["paprika:JevModel"] = "jev-latest",
                            ["paprika:JevApiKey"] = jev || jevImage ? "fake-jev-key" : "",
                            ["paprika:JevImageModel"] = jevImage ? JevImageModel : "",
                            ["paprika:OpenAiApiKey"] = openAi ? "fake-openai-key" : "",
                            ["paprika:OpenAiBaseUrl"] = "https://api.openai.com/v1",
                            ["paprika:OpenAiReadModel"] = "gpt-6.1-terra",
                            ["paprika:Anthropic:ApiKey"] = sharedClaudeKey ? ReaderKey : "",
                            ["ANTHROPIC_API_KEY"] = "",
                            ["paprika:Anthropic:ReaderModel"] = ReaderModel,
                            ["paprika:Anthropic:ClassifierModel"] = sameClaudeModel
                                ? ReaderModel
                                : ClassifierModel,
                            ["paprika:Anthropic:ReaderApiKey"] =
                                sharedClaudeKey ? null
                                : readerKey ? ReaderKey
                                : "",
                            ["paprika:Anthropic:ClassifierApiKey"] =
                                sharedClaudeKey ? null
                                : classifierKey ? ClassifierKey
                                : "",
                            ["paprika:Tesseract:ExecutablePath"] = tessDirectory is null
                                ? ""
                                : Path.Combine(
                                    tessDirectory,
                                    OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract"
                                ),
                            ["paprika:Tesseract:TessdataDirectory"] = tessDirectory is null
                                ? ""
                                : Path.Combine(tessDirectory, "tessdata"),
                            ["paprika:Tesseract:Version"] = tessVersion,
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

    private sealed record FakeReply(
        string Output,
        string Stop = "end_turn",
        object[]? Content = null
    );

    private sealed class FakeTransport : HttpMessageHandler, IHttpClientFactory
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public ConcurrentQueue<string> PreviousTexts { get; } = new();
        public ConcurrentQueue<string> CurrentTexts { get; } = new();
        public Exception? Failure { get; private set; }
        public string JevType { get; set; } = Type;
        public string ExpectedReaderModel { get; set; } = ReaderModel;
        public string ExpectedClassifierModel { get; set; } = ClassifierModel;
        public string ExpectedClassifierKey { get; init; } = ClassifierKey;
        public string ExpectedShipment { get; set; } = "000047";
        public int RequestCount => Volatile.Read(ref requests);
        public bool RejectAnyRequest { get; set; }
        public bool ReaderSpendCap { get; set; }
        public Func<int, FakeReply> ReaderResponse { get; set; } =
            _ => new(JsonSerializer.Serialize(new { status = "transcribed", text = ReadText }));
        public Func<int, JsonElement, FakeReply> ClassifierResponse { get; set; } =
            (_, _) => new("""{"documentType":"warehouse-receipt","boundary":"start"}""");
        public Func<int, JsonElement, FakeReply> CombinedResponse { get; set; } =
            (_, _) => throw new InvalidOperationException("Unexpected combined Claude request.");
        private int readers;
        private int classifiers;
        private int combined;
        private int requests;

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("providers", name);
            return new(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            Interlocked.Increment(ref requests);
            try
            {
                Assert.False(RejectAnyRequest, "The blocked workflow must not call a provider.");
                if (request.RequestUri!.GetLeftPart(UriPartial.Authority) == AzureEndpoint)
                    return await Azure(request, ct);

                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
                using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                var body = json.RootElement;
                return request.RequestUri!.AbsoluteUri switch
                {
                    "https://api.anthropic.com/v1/messages" => Claude(request, body),
                    "https://api.typesafe.ai/v1/systemone" => Jev(request, body),
                    "https://api.openai.com/v1/responses" => OpenAi(request, body),
                    _ => throw new InvalidOperationException("Unexpected provider destination."),
                };
            }
            catch (Exception ex)
            {
                Failure = ex;
                throw;
            }
        }

        private HttpResponseMessage Claude(HttpRequestMessage request, JsonElement body)
        {
            // Messages, API revision 2026-10-21; image blocks and structured output.
            // https://platform.claude.com/docs/en/api/messages/create
            // https://platform.claude.com/docs/en/build-with-claude/structured-outputs
            ProviderRequestContracts.JsonPost(request, "/v1/messages");
            Assert.Equal(
                "2026-10-21",
                Assert.Single(request.Headers.GetValues("anthropic-version"))
            );
            Assert.Null(request.Headers.Authorization);
            var model = Text(body, "model");
            var thinking = body.GetProperty("thinking");
            Assert.Equal(
                model switch
                {
                    ReaderModel => "between_tools",
                    ClassifierModel => "disabled",
                    OpusModel => "adaptive",
                    _ => throw new InvalidOperationException("Unexpected Claude model ID."),
                },
                Text(thinking, "type")
            );
            Assert.Equal(model == OpusModel ? 2 : 1, thinking.GetPropertyCount());
            if (model == OpusModel)
                Assert.Equal("omitted", Text(thinking, "display"));
            foreach (var unsupported in new[] { "tools", "temperature", "top_p", "top_k" })
                Assert.False(body.TryGetProperty(unsupported, out _));
            var message = Assert.Single(List(body, "messages"));
            Assert.Equal("user", Text(message, "role"));
            var blocks = List(message, "content");
            var output = body.GetProperty("output_config");
            Assert.Equal("low", Text(output, "effort"));
            var format = output.GetProperty("format");
            Assert.Equal("json_schema", Text(format, "type"));
            var schema = format.GetProperty("schema");
            Assert.Equal("object", Text(schema, "type"));
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            var properties = schema.GetProperty("properties");
            bool reads = properties.TryGetProperty("status", out _);
            bool classifies = properties.TryGetProperty("documentType", out _);
            Assert.True(reads || classifies);
            Assert.Equal(
                reads ? (classifies ? 4608 : 4096)
                    : model == OpusModel ? 2048
                    : 512,
                body.GetProperty("max_tokens").GetInt32()
            );
            string[] required = (reads, classifies) switch
            {
                (true, true) => ["status", "text", "documentType", "boundary"],
                (true, false) => ["status", "text"],
                _ => ["documentType", "boundary"],
            };
            Assert.Equal(required, List(schema, "required").Select(x => x.GetString()));
            Assert.Equal(required, properties.EnumerateObject().Select(x => x.Name));
            Assert.Equal(reads ? ExpectedReaderModel : ExpectedClassifierModel, model);
            Assert.Equal(
                reads ? ReaderKey : ExpectedClassifierKey,
                Assert.Single(request.Headers.GetValues("x-api-key"))
            );
            Assert.Equal(reads && classifies ? 2 : 1, blocks.Length);
            if (reads)
            {
                Assert.Equal(
                    ["transcribed", "no_text", "unreadable"],
                    List(properties.GetProperty("status"), "enum").Select(x => x.GetString())
                );
                Assert.Equal("string", Text(properties.GetProperty("text"), "type"));
                Assert.Contains("leading zeros", Text(body, "system"));
                AssertClaudeImage(blocks[0]);
            }
            FakeReply reply;
            if (!classifies)
            {
                Calls.Enqueue("claude-reader");
                if (ReaderSpendCap)
                    return new(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent(
                            """{"error":{"type":"rate_limit_error","details":{"error_code":"enforced_spend_limit_reached"}}}"""
                        ),
                    };
                reply = ReaderResponse(++readers);
            }
            else
            {
                Assert.Equal(
                    ["start", "continuation", "uncertain"],
                    List(properties.GetProperty("boundary"), "enum").Select(x => x.GetString())
                );
                Assert.Equal(
                    new[] { "unknown", Type },
                    List(properties.GetProperty("documentType"), "enum")
                        .Select(x => x.GetString())
                        .Order(StringComparer.Ordinal)
                );
                var stateBlock = blocks[^1];
                Assert.Equal("text", Text(stateBlock, "type"));
                Assert.Contains("Separate unrelated records.", Text(body, "system"));
                Assert.DoesNotContain("000047", Text(body, "system"));
                using var state = JsonDocument.Parse(Text(stateBlock, "text"));
                var previous = Text(state.RootElement, "previousPage");
                Assert.Equal(
                    previous.Length == 0,
                    state.RootElement.GetProperty("firstPageOfSource").GetBoolean()
                );
                PreviousTexts.Enqueue(previous);
                if (reads)
                {
                    Calls.Enqueue("claude-combined");
                    Assert.Equal(ExpectedClassifierModel, model);
                    Assert.Equal(ReaderKey, ExpectedClassifierKey);
                    Assert.False(state.RootElement.TryGetProperty("currentPage", out _));
                    reply = CombinedResponse(++combined, state.RootElement);
                }
                else
                {
                    Calls.Enqueue("claude-classifier");
                    var current = Text(state.RootElement, "currentPage");
                    Assert.Contains(ExpectedShipment, current);
                    CurrentTexts.Enqueue(current);
                    reply = ClassifierResponse(++classifiers, state.RootElement);
                }
            }
            var textBlock = new { type = "text", text = reply.Output };
            object[] content = reply.Content
                ?? (
                    model == OpusModel
                        ?
                        [
                            new
                            {
                                type = "thinking",
                                thinking = "",
                                signature = "private-mock-signature",
                            },
                            new { type = "redacted_thinking", data = "private-mock-redacted-data" },
                            textBlock,
                        ]
                        : [textBlock]
                );
            return Json(
                new
                {
                    type = "message",
                    role = "assistant",
                    model,
                    stop_reason = reply.Stop,
                    content,
                }
            );
        }

        private static void AssertClaudeImage(JsonElement block)
        {
            Assert.Equal("image", Text(block, "type"));
            var source = block.GetProperty("source");
            Assert.Equal("image/jpeg", Text(source, "media_type"));
            Assert.Equal("base64", Text(source, "type"));
            var bytes = Convert.FromBase64String(Text(source, "data"));
            Assert.True(bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 }));
            using var image = SKBitmap.Decode(bytes);
            Assert.NotNull(image);
            Assert.InRange(image.Width, 300, 2200);
            Assert.InRange(image.Height, 200, 2200);
        }

        private static HttpResponseMessage JevDecision(string model, object documentType) =>
            Json(
                new
                {
                    model,
                    answers = new
                    {
                        documentType,
                        startsDocument = new { type = "noul", noul = .98 },
                    },
                    usage = new { input_tokens = 100, output_tokens = 20 },
                }
            );

        private HttpResponseMessage Jev(HttpRequestMessage request, JsonElement body)
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("fake-jev-key", request.Headers.Authorization?.Parameter);
            var state = body.GetProperty("state");
            var model = Text(body, "model");
            if (model == "jev-latest")
            {
                Calls.Enqueue("jev");
                Assert.False(request.Headers.Contains("TypeSafe-Danger-Zone-Images"));
                Assert.False(body.TryGetProperty("assets", out _));
                Assert.Equal(ReadText, Text(state, "currentPage"));
                return JevDecision(model, new { choice = JevType, confidence = .92 });
            }

            Calls.Enqueue("jev-image");
            Assert.Equal(JevImageModel, model);
            Assert.Equal(
                "true",
                Assert.Single(request.Headers.GetValues("TypeSafe-Danger-Zone-Images"))
            );
            Assert.Equal(1, state.GetProperty("sourcePageNumber").GetInt32());
            Assert.Empty(Text(state, "previousPageText"));
            Assert.False(state.TryGetProperty("currentPage", out _));
            Assert.False(state.TryGetProperty("currentPageText", out _));
            var asset = Assert.Single(body.GetProperty("assets").EnumerateObject());
            Assert.True(Guid.TryParse(asset.Name, out _));
            Assert.Equal(asset.Name, Text(state, "currentPageImage"));
            Assert.Equal("image", Text(asset.Value, "type"));
            Assert.Equal("png", Text(asset.Value, "format"));
            var bytes = Convert.FromBase64String(Text(asset.Value, "data_base64"));
            Assert.True(bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }));
            using var raster = SKBitmap.Decode(bytes);
            using var original = SKBitmap.Decode(ReceiptImage());
            Assert.NotNull(raster);
            Assert.NotNull(original);
            Assert.Equal((original.Width, original.Height), (raster.Width, raster.Height));
            var questions = body.GetProperty("questions");
            var question = questions.GetProperty("documentType");
            Assert.Equal("choice", Text(question, "type"));
            Assert.Equal(
                new[] { "unknown", Type },
                question
                    .GetProperty("criteria")
                    .EnumerateObject()
                    .Select(pair => pair.Name)
                    .Order(StringComparer.Ordinal)
            );
            Assert.Equal("noul", Text(questions.GetProperty("startsDocument"), "type"));
            return JevDecision(
                model,
                new
                {
                    type = "choice",
                    choice = Type,
                    confidence = .92,
                    probabilities = new Dictionary<string, double>
                    {
                        [Type] = .92,
                        ["unknown"] = .08,
                    },
                }
            );
        }

        private async Task<HttpResponseMessage> Azure(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            Assert.Equal(
                "fake-azure-key",
                Assert.Single(request.Headers.GetValues("Ocp-Apim-Subscription-Key"))
            );
            Assert.Null(request.Headers.Authorization);
            if (request.Method == HttpMethod.Post)
            {
                Calls.Enqueue("azure-submit");
                Assert.Equal(
                    AzureEndpoint
                        + "/documentintelligence/documentModels/prebuilt-read:analyze?api-version=2024-11-30&stringIndexType=utf16CodeUnit",
                    request.RequestUri!.AbsoluteUri
                );
                Assert.Equal(
                    "application/octet-stream",
                    request.Content!.Headers.ContentType!.MediaType
                );
                Assert.Equal(ReceiptImage(), await request.Content.ReadAsByteArrayAsync(ct));
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Add("Operation-Location", AzureOperation);
                return accepted;
            }

            Calls.Enqueue("azure-poll");
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(AzureOperation, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Content);
            return Json(
                new
                {
                    status = "succeeded",
                    analyzeResult = new
                    {
                        pages = new[]
                        {
                            new
                            {
                                pageNumber = 1,
                                lines = ReadText
                                    .Split('\n')
                                    .Select(line => new { content = line })
                                    .ToArray(),
                            },
                        },
                    },
                }
            );
        }

        private HttpResponseMessage OpenAi(HttpRequestMessage request, JsonElement body)
        {
            Calls.Enqueue("openai-reader");
            Assert.Equal("fake-openai-key", request.Headers.Authorization?.Parameter);
            Assert.Equal("gpt-6.1-terra", Text(body, "model"));
            Assert.Contains(List(Assert.Single(List(body, "input")), "content"), item =>
                Text(item, "type") == "input_image"
            );
            return Json(
                new
                {
                    status = "completed",
                    output = new[]
                    {
                        new
                        {
                            type = "message",
                            content = new[] { new { type = "output_text", text = ReadText } },
                        },
                    },
                }
            );
        }

        private static HttpResponseMessage Json(object response) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(response),
                    Encoding.UTF8,
                    "application/json"
                ),
            };
    }
}
