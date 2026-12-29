using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static paprika.Tests.PlatformQualityIntegrationTests;

namespace paprika.Tests;

public sealed class ModelPerformanceTests
{
    [Fact]
    public void IndependentCountsAndRoutingGateStaySeparateAndFrozen()
    {
        using var db = new QualityDatabase();
        var rows = QualityDatabase.UnknownAndInvoices(10);
        db.Training.Import([.. rows, rows[0] with { Id = "copy" }]);
        var model = db.Training.Train(new("Artificial labels"));
        var frozen = db.Training.Freeze(new(model.Id));
        var report = db.Training.Performance(model.Id);
        var held = Assert.IsType<ModelHeldOut>(report.HeldOut);
        Assert.Equal(52, held.Total);
        Assert.Equal(52, held.Correct);
        Assert.Contains(new ModelConfusionCell("unknown", "unknown", 50, 0), held.Cells);
        Assert.Contains(new ModelConfusionCell("invoice", "invoice", 2, 2), held.Cells);
        Assert.Equal(2, report.Evaluation.Examples);
        Assert.Equal(model.Artifact.Evaluation, report.Evaluation);
        Assert.False(report.NeedsReevaluation);
        Assert.DoesNotContain("heldOut", frozen.Payload!);
        Assert.Equal(TrainingClassifier.Hash(frozen.Payload!), report.Hash);
        db.Training.Import([new("later", "another invoice reminder", "invoice")]);
        Assert.Equal(
            JsonSerializer.Serialize(report),
            JsonSerializer.Serialize(db.Training.Performance(model.Id))
        );
        Assert.Equal(frozen, db.Training.Freeze(frozen));
    }

    [Fact]
    public void UnseenHeldOutTokensCountAsErrorsAndOperationalSamplingIsCapped()
    {
        using var db = new QualityDatabase();
        // Each token is unique: neither withheld page has any vocabulary in the fit.
        db.Training.Import(
            Enumerable
                .Range(0, 10)
                .Select(i => new TrainingExample(
                    $"item-{i}",
                    $"unique{i}",
                    i < 5 ? "invoice" : "pod"
                ))
                .ToArray()
        );
        var model = db.Training.Train(new("Unseen text"));
        var reference = db.Training.Freeze(new(model.Id));
        for (int i = 0; i < 51; i++)
            db.Store.Save(db.Packet(null, reference));
        var report = db.Training.Performance(model.Id);
        Assert.True(report.Outcomes.Truncated);
        Assert.Equal(50, report.Outcomes.UnverifiedRuns);
        Assert.Equal(0, report.Outcomes.AttributedRuns);
        var held = Assert.IsType<ModelHeldOut>(report.HeldOut);
        Assert.Equal(2, held.Total);
        Assert.Equal(0, held.Correct);
        Assert.Contains(new ModelConfusionCell("invoice", "unknown", 1, 0), held.Cells);
        Assert.Contains(new ModelConfusionCell("pod", "unknown", 1, 0), held.Cells);
        Assert.Null(report.Evaluation.Accuracy);
    }

    [Fact]
    public void UnknownOnlyHoldoutHasMeasuredZeroEligibilityNotZeroAccuracy()
    {
        using var db = new QualityDatabase();
        db.Training.Import(QualityDatabase.UnknownAndInvoices(1));
        var model = db.Training.Train(new("Unknown sample"));
        var report = db.Training.Performance(model.Id);
        Assert.Equal(50, report.HeldOut!.Total);
        Assert.Equal(0, report.Evaluation.Examples);
        Assert.Null(report.Evaluation.Accuracy);
        Assert.Null(report.Evaluation.ErrorUpperBound);
        Assert.Throws<WorkflowException>(() =>
            db.Training.Approve(model.Id, model.Hash, "reviewer")
        );
    }

