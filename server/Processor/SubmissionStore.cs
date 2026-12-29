using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace paprika;

// Request-only metadata. Keep it out of packet JSON, processing inputs and review history.
internal sealed record Submission(ProcessorClient Client, string Key, string? Context)
{
    internal string Binding { get; } =
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Client.Id + "\n" + Key)));

    internal void Accept(SqliteConnection db, SqliteTransaction tx, string packetId)
    {
        using var q = db.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            INSERT INTO processor_submissions(binding,packet_id,client_id,occurrence_key,context)
            VALUES($binding,$id,$client,$key,$context)
            """;
        q.Parameters.AddWithValue("$binding", Binding);
        q.Parameters.AddWithValue("$id", packetId);
        q.Parameters.AddWithValue("$client", Client.Id);
        q.Parameters.AddWithValue("$key", Key);
        q.Parameters.AddWithValue("$context", (object?)Context ?? DBNull.Value);
        q.ExecuteNonQuery();
    }

    // Called both before normalization and again under the acceptance write transaction.
    internal (Packet? Packet, int Code, string? Error)? Replay(
        SqliteConnection db,
        SqliteTransaction tx,
        Packet submitted,
        WorkflowSelection? selection
    )
    {
        using var q = db.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            SELECT packet_id,client_id,occurrence_key,context FROM processor_submissions
            WHERE binding=$binding
            """;
        q.Parameters.AddWithValue("$binding", Binding);
        using var reader = q.ExecuteReader();
        if (!reader.Read())
            return null;
        if (
            reader.IsDBNull(0)
            || reader.GetString(1) != Client.Id
            || reader.GetString(2) != Key
            || (reader.IsDBNull(3) ? null : reader.GetString(3)) != Context
        )
            return (null, 409, Store.IntakeKeyConflict);
        var id = reader.GetString(0);
        reader.Close();
        var original = Store.Read(db, tx, id);
        if (original is null)
            return (null, 503, "The submission receipt is unavailable.");
        if (
            OperationsPlatformStore.IsArchived(db, tx, id)
            || !Client.Allows(original.EffectiveWorkflow.Id)
            || selection != original.IntakeSelection
            || !submitted
                .Attachments.Select(a => (a.Name, a.Sha256, a.SizeBytes))
                .SequenceEqual(original.Attachments.Select(a => (a.Name, a.Sha256, a.SizeBytes)))
        )
            return (null, 409, Store.IntakeKeyConflict);
        return (original, 200, null);
    }
}

internal static class SubmissionStore
{
    internal static void Initialize(SqliteConnection db)
    {
        using var q = db.CreateCommand();
        q.CommandText = """
            CREATE TABLE IF NOT EXISTS processor_submissions(
                binding TEXT PRIMARY KEY NOT NULL, packet_id TEXT UNIQUE,
                client_id TEXT, occurrence_key TEXT, context TEXT);
            """;
        q.ExecuteNonQuery();
    }

    internal static Packet? Read(Store store, ProcessorClient client, string packetId) =>
        Lookup(store, client, packetId)?.Packet;

    internal static (Packet Packet, string Key)? Lookup(
        Store store,
        ProcessorClient client,
        string packetId
    )
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction(deferred: true);
        return Lookup(db, tx, client, packetId);
    }

    internal static (Packet Packet, string Key)? Lookup(
        SqliteConnection db,
        SqliteTransaction tx,
        ProcessorClient client,
        string packetId
    )
    {
        using var q = db.CreateCommand();
        q.Transaction = tx;
        q.CommandText = """
            SELECT occurrence_key FROM processor_submissions WHERE packet_id=$id AND client_id=$client
            """;
        q.Parameters.AddWithValue("$id", packetId);
        q.Parameters.AddWithValue("$client", client.Id);
        if (
            q.ExecuteScalar() is not string key
            || OperationsPlatformStore.IsArchived(db, tx, packetId)
            || Store.Read(db, tx, packetId) is not { } packet
            || !client.Allows(packet.EffectiveWorkflow.Id)
        )
            return null;
        return (packet, key);
    }
}
