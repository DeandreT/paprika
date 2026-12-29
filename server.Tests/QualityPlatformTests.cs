using System.Text.Json;
using Microsoft.Data.Sqlite;
using paprika;
using Xunit;

namespace paprika.Tests;

public sealed class QualityPlatformTests
{
    [Fact]
    public void LegacyUnknownEvaluationRequiresRetrainingButRemainsUsableForManualReview()
    {
        using var db = new QualityDatabase();
        db.Training.Import(QualityDatabase.UnknownAndInvoices(250));
        var model = db.Training.Train(new("Invoice routing"));
        var evaluation = model.Artifact.Evaluation;
        Assert.True(evaluation.RoutableOnly);
        Assert.Equal(50, evaluation.Examples);
        Assert.Equal(50, evaluation.Correct);
        Assert.Equal(TrainingClassifier.ErrorUpperBound(0, 50), evaluation.ErrorUpperBound);
        // Old fits counted all 100 predictions, including the 50 manual-only ones.
        var historical = model.Artifact with
        {
            Evaluation = evaluation with
            {
                RoutableOnly = false,
                Examples = 100,
                Correct = 100,
                ErrorUpperBound = TrainingClassifier.ErrorUpperBound(0, 100),
            },
        };
        var payload = JsonSerializer.Serialize(historical, Contract.Json);
        Assert.DoesNotContain("routableOnly", payload);
        var legacy = new TrainingModelRef(
            "legacy",
            TrainingClassifier.Hash(payload),
            payload,
            true
        );
        Assert.Equal(
            payload,
            JsonSerializer.Serialize(TrainingStore.Resolve(legacy), Contract.Json)
        );
        var policy = new QualityPolicy(Mode: "selective", AutoApprove: true);
        Assert.Contains(
            "Retrain",
            Assert
                .Throws<WorkflowException>(() => QualityValidation.Validate(policy, legacy))
                .Message
        );
        QualityValidation.Validate(new(), legacy);
        var packet = db.Packet(policy, legacy);
        db.Training.Apply(packet);
        packet.Documents = WorkflowAssembly.Assemble(packet);
        var routed = db.Quality.Route(packet);
        Assert.False(routed.AutoApprove);
        Assert.Contains(routed.Items, item => item.Reason.Contains("Retrain"));

        db.Training.Approve(model.Id, model.Hash, "reviewer");
        var current = db.Training.Freeze(new(model.Id));
        Assert.NotEqual(legacy.Hash, current.Hash);
        QualityValidation.Validate(policy, current);
        Assert.Throws<WorkflowException>(() =>
            QualityValidation.Validate(policy with { MinimumHeldOut = 51 }, current)
        );
        Assert.Throws<WorkflowException>(() =>
            QualityValidation.Validate(policy with { MaximumErrorUpperBound = .05 }, current)
        );
        var updated = db.Packet(policy, current);
        db.Training.Apply(updated);
        updated.Documents = WorkflowAssembly.Assemble(updated);
        Assert.True(db.Quality.Route(updated).AutoApprove);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublishedUnknownOnlyHoldoutRoutesManuallyUntilReplacementIsPublished(bool clone)
    {
        using var db = new QualityDatabase();
        db.Training.Import(QualityDatabase.UnknownAndInvoices(4));
        var model = db.Training.Train(new("Original classifier"));
        // Restore the historical all-unknown evaluation and matching approved catalog payload.
        var historical = model.Artifact with
        {
            Evaluation = new("held-out", 50, 50, 1, TrainingClassifier.ErrorUpperBound(0, 50), .95),
        };
        var payload = JsonSerializer.Serialize(historical, Contract.Json);
        var retained = model with
        {
            Artifact = historical,
            Hash = TrainingClassifier.Hash(payload),
            Approved = true,
            ApprovedBy = "reviewer",
        };
        var legacy = new TrainingModelRef(retained.Id, retained.Hash, payload, true);
        var policy = new QualityPolicy(Mode: "selective", AutoApprove: true);
        var capabilities = new WorkflowCapabilities(Quality: policy, Training: legacy);
        var baseline = db.Store.Accept(db.Packet(), null, new()).Packet!.EffectiveWorkflow;
        var expected = WorkflowRegistry.WithHash(
            baseline with
            {
                DefaultSplit = new("separate"),
                Capabilities = capabilities,
            }
        );
        var original = db
            .Store.Workflows.Catalog()
            .Entries.Single(e =>
                e.Kind == "workflow" && e.Id == baseline.Id && e.Version == baseline.Version
            );
        original = original with
        {
            Workflow = original.Workflow! with
            {
                DefaultSplit = expected.DefaultSplit,
                Capabilities = capabilities,
            },
        };
        using (var c = db.Store.Open())
        using (var q = c.CreateCommand())
        {
            q.CommandText = "UPDATE training_models SET json=$model WHERE id=$id";
            q.Parameters.AddWithValue("$model", JsonSerializer.Serialize(retained, Contract.Json));
            q.Parameters.AddWithValue("$id", retained.Id);
            Assert.Equal(1, q.ExecuteNonQuery());
            q.CommandText =
                "UPDATE workflow_catalog SET json=$entry WHERE kind='workflow' AND id=$workflow AND version=1";
            q.Parameters.AddWithValue("$entry", JsonSerializer.Serialize(original, Contract.Json));
            q.Parameters.AddWithValue("$workflow", original.Id);
            Assert.Equal(1, q.ExecuteNonQuery());
            // A draft saved before upgrade must still pass today's checks to publish.
            q.CommandText =
                "INSERT INTO workflow_catalog(kind,id,version,revision,json) VALUES('workflow','old-draft',1,1,$draft)";
            q.Parameters.AddWithValue(
                "$draft",
                JsonSerializer.Serialize(
                    original with
                    {
                        Id = "old-draft",
                        Status = "draft",
                    },
                    Contract.Json
                )
            );
            Assert.Equal(1, q.ExecuteNonQuery());
        }

        var store = new Store(db.Store.Configuration);
        var training = new TrainingStore(store);
        var quality = new QualityStore(store, training);
        var registry = store.Workflows;
        Assert.Contains(
            "Retrain",
            Assert
                .Throws<WorkflowException>(() => registry.Publish("workflow", "old-draft", 1, 1))
                .Message
        );
        Assert.Throws<WorkflowException>(() =>
            QualityValidation.ValidateForProcessing(
                policy with
                {
                    RequireIndependentReviewer = false,
                },
                legacy
            )
        );
        Assert.Throws<WorkflowException>(() =>
            QualityValidation.ValidateForProcessing(
                policy with
                {
                    SyntheticEvaluation = true,
                },
                legacy
            )
        );
        Assert.Equal(legacy, training.Freeze(legacy));
        Assert.Throws<WorkflowException>(() =>
            training.Approve(retained.Id, retained.Hash, "reviewer")
        );
        Packet Accept(WorkflowSelection selection)
        {
            var result = store.Accept(db.Packet(), null, selection);
            Assert.Equal(200, result.Code);
            var packet = store.Get(result.Packet!.Id)!;
            training.Apply(packet);
            packet.Documents = WorkflowAssembly.Assemble(packet);
            return packet;
        }
        var explicitSelection = new WorkflowSelection(original.Id, original.Version);
        foreach (var selection in new WorkflowSelection[] { new(), explicitSelection })
        {
            var packet = Accept(selection);
            Assert.Equal(expected.Hash, packet.EffectiveWorkflow.Hash);
            Assert.Equal(capabilities, packet.EffectiveWorkflow.Capabilities);
            Assert.Equal("invoice", Assert.Single(packet.Pages).PredictedType);
            var decision = quality.Route(packet);
            Assert.False(decision.AutoApprove);
            Assert.Contains(decision.Items, item => item.Reason.Contains("Retrain"));
        }

        var draft = clone
            ? registry.Clone("workflow", original.Id, 1, original.Revision, "Replacement")
            : registry.NewVersion("workflow", original.Id, 1, original.Revision);
        Assert.Equal("draft", draft.Status);
        Assert.Equal(
            capabilities with
            {
                Quality = policy with { AutoApprove = false },
            },
            draft.Workflow!.Capabilities
        );
        CatalogEntry Enable(TrainingModelRef reference) =>
            registry.Edit(
                "workflow",
                draft.Id,
                draft.Version,
                draft with
                {
                    Workflow = draft.Workflow! with
                    {
                        Capabilities = capabilities with { Training = reference },
                    },
                }
            );
        Assert.Contains("Retrain", Assert.Throws<WorkflowException>(() => Enable(legacy)).Message);
        training.Import(QualityDatabase.UnknownAndInvoices(250));
        var replacement = training.Train(new("Replacement classifier"));
        Assert.Throws<WorkflowException>(() => Enable(new(replacement.Id)));
        training.Approve(replacement.Id, replacement.Hash, "reviewer");
        var edited = Enable(new(replacement.Id));
        var published = registry.Publish("workflow", edited.Id, edited.Version, edited.Revision);
        Assert.Equal(expected.Hash, Accept(new()).EffectiveWorkflow.Hash);
        registry.SetDefault(new(published.Id, published.Version));
        var updated = Accept(new());
        Assert.Equal(replacement.Hash, updated.EffectiveWorkflow.Capabilities!.Training!.Hash);
        Assert.True(quality.Route(updated).AutoApprove);
        var old = Accept(explicitSelection);
        Assert.Equal(expected.Hash, old.EffectiveWorkflow.Hash);
        Assert.False(quality.Route(old).AutoApprove);
        Assert.Equal(legacy, training.Freeze(legacy));
    }

    [Fact]
    public void RoutingRequiresFiniteQualifiedScoresAndPositiveEvaluationEvidence()
    {
        Assert.True(TrainingClassifier.Routable("invoice", .95, .95));
        Assert.False(TrainingClassifier.Routable("invoice", .94, .95));
        Assert.False(TrainingClassifier.Routable("unknown", 1, .95));
        Assert.False(TrainingClassifier.Routable("invoice", double.PositiveInfinity, .95));
        Assert.False(TrainingClassifier.Routable("invoice", double.NaN, .95));
        Assert.False(TrainingClassifier.Routable("invoice", .95, double.NegativeInfinity));
        using var db = new QualityDatabase();
        var frozen = db.Train();
        Assert.DoesNotContain("routableOnly", frozen.Payload!);
        var model = TrainingStore.Resolve(frozen);
        var evaluation = model.Evaluation;
        foreach (
            var invalid in new[]
            {
                evaluation with
                {
                    Examples = 0,
                    Correct = 0,
                },
                evaluation with
                {
                    ErrorUpperBound = double.NaN,
                },
                evaluation with
                {
                    Threshold = double.PositiveInfinity,
                },
            }
        )
            Assert.Throws<WorkflowException>(() =>
                TrainingClassifier.RequireRouteEvaluation(model with { Evaluation = invalid })
            );
    }

    [Fact]
    public void LegacyDefaultAndRawHeuristicScoresNeverAutoapprove()
    {
        using var db = new QualityDatabase();
        Assert.False(db.Quality.Route(db.Packet()).AutoApprove);
        var routed = db.Quality.Route(db.Packet(new(Mode: "selective")));
        Assert.False(routed.AutoApprove);
        Assert.Contains(routed.Items, i => i.Reason.Contains("Uncalibrated"));
        Assert.Throws<WorkflowException>(() =>
            QualityValidation.Validate(new(Mode: "selective", AutoApprove: true), null)
        );
    }

    [Fact]
    public void SamplingIsStableAndIndependentOfClassificationConfidence()
    {
        var policy = new QualityPolicy(SampleRate: .5);
        Assert.Equal(QualityStore.Sample("p", "h", policy), QualityStore.Sample("p", "h", policy));
        Assert.False(QualityStore.Sample("p", "h", policy with { SampleRate = 0 }));
        Assert.True(QualityStore.Sample("p", "h", policy with { SampleRate = 1 }));
        var sampled = Enumerable
            .Range(0, 1000)
            .Count(i => QualityStore.Sample(i.ToString(), "h", policy));
        Assert.InRange(sampled, 400, 600);
    }

    [Fact]
    public void EvaluatedRealProvenanceFixtureCanAutoapproveOfflineButSyntheticAndTestCannot()
    {
        using var db = new QualityDatabase();
        var model = db.Train();
        var policy = new QualityPolicy(Mode: "selective", AutoApprove: true, SampleRate: 1);
        var packet = db.Packet(policy, model);
        Assert.False(db.Quality.Route(packet).AutoApprove); // No actual model checkpoint yet.
        db.Training.Apply(packet);
        packet.Documents = WorkflowAssembly.Assemble(packet);
        var decision = db.Quality.Route(packet);
        Assert.True(decision.AutoApprove);
        Assert.Empty(db.Quality.Tasks(packet.Id));
        packet.Status = "approved";
        using (var c = new SqliteConnection(db.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            db.Quality.OnProcessed(c, tx, packet, decision);
            tx.Commit();
        }
        var task = Assert.Single(db.Quality.Tasks(packet.Id));
        Assert.Equal(packet.Revision, task.PacketRevision);
        Assert.Equal("approved", task.Snapshot.Status);
        Assert.DoesNotContain(db.Training.Examples(), e => e.PacketId == packet.Id);
        packet.TestRun = true;
        Assert.False(db.Quality.Route(packet).AutoApprove);
        Assert.Throws<WorkflowException>(() =>
            QualityValidation.Validate(policy with { SyntheticEvaluation = true }, model)
        );
        var synthetic = db.Train(true);
        Assert.Throws<WorkflowException>(() => QualityValidation.Validate(policy, synthetic));
    }

    [Fact]
    public void BoundaryUncertaintyAndExternalValidationBlockAutomation()
    {
        using var db = new QualityDatabase();
        var model = db.Train();
        var policy = new QualityPolicy(Mode: "selective", AutoApprove: true);
        var packet = db.Packet(policy, model);
        db.Training.Apply(packet);
        Assert.False(db.Quality.Route(packet, ["Reference lookup is ambiguous."]).AutoApprove);
        packet.Workflow = packet.Workflow! with { DefaultSplit = new("classifier") };
        Assert.Contains(db.Quality.Route(packet).Items, i => i.Reason.Contains("Boundary policy"));
        Assert.Throws<WorkflowException>(() =>
            QualityValidation.Validate(policy with { Threshold = .99 }, model)
        );
    }

    [Fact]
    public void ReviewCaptureAndQaAreTransactionalAndSnapshotsAreIndependent()
    {
        using var db = new QualityDatabase();
        var before = db.Packet(new(SampleRate: 1));
        db.Store.Save(before); // Production review always has a stored packet for lineage checks.
        var after = JsonSerializer.Deserialize<Packet>(
            JsonSerializer.Serialize(before, Contract.Json),
            Contract.Json
        )!;
        after.Revision++;
        after.Status = "approved";
        using (var c = new SqliteConnection(db.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            db.Quality.OnReview(c, tx, before, after, "primary");
            tx.Rollback();
        }
        Assert.Empty(db.Quality.Tasks());
        Assert.Empty(db.Training.Examples());
        using (var c = new SqliteConnection(db.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            db.Quality.OnReview(c, tx, before, after, "primary");
            tx.Commit();
        }
        var task = Assert.Single(db.Quality.Tasks());
        after.Documents[0].Type = "pod";
        Assert.Equal("invoice", task.Snapshot.Documents[0].Type);
        Assert.False(Assert.Single(db.Training.Examples()).Synthetic); // Offline processing does not imply synthetic source.
        Assert.Throws<WorkflowException>(() =>
            db.Quality.Complete(task.Id, new(1, "pass"), "primary")
        );
        var completed = db.Quality.Complete(task.Id, new(1, "pass"), "independent");
        Assert.Equal("completed", completed.Status);
        Assert.Throws<WorkflowException>(() =>
            db.Quality.Complete(task.Id, new(1, "fail"), "another")
        );
    }

    [Fact]
    public void QualityFailureReopensOnlyMatchingApprovedRevision()
    {
        using var db = new QualityDatabase();
        var packet = db.Packet(new(SampleRate: 1));
        packet.Status = "approved";
        db.Store.Save(packet);
        using (var c = new SqliteConnection(db.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            db.Quality.OnReview(c, tx, packet, packet, "primary");
            tx.Commit();
        }
        var task = Assert.Single(db.Quality.Tasks());
        db.Quality.Complete(task.Id, new(1, "fail", "Wrong type"), "independent");
        Assert.Equal("review", db.Store.Get(packet.Id)!.Status);
        Assert.Equal(2, db.Store.Get(packet.Id)!.Revision);
        Assert.Equal("invoice", task.Snapshot.Documents[0].Type);
    }

    [Fact]
    public void RetentionDeletesUntrainedExamplesButBlocksModelDependencies()
    {
        using var db = new QualityDatabase();
        var packet = db.Packet();
        db.Training.Import([
            new("packet-row", "invoice amount", "invoice", false, "test", packet.Id),
        ]);
        var retention = new QualityRetentionParticipant();
        using (var c = new SqliteConnection(db.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            Assert.Empty(retention.Blockers(c, tx, packet));
            retention.Purge(c, tx, packet);
            tx.Commit();
        }
        Assert.Empty(db.Training.Examples());
        db.Train();
        db.Training.Import([
            new("packet-row", "invoice amount", "invoice", false, "test", packet.Id),
        ]);
        using (var c = new SqliteConnection(db.Store.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            Assert.NotEmpty(retention.Blockers(c, tx, packet));
            Assert.Throws<WorkflowException>(() => retention.Purge(c, tx, packet));
        }
    }
}