    [Fact]
    public void NoHoldoutIsDistinctFromHistoricalOrWrongHashAndPreservesOriginalFitBytes()
    {
        using var db = new QualityDatabase();
        TrainingExample[] examples = [new("a", "amber", "invoice"), new("b", "cedar", "pod")];
        var payload = JsonSerializer.Serialize(
            TrainingClassifier.Fit(examples, .95),
            Contract.Json
        );
        Assert.Equal(
            "0f39dd8cd2591bd375a3d20f7a9e556423d8604d95ef088cae458837c1775154",
            TrainingClassifier.Hash(payload)
        );
        db.Training.Import(examples);
        var model = db.Training.Train(new("Minimal"));
        Assert.Equal(0, db.Training.Performance(model.Id).HeldOut!.Total);
        using var c = new SqliteConnection(db.Store.ConnectionString);
        c.Open();
        using var q = c.CreateCommand();
        q.CommandText =
            "UPDATE training_model_performance SET model_hash='unrelated' WHERE model_id=$id";
        q.Parameters.AddWithValue("$id", model.Id);
        q.ExecuteNonQuery();
        Assert.Null(db.Training.Performance(model.Id).HeldOut);
        q.Parameters.Clear();
        var legacy = model.Artifact with
        {
            Labels = ["invoice", "unknown"],
            Evaluation = new("held-out", 4, 3, .75, .8, .95),
        };
        string original = JsonSerializer.Serialize(legacy, Contract.Json);
        var historical = model with { Artifact = legacy, Hash = TrainingClassifier.Hash(original) };
        q.CommandText = "UPDATE training_models SET json=$model WHERE id=$id";
        q.Parameters.AddWithValue("$model", JsonSerializer.Serialize(historical, Contract.Json));
        q.Parameters.AddWithValue("$id", model.Id);
        q.ExecuteNonQuery();
        var report = db.Training.Performance(model.Id);
        Assert.True(report.NeedsReevaluation);
        Assert.Equal(.75, report.Evaluation.Accuracy);
        Assert.Null(report.HeldOut);
        Assert.Equal(original, db.Training.Freeze(new(model.Id)).Payload);
        Assert.Throws<WorkflowException>(() =>
            db.Training.Approve(model.Id, historical.Hash, "reviewer")
        );
    }

    [Fact]
    public void OperationalCountsFollowFrozenIdCheckpointsAndHumanTypeEditsOnly()
    {
        using var db = new QualityDatabase();
        var model = db.Train();
        var repeat = db.Training.Train(new("Same weights"));
        Assert.Equal(model.Hash, repeat.Hash);
        var automatic = Finish(db, model, new("selective", true, SampleRate: 1));
        Assert.Equal("approved", automatic.Status);
        var qa = Assert.Single(db.Quality.Tasks(automatic.Id));
        db.Quality.Complete(qa.Id, new(qa.Revision, "fail"), "reviewer");
        var manual = Finish(db, model, null);
        var untouched = Finish(db, model, new());
        Review(db, untouched, "invoice", approve: true);
        var corrected = Review(db, manual, "pod");
        corrected = Review(db, corrected, "invoice");
        Review(db, corrected, "pod", approve: true);
        var counts = db.Training.Performance(model.Id).Outcomes;
        Assert.Equal(3, counts.AttributedRuns);
        Assert.Equal(1, counts.AutomationEnabled);
        Assert.Equal(1, counts.AutomaticRoutes);
        Assert.Equal(2, counts.ManualOnly);
        Assert.Equal(2, counts.ReviewedPages);
        Assert.Equal(1, counts.CorrectedPages);
        Assert.Equal(0, counts.IncompleteReviews);
        Assert.Equal(0, db.Training.Performance(repeat.Id).Outcomes.AttributedRuns);
    }

