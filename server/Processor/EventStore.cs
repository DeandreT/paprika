using Microsoft.Data.Sqlite;

namespace paprika;

public sealed record ProcessorEvent(
    string EventId,
    string PacketId,
    long Sequence,
    int Revision,
    string Kind,
    string Status,
    string? Stage,
    DateTimeOffset OccurredAt,
    string? ReviewUrl
);

public sealed record ProcessorEventItem(ProcessorEvent Event, string Delivery, int Attempts);

public sealed record ProcessorEventPage(ProcessorEventItem[] Items, long NextAfter, bool HasMore);

internal static class EventStore
{
    // Store.Save also has an autocommit path. Capture transitions in the packet write itself,
    // not in an observer that could miss a commit or announce a rolled-back revision.
    internal static void Initialize(SqliteConnection db, bool processorEnabled)
    {
        using var tx = db.BeginTransaction();
        using var q = db.CreateCommand();
        q.Transaction = tx;
        // Installed triggers still run on human edits while the processor API is disabled.
        if (!processorEnabled)
        {
            q.CommandText =
                "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='processor_events'";
            if (q.ExecuteScalar() is null)
                return;
        }
        q.CommandText = """
            CREATE TABLE IF NOT EXISTS processor_events(
                packet_id TEXT NOT NULL, sequence INTEGER NOT NULL, revision INTEGER NOT NULL,
                kind TEXT NOT NULL, status TEXT NOT NULL, stage TEXT,
                occurred INTEGER NOT NULL DEFAULT (unixepoch()),
                binding TEXT, delivery TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0,
                due INTEGER, lease TEXT, PRIMARY KEY(packet_id,sequence));
            CREATE INDEX IF NOT EXISTS processor_events_due ON processor_events(due) WHERE due IS NOT NULL;
            """;
        q.ExecuteNonQuery();

        // SQLite stores the trigger without its final semicolon. Replace older definitions
        // under the same write lock, leaving event history and outstanding deliveries intact.
        const string trigger = """
            CREATE TRIGGER processor_transition AFTER UPDATE OF json ON packets
            WHEN EXISTS (SELECT 1 FROM processor_events WHERE packet_id=NEW.id)
              AND (NEW.json->>'$.revision' IS NOT OLD.json->>'$.revision'
                OR NEW.json->>'$.status' IS NOT OLD.json->>'$.status'
                OR (NEW.json->>'$.status'='processing'
                  AND NEW.json->>'$.processing.stage' IS NOT OLD.json->>'$.processing.stage'))
            BEGIN
                INSERT INTO processor_events(packet_id,sequence,revision,kind,status,stage,binding,delivery,due)
                SELECT NEW.id,sequence+1,NEW.json->>'$.revision',
                    CASE NEW.json->>'$.status'
                        WHEN 'review' THEN CASE
                            WHEN NEW.json->>'$.clarification.hold.revision' = NEW.json->>'$.revision'
                                THEN 'held'
                            WHEN NEW.json->>'$.clarification.resolution.revision' = NEW.json->>'$.revision'
                                THEN 'resolved'
                            WHEN OLD.json->>'$.status' IN ('review','approved') THEN 'corrected'
                            ELSE 'reviewRequired' END
                        WHEN 'approved' THEN 'approved'
                        WHEN 'failed' THEN 'failed'
                        WHEN 'cancelled' THEN 'cancelled'
                        WHEN 'queued' THEN 'requeued'
                        ELSE 'progress' END,
                    NEW.json->>'$.status',
                    CASE WHEN NEW.json->>'$.processing.stage' IN ('reading','classifying','simulating')
                        AND NEW.json->>'$.status'='processing' THEN NEW.json->>'$.processing.stage' END,
                    binding, CASE WHEN binding IS NULL THEN 'off' ELSE 'pending' END,
                    CASE WHEN binding IS NOT NULL THEN 0 END
                FROM processor_events WHERE packet_id=NEW.id ORDER BY sequence DESC LIMIT 1;
            END
            """;
        q.CommandText =
            "SELECT sql FROM sqlite_schema WHERE type='trigger' AND name='processor_transition'";
        if (q.ExecuteScalar() as string != trigger)
        {
            q.CommandText = "DROP TRIGGER IF EXISTS processor_transition; " + trigger + ";";
            q.ExecuteNonQuery();
        }
        tx.Commit();
    }

