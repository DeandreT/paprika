using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

public sealed record ModelOutcomes(
    int SampleLimit,
    bool Truncated,
    int AttributedRuns,
    int SyntheticRuns,
    int UnverifiedRuns,
    int ManualOnly,
    int AutomationEnabled,
    int AutomaticRoutes,
    int MissingRoutes,
    int ReviewedPages,
    int CorrectedPages,
    int IncompleteReviews
)
{
    private const int Limit = 50;
    private const int MaxReviews = 20;

    // Project only the evidence used here. In particular, never deserialize page text,
    // frozen token weights, field results or the full artifact catalog into the report.
    private sealed record Applied(string Id, string PredictedType, double Confidence);

    private sealed record Assignment(string Type, string[] PageIds);

    private sealed record Binding(string Id, string Hash);

    private sealed record Capabilities(Binding? Training, QualityPolicy? Quality);

    private sealed record Workflow(string Hash, Capabilities? Capabilities);

    private sealed record Snapshot(
        string Id,
        int Revision,
        Workflow? Workflow,
        Processing? Processing,
        Applied[] Pages,
        Assignment[] Documents,
        Audit[] Audit
    );

    internal static ModelOutcomes Read(
        SqliteConnection c,
        SqliteTransaction tx,
        string modelId,
        string hash,
        CancellationToken cancellation
    )
    {
        var result = new ModelOutcomes(Limit, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        using var q = c.CreateCommand();
        q.Transaction = tx;
        // Use the expression index in insertion order. Apply the limit before loading
        // any snapshots, including when most candidates are archived or tests.
        q.CommandText = """
            SELECT id FROM packets WHERE json_extract(json,'$.workflow.capabilities.training.id') IS NOT NULL
                AND json_extract(json,'$.workflow.capabilities.training.id')=$model
            ORDER BY rowid DESC LIMIT $limit
            """;
        q.Parameters.AddWithValue("$model", modelId);
        q.Parameters.AddWithValue("$limit", Limit + 1);
        var ids = new List<string>();
        using (var rows = q.ExecuteReader())
            while (rows.Read())
                ids.Add(rows.GetString(0));
        bool hasArchives = OperationsPlatformStore.TableExists(c, tx, "operations_tombstones");
        var binding = new Binding(modelId, hash);
        foreach (var id in ids.Take(Limit))
        {
            cancellation.ThrowIfCancellationRequested();
            if (hasArchives && OperationsPlatformStore.IsArchived(c, tx, id))
                continue;
            try
            {
                result = result.Include(c, tx, id, binding);
            }
            catch (JsonException)
            {
                result = result with { UnverifiedRuns = result.UnverifiedRuns + 1 };
            }
        }
        return result with { Truncated = ids.Count > Limit };
    }

    private ModelOutcomes Include(
        SqliteConnection c,
        SqliteTransaction tx,
        string id,
        Binding binding
    )
    {
        var unavailable = this with { UnverifiedRuns = UnverifiedRuns + 1 };
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.Parameters.AddWithValue("$id", id);
        // Same test/demo ancestry rule as PagePredictionEvidence.Synthetic, but bound
        // dashboard work even for very long histories. Missing/cyclic chains fail closed.
        q.CommandText = """
            WITH RECURSIVE lineage(parent, mode, test) AS (
                SELECT json_extract(json,'$.parentPacketId'),json_extract(json,'$.mode'),json_extract(json,'$.testRun')
                FROM packets WHERE id=$id
                UNION ALL
                SELECT json_extract(p.json,'$.parentPacketId'),json_extract(p.json,'$.mode'),json_extract(p.json,'$.testRun')
                FROM lineage l JOIN packets p ON p.id=l.parent LIMIT 32
            )
            SELECT CASE WHEN MAX(mode='demo' OR COALESCE(test,0)) THEN 1
                WHEN MAX(parent IS NULL) AND COUNT(mode)=COUNT(*) THEN 0 END FROM lineage
            """;
        if (q.ExecuteScalar() is not long synthetic)
            return unavailable;
        if (synthetic != 0)
            return this with { SyntheticRuns = SyntheticRuns + 1 };
        q.CommandText =
            "SELECT json FROM artifacts WHERE packet_id=$id AND name GLOB 'predicted-*' LIMIT 2";
        Snapshot original;
        using (var rows = q.ExecuteReader())
        {
            if (!rows.Read())
                return unavailable;
            original = JsonSerializer.Deserialize<Snapshot>(rows.GetString(0), Contract.Json)!;
            if (
                rows.Read()
                || original is null
                || original.Id != id
                || original.Processing?.Stage != "complete"
                || original.Workflow?.Capabilities is not { } capabilities
                || capabilities.Training != binding
                || original.Pages is not { Length: > 0 and <= 250 }
            )
                return unavailable;
        }
        var policy = original.Workflow?.Capabilities?.Quality;
        if (policy?.SyntheticEvaluation == true)
            return this with { SyntheticRuns = SyntheticRuns + 1 };
        q.CommandText = "SELECT json FROM packets WHERE id=$id";
        var current = JsonSerializer.Deserialize<Snapshot>(
            (string)q.ExecuteScalar()!,
            Contract.Json
        )!;
        if (
            current is null
            || current.Id != id
            || current.Revision < original.Revision
            || current.Pages is null
            || !current
                .Pages.Select(p => p.Id)
                .ToHashSet()
                .SetEquals(original.Pages.Select(p => p.Id))
            || current.Workflow != original.Workflow
            || !MatchesCheckpoints(q, original.Pages, binding.Hash)
        )
            return unavailable;

        var counted = this with { AttributedRuns = AttributedRuns + 1 };
        // A workflow without a quality policy records a manual decision with no model hash.
        q.CommandText =
            "SELECT json FROM quality_decisions WHERE packet_id=$id AND revision=$revision";
        q.Parameters.AddWithValue("$revision", original.Revision);
        var route = q.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<QualityDecision>(json, Contract.Json)
            : null;
        if (
            route is null
            || route.PacketId != id
            || route.Revision != original.Revision
            || route.ModelHash != (policy is null ? null : binding.Hash)
            || route.Mode != (policy?.Mode ?? "manual")
            || (route.AutoApprove && policy?.AutoApprove != true)
        )
            counted = counted with { MissingRoutes = MissingRoutes + 1 };
        else if (policy?.AutoApprove != true)
            counted = counted with { ManualOnly = ManualOnly + 1 };
        else
            counted = counted with
            {
                AutomationEnabled = AutomationEnabled + 1,
                AutomaticRoutes = AutomaticRoutes + (route.AutoApprove ? 1 : 0),
            };
        return counted.Reviews(q, original, current);
    }

    private static bool MatchesCheckpoints(SqliteCommand q, Applied[] pages, string hash)
    {
        q.CommandText =
            "SELECT page_id,json FROM training_predictions WHERE packet_id=$id AND model_hash=$hash LIMIT 251";
        q.Parameters.AddWithValue("$hash", hash);
        var applied = new Dictionary<string, TrainingPrediction>();
        using var rows = q.ExecuteReader();
        while (rows.Read())
            applied.Add(
                rows.GetString(0),
                JsonSerializer.Deserialize<TrainingPrediction>(rows.GetString(1), Contract.Json)!
            );
        return pages.Length == applied.Count
            && pages.All(p =>
                applied.Remove(p.Id, out var checkpoint)
                && checkpoint.Label == p.PredictedType
                && checkpoint.Score == p.Confidence
            );
    }

    private ModelOutcomes Reviews(SqliteCommand q, Snapshot original, Snapshot current)
    {
        var incomplete = this with { IncompleteReviews = IncompleteReviews + 1 };
        if (current.Audit is null)
            return incomplete;
        var events = current
            .Audit.Where(a =>
                a.Action is "review saved" or "approval invalidated; review saved" or "approved"
            )
            .ToArray();
        if (events.Length == 0)
            return this;
        if (
            events.Length > MaxReviews
            || events.Any(a =>
                string.IsNullOrWhiteSpace(a.Actor)
                || a.Actor == "automation"
                || a.Revision <= original.Revision
                || a.Revision > current.Revision
            )
        )
            return incomplete;
        var pageIds = original.Pages.Select(p => p.Id).ToHashSet();
        var changed = new HashSet<string>();
        var revisions = new Dictionary<int, Dictionary<string, string>>();
        q.CommandText = "SELECT json FROM revisions WHERE packet_id=$id AND revision=$revision";
        Dictionary<string, string>? Types(int revision)
        {
            if (revisions.TryGetValue(revision, out var saved))
                return saved;
            q.Parameters["$revision"].Value = revision;
            var snapshot =
                revision == current.Revision ? current
                : q.ExecuteScalar() is string json
                    ? JsonSerializer.Deserialize<Snapshot>(json, Contract.Json)
                : null;
            if (
                snapshot is null
                || snapshot.Id != original.Id
                || snapshot.Revision != revision
                || snapshot.Workflow != original.Workflow
                || snapshot.Documents is null
            )
                return null;
            var types = new Dictionary<string, string>();
            foreach (var document in snapshot.Documents)
            foreach (var page in document.PageIds)
                if (!pageIds.Contains(page) || !types.TryAdd(page, document.Type))
                    return null;
            if (types.Count != pageIds.Count)
                return null;
            return revisions[revision] = types;
        }
        foreach (var action in events)
        {
            if (
                Types(action.Revision - 1) is not { } before
                || Types(action.Revision) is not { } after
            )
                return incomplete;
            foreach (var page in pageIds)
                if (before[page] != after[page])
                    changed.Add(page);
        }
        return this with
        {
            ReviewedPages = ReviewedPages + pageIds.Count,
            CorrectedPages = CorrectedPages + changed.Count,
        };
    }
}
