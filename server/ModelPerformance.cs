using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

public sealed record ModelConfusionCell(string Actual, string Predicted, int Count, int Eligible);

// Only observed pairs are stored. A large taxonomy must not allocate a square matrix.
public sealed record ModelHeldOut(int Total, int Correct, ModelConfusionCell[] Cells)
{
    internal static ModelHeldOut Measure(
        (TrainingExample Example, TrainingPrediction Prediction)[] predictions,
        double threshold
    )
    {
        var cells = predictions
            .GroupBy(x => (Actual: x.Example.Label, Predicted: x.Prediction.Label))
            .Select(group => new ModelConfusionCell(
                group.Key.Actual,
                group.Key.Predicted,
                group.Count(),
                group.Count(x =>
                    TrainingClassifier.Routable(x.Prediction.Label, x.Prediction.Score, threshold)
                )
            ))
            .ToArray();
        return new(
            predictions.Length,
            cells.Where(c => c.Actual == c.Predicted).Sum(c => c.Count),
            cells
        );
    }
}

public sealed record ModelPerformanceReport(
    string Id,
    string Hash,
    DateTimeOffset CreatedAt,
    string? DatasetSnapshotHash,
    bool Synthetic,
    int TrainingExamples,
    string[] Labels,
    bool NeedsReevaluation,
    TrainingEvaluation Evaluation,
    ModelHeldOut? HeldOut,
    ModelOutcomes Outcomes
);

internal static class ModelPerformance
{
    internal static ModelPerformanceReport Read(
        Store store,
        string id,
        CancellationToken cancellation
    )
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: true);
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            SELECT m.json,p.json FROM training_models m
            LEFT JOIN training_model_performance p ON p.model_id=m.id
                AND p.model_hash=json_extract(m.json,'$.hash')
            WHERE m.id=$id
            """;
        q.Parameters.AddWithValue("$id", id);
        TrainingModelResponse model;
        ModelHeldOut? heldOut;
        using (var row = q.ExecuteReader())
        {
            if (!row.Read())
                throw new WorkflowException(404, "Training model not found.");
            model = JsonSerializer.Deserialize<TrainingModelResponse>(
                row.GetString(0),
                Contract.Json
            )!;
            heldOut = row.IsDBNull(1)
                ? null
                : JsonSerializer.Deserialize<ModelHeldOut>(row.GetString(1), Contract.Json);
        }
        var artifact = model.Artifact;
        bool legacy = TrainingClassifier.NeedsReevaluation(artifact);
        return new(
            id,
            model.Hash,
            model.CreatedAt,
            artifact.DatasetSnapshotHash,
            artifact.Synthetic,
            artifact.TrainingExamples,
            artifact.Labels,
            legacy,
            artifact.Evaluation,
            legacy ? null : heldOut,
            ModelOutcomes.Read(c, tx, id, model.Hash, cancellation)
        );
    }
}