    internal static void Accept(
        SqliteConnection db,
        SqliteTransaction tx,
        Packet packet,
        ProcessorClient client,
        IConfiguration config
    )
    {
        var binding = NotificationRoute.Binding(config, client.Id, packet.EffectiveWorkflow.Id);
        using var q = db.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            INSERT INTO processor_events(packet_id,sequence,revision,kind,status,binding,delivery,due)
            VALUES($id,1,$revision,'accepted',$status,$binding,
                CASE WHEN $binding IS NULL THEN 'off' ELSE 'pending' END,
                CASE WHEN $binding IS NOT NULL THEN 0 END)
            """;
        q.Parameters.AddWithValue("$id", packet.Id);
        q.Parameters.AddWithValue("$revision", packet.Revision);
        q.Parameters.AddWithValue("$status", packet.Status);
        q.Parameters.AddWithValue("$binding", (object?)binding ?? DBNull.Value);
        q.ExecuteNonQuery();
    }

    internal const string Columns = """
        e.packet_id,e.sequence,e.revision,e.kind,e.status,e.stage,e.occurred,e.delivery,e.attempts
        """;

    internal static ProcessorEventItem Item(SqliteDataReader row)
    {
        var id = row.GetString(0);
        var sequence = row.GetInt64(1);
        var revision = row.GetInt32(2);
        var status = row.GetString(4);
        return new(
            new(
                $"{id}:{sequence}",
                id,
                sequence,
                revision,
                row.GetString(3),
                status,
                row.IsDBNull(5) ? null : row.GetString(5),
                DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(6)),
                status == "review" ? $"/?review={id}&revision={revision}" : null
            ),
            row.GetString(7),
            row.GetInt32(8)
        );
    }

    // Authorize within the same snapshot as the page read or retry write.
    private static bool Visible(SqliteCommand q, ProcessorClient client, string id)
    {
        q.CommandText = """
            SELECT p.json->>'$.workflow.id' FROM packets p
            JOIN processor_submissions s ON s.packet_id=p.id
            WHERE p.id=$id AND s.client_id=$client
            AND NOT EXISTS (SELECT 1 FROM operations_tombstones WHERE packet_id=p.id)
            """;
        q.Parameters.AddWithValue("$id", id);
        q.Parameters.AddWithValue("$client", client.Id);
        return q.ExecuteScalar() is string workflow && client.Allows(workflow);
    }

    internal static ProcessorEventPage? Page(
        Store store,
        ProcessorClient client,
        string id,
        long after,
        int limit
    )
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var q = db.CreateCommand();
        q.Transaction = tx;
        if (!Visible(q, client, id))
            return null;
        q.CommandText = $"""
            SELECT {Columns} FROM processor_events e
            WHERE packet_id=$id AND sequence>$after ORDER BY sequence LIMIT $limit
            """;
        q.Parameters.AddWithValue("$after", after);
        q.Parameters.AddWithValue("$limit", limit + 1);
        using var rows = q.ExecuteReader();
        var items = new List<ProcessorEventItem>();
        while (items.Count < limit && rows.Read())
            items.Add(Item(rows));
        var more = items.Count == limit && rows.Read();
        return new(items.ToArray(), items.LastOrDefault()?.Event.Sequence ?? after, more);
    }

    internal static int Retry(Store store, ProcessorClient client, string id, long sequence)
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        using var q = db.CreateCommand();
        q.Transaction = tx;
        if (!Visible(q, client, id))
            return 404;
        q.CommandText = """
            UPDATE processor_events SET delivery='pending',attempts=0,due=0
            WHERE packet_id=$id AND sequence=$sequence AND delivery='failed'
            """;
        q.Parameters.AddWithValue("$sequence", sequence);
        var changed = q.ExecuteNonQuery();
        tx.Commit();
        return changed == 1 ? 202 : 409;
    }
}