    [Fact]
    public void ExcludesTestAncestryArchiveMissingEvidenceAndAmbiguousSnapshots()
    {
        using var db = new QualityDatabase();
        var model = db.Train(synthetic: true);
        var test = db.Packet();
        test.TestRun = true;
        db.Store.Save(test);
        Finish(db, model, null, parent: test.Id);
        Finish(db, model, null, parent: "unavailable");
        Finish(db, model, null, checkpoint: false);
        var duplicate = Finish(db, model, null);
        db.Store.Artifact(
            duplicate.Id,
            "predicted-duplicate",
            JsonSerializer.Serialize(duplicate, Contract.Json)
        );
        var archived = Finish(db, model, null);
        var incomplete = Finish(db, model, null);
        incomplete.Revision++;
        incomplete.Audit.Add(
            new(DateTimeOffset.UtcNow, "review saved", incomplete.Revision, "reviewer")
        );
        db.Store.Save(incomplete);
        using var c = new SqliteConnection(db.Store.ConnectionString);
        c.Open();
        using var q = c.CreateCommand();
        q.CommandText = """
            CREATE TABLE IF NOT EXISTS operations_tombstones(packet_id TEXT PRIMARY KEY,json TEXT NOT NULL);
            INSERT INTO operations_tombstones VALUES($id,'{}');
            """;
        q.Parameters.AddWithValue("$id", archived.Id);
        q.ExecuteNonQuery();
        var result = db.Training.Performance(model.Id).Outcomes;
        Assert.Equal(1, result.AttributedRuns);
        Assert.Equal(1, result.IncompleteReviews);
        Assert.Equal(0, result.ReviewedPages);
        Assert.Equal(1, result.SyntheticRuns);
        Assert.Equal(3, result.UnverifiedRuns);
    }

    [Fact]
    public async Task AdminOnlyReportDoesNotExposeWeightsSourceTextNamesOrActors()
    {
        await using var app = new QualityFactory();
        using var admin = app.Client();
        using var reviewer = app.Client("reviewer");
        using var anonymous = app.CreateClient();
        anonymous.DefaultRequestHeaders.Add("X-paprika", "1");
        var training = app.Services.GetRequiredService<TrainingStore>();
        training.Import(QualityDatabase.Examples(false));
        var model = training.Train(new("private-fixture-name"));
        training.Approve(model.Id, model.Hash, "fixture-actor");
        var path = $"/api/training/models/{model.Id}/performance";
        using var denied = await reviewer.GetAsync(path);
        using var unsigned = await anonymous.GetAsync(path);
        using var missing = await admin.GetAsync("/api/training/models/unavailable/performance");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var response = await admin.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("heldOut", body);
        foreach (
            var value in new[]
            {
                "uniqueinv",
                "private-fixture-name",
                "fixture-actor",
                "approvedBy",
                "payload",
                "counts",
                "provenance",
            }
        )
            Assert.DoesNotContain(value, body);
    }

    private static Packet Finish(
        QualityDatabase db,
        TrainingModelRef model,
        QualityPolicy? policy,
        string? parent = null,
        bool checkpoint = true
    )
    {
        var packet = db.Packet(policy, model);
        packet.ParentPacketId = parent;
        db.Store.Save(packet);
        if (checkpoint)
            db.Training.Apply(packet);
        packet.Documents = WorkflowAssembly.Assemble(packet);
        var decision = db.Quality.Route(packet);
        packet.Processing = new("complete");
        packet.Status = "review";
        var prediction = JsonSerializer.Serialize(packet, Contract.Json);
        if (decision.AutoApprove)
            packet.Status = "approved";
        db.Store.CompleteProcessing(packet, prediction, db.Quality, decision);
        return packet;
    }

    private static Packet Review(
        QualityDatabase db,
        Packet packet,
        string type,
        bool approve = false
    )
    {
        var docs = new List<Document>
        {
            new()
            {
                Type = type,
                PageIds = [packet.Pages[0].Id],
                BusinessReference = "artificial",
            },
        };
        var result = db.Store.Review(packet.Id, new(packet.Revision, docs, approve), "reviewer");
        Assert.Equal(200, result.Code);
        return result.Packet!;
    }
}
