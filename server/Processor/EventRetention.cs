using Microsoft.Data.Sqlite;

namespace paprika;

internal sealed class EventRetention(Store store) : IOperationsRetentionParticipant
{
    public string Name => "processor-events";
    public string[] Tables => ["processor_events"];

    public string[] Blockers(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Packet packet
    )
    {
        using var q = connection.CreateCommand();
        q.Transaction = transaction;
        q.CommandText = """
            SELECT 1 FROM processor_events WHERE packet_id=$id AND lease IS NOT NULL AND due>$now LIMIT 1
            """;
        q.Parameters.AddWithValue("$id", packet.Id);
        q.Parameters.AddWithValue("$now", store.Clock.GetUtcNow().ToUnixTimeSeconds());
        return q.ExecuteScalar() is null ? [] : ["A notification is in flight."];
    }

    public void Purge(SqliteConnection connection, SqliteTransaction transaction, Packet packet)
    {
        using var q = connection.CreateCommand();
        q.Transaction = transaction;
        q.CommandText = "DELETE FROM processor_events WHERE packet_id=$id";
        q.Parameters.AddWithValue("$id", packet.Id);
        q.ExecuteNonQuery();
    }
}
