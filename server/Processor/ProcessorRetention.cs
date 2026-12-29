using Microsoft.Data.Sqlite;

namespace paprika;

internal sealed class ProcessorRetention : IOperationsRetentionParticipant
{
    public string Name => "processor";
    public string[] Tables => ["processor_submissions"];

    public string[] Blockers(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Packet packet
    ) => [];

    public void Purge(SqliteConnection connection, SqliteTransaction transaction, Packet packet)
    {
        // Keep only the non-reusable binding. A delayed retry cannot recreate deleted content.
        using var q = connection.CreateCommand();
        q.Transaction = transaction;
        q.CommandText = """
            UPDATE processor_submissions
            SET client_id=NULL, occurrence_key=NULL, context=NULL, packet_id=NULL
            WHERE packet_id=$id
            """;
        q.Parameters.AddWithValue("$id", packet.Id);
        q.ExecuteNonQuery();
    }
}
