using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

public sealed record ConnectorDeliveryEvent(
    long Sequence,
    string Kind,
    DateTimeOffset At,
    int Attempts,
    DateTimeOffset? StartedAt,
    DateTimeOffset? NextAttemptAt,
    int? BackoffSeconds,
    string? Reason,
    string? Actor,
    string? BusinessStatus
);

public sealed record ConnectorDeliveryHistory(
    ConnectorDelivery Delivery,
    ConnectorDeliveryEvent[] Events,
    long? NextBefore,
    bool Legacy,
    DateTimeOffset? NextAttemptAt
);

public static class ConnectorDeliveryHistoryEndpoints
{
    public static void MapConnectorDeliveryHistory(this RouteGroupBuilder api)
    {
        api.MapGet(
                "/deliveries/{id}/history",
                (string id, long? before, int? limit, ConnectorDeliveryStore deliveries) =>
                    PlatformReply.Run(() => deliveries.History(id, before, limit ?? 25))
            )
            .WithName("GetConnectorDeliveryHistory")
            .WithSummary(
                "Read committed delivery events newest first, before an exclusive sequence (1–100 events per page)."
            );
    }
}

public sealed partial class ConnectorDeliveryStore
{
    private const string HistorySchema = """
        CREATE TABLE IF NOT EXISTS connector_delivery_events(
            job_id TEXT NOT NULL REFERENCES connector_jobs(id),
            sequence INTEGER NOT NULL,
            packet_id TEXT NOT NULL,
            json TEXT NOT NULL,
            PRIMARY KEY(job_id, sequence)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS connector_delivery_events_packet ON connector_delivery_events(packet_id);
        """;

    private static void AppendEvent(
        SqliteConnection c,
        SqliteTransaction tx,
        ConnectorDelivery job,
        string kind,
        DateTimeOffset at,
        string? actor = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? nextAttemptAt = null,
        int? backoffSeconds = null
    )
    {
        // The same writer transaction assigns the sequence and commits the job snapshot.
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.Parameters.AddWithValue("$job", job.Id);
        q.CommandText =
            "SELECT COALESCE(MAX(sequence),0)+1 FROM connector_delivery_events WHERE job_id=$job";
        var sequence = Convert.ToInt64(q.ExecuteScalar());
        var entry = new ConnectorDeliveryEvent(
            sequence,
            kind,
            at,
            job.Attempts,
            startedAt,
            nextAttemptAt,
            backoffSeconds,
            startedAt is null ? null : job.Error,
            actor,
            kind == "receipt" ? job.BusinessStatus : null
        );
        q.CommandText =
            "INSERT INTO connector_delivery_events(job_id,sequence,packet_id,json) VALUES($job,$sequence,$packet,$json)";
        q.Parameters.AddWithValue("$sequence", sequence);
        q.Parameters.AddWithValue("$packet", job.PacketId);
        q.Parameters.AddWithValue("$json", JsonSerializer.Serialize(entry, Contract.Json));
        q.ExecuteNonQuery();
    }

    public ConnectorDeliveryHistory History(string id, long? before = null, int limit = 25)
    {
        if (before is <= 0 || limit is < 1 or > 100)
            throw new InvalidDataException(
                "Use a positive sequence and a limit between 1 and 100."
            );
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: true);
        var job = Read(c, tx, id) ?? throw new KeyNotFoundException("Delivery not found.");
        using var q = c.CreateCommand();
        q.Transaction = tx;
        q.Parameters.AddWithValue("$job", id);
        // Terminal jobs also have a legacy scheduler value. It isn't an outcome timestamp.
        DateTimeOffset? due = null;
        if (job.Status == "queued")
        {
            q.CommandText = "SELECT next_at FROM connector_jobs WHERE id=$job";
            if (
                DateTimeOffset.TryParseExact(
                    q.ExecuteScalar() as string,
                    "O",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal,
                    out var parsed
                )
            )
                due = parsed;
        }
        q.CommandText =
            "SELECT json_extract(json,'$.kind') FROM connector_delivery_events WHERE job_id=$job AND sequence=1";
        var legacy = q.ExecuteScalar() as string != "queued";
        q.CommandText = """
            SELECT json FROM connector_delivery_events
            WHERE job_id=$job AND sequence < $before ORDER BY sequence DESC LIMIT $limit
            """;
        q.Parameters.AddWithValue("$before", before ?? long.MaxValue);
        q.Parameters.AddWithValue("$limit", limit + 1);
        using var r = q.ExecuteReader();
        var events = new List<ConnectorDeliveryEvent>();
        while (events.Count < limit && r.Read())
            events.Add(
                JsonSerializer.Deserialize<ConnectorDeliveryEvent>(r.GetString(0), Contract.Json)!
            );
        long? nextBefore = events.Count == limit && r.Read() ? events[^1].Sequence : null;
        return new(job, events.ToArray(), nextBefore, legacy, due);
    }
}

public sealed class ConnectorDeliveryHistoryRetention : IOperationsRetentionParticipant
{
    public string Name => "connector-delivery-history";
    public string[] Tables => ["connector_delivery_events"];

    public string[] Blockers(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Packet packet
    )
    {
        using var q = connection.CreateCommand();
        q.Transaction = transaction;
        q.CommandText = "SELECT 1 FROM connector_delivery_events WHERE packet_id=$id LIMIT 1";
        q.Parameters.AddWithValue("$id", packet.Id);
        return q.ExecuteScalar() is null
            ? []
            : ["Connector delivery history requires explicit retention reconciliation."];
    }

    public void Purge(SqliteConnection connection, SqliteTransaction transaction, Packet packet) { }
}
