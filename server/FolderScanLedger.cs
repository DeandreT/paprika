using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

internal sealed record FolderScanHeader(
    string Id,
    int Generation,
    string Binding,
    ConnectorImportRequest Selection,
    FolderScanCounts? Finished = null
);

internal sealed record FolderScanEntry(
    string Name,
    long Length,
    long Modified,
    string Status,
    int Attempts = 0,
    string? Error = null,
    string? PacketId = null
);

internal sealed class FolderScanLedger(SqliteConnection db, string connector)
{
    private SqliteCommand Command(string sql, SqliteTransaction? tx = null)
    {
        var q = db.CreateCommand();
        q.Transaction = tx;
        q.CommandText = sql;
        q.Parameters.AddWithValue("$connector", connector);
        return q;
    }

    public static void Initialize(Store store)
    {
        using var c = store.Open();
        using var q = c.CreateCommand();
        q.CommandText = """
            CREATE TABLE IF NOT EXISTS folder_scans(connector TEXT PRIMARY KEY COLLATE NOCASE, header TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS folder_scan_entries(
                connector TEXT COLLATE NOCASE NOT NULL, ordinal INTEGER NOT NULL, entry TEXT NOT NULL,
                staged_key TEXT, candidate TEXT, PRIMARY KEY(connector,ordinal));
            """;
        q.ExecuteNonQuery();
    }

    public (FolderScanHeader? Header, List<FolderScanEntry> Rows) Read()
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var q = Command("SELECT header FROM folder_scans WHERE connector=$connector", tx);
        var header = q.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<FolderScanHeader>(json, Contract.Json)
            : null;
        var rows = new List<FolderScanEntry>();
        // Submission commits the packet and key together. A process can exit before our next
        // checkpoint. Resolve that window even for GET/finish and even if the source is gone.
        q.CommandText = """
            SELECT e.entry, e.candidate, k.packet_id FROM folder_scan_entries e
            LEFT JOIN intake_keys k ON k.key=e.staged_key
            WHERE e.connector=$connector ORDER BY e.ordinal
            """;
        using var reader = q.ExecuteReader();
        while (reader.Read())
        {
            var row = JsonSerializer.Deserialize<FolderScanEntry>(
                reader.GetString(0),
                Contract.Json
            )!;
            if (!reader.IsDBNull(2))
                row = row with
                {
                    Status = reader.GetString(1) == reader.GetString(2) ? "imported" : "duplicate",
                    PacketId = reader.GetString(2),
                    Error = null,
                };
            rows.Add(row);
        }
        return (header, rows);
    }

    public void Save(FolderScanHeader header, List<FolderScanEntry>? replace, CancellationToken ct)
    {
        using var tx = db.BeginTransaction();
        using var q = Command("INSERT OR REPLACE INTO folder_scans VALUES($connector,$header)", tx);
        q.Parameters.AddWithValue("$header", JsonSerializer.Serialize(header, Contract.Json));
        q.ExecuteNonQuery();
        if (replace is not null)
        {
            q.CommandText = "DELETE FROM folder_scan_entries WHERE connector=$connector";
            q.ExecuteNonQuery();
            q.CommandText =
                "INSERT INTO folder_scan_entries(connector,ordinal,entry) VALUES($connector,$ordinal,$entry)";
            var ordinal = q.Parameters.Add("$ordinal", SqliteType.Integer);
            var entry = q.Parameters.Add("$entry", SqliteType.Text);
            for (var i = 0; i < replace.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                ordinal.Value = i;
                entry.Value = JsonSerializer.Serialize(replace[i], Contract.Json);
                q.ExecuteNonQuery();
            }
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public void Stage(int index, string key, string candidate)
    {
        using var q = Command(
            "UPDATE folder_scan_entries SET staged_key=$key,candidate=$candidate WHERE connector=$connector AND ordinal=$i"
        );
        q.Parameters.AddWithValue("$key", key);
        q.Parameters.AddWithValue("$candidate", candidate);
        q.Parameters.AddWithValue("$i", index);
        if (q.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Scan changed. Refresh before continuing.");
    }

    public void Checkpoint(int index, FolderScanEntry row)
    {
        using var q = Command(
            // A storage failure can mean the packet commit succeeded but its reply was lost.
            // Preserve the recovery join until a definite outcome or the next staging attempt.
            row.Status == "unavailable"
                ? "UPDATE folder_scan_entries SET entry=$entry WHERE connector=$connector AND ordinal=$i"
                : "UPDATE folder_scan_entries SET entry=$entry,staged_key=NULL,candidate=NULL WHERE connector=$connector AND ordinal=$i"
        );
        q.Parameters.AddWithValue("$entry", JsonSerializer.Serialize(row, Contract.Json));
        q.Parameters.AddWithValue("$i", index);
        if (q.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Scan changed. Refresh before continuing.");
    }
}

internal sealed class FolderScanRetention : IOperationsRetentionParticipant
{
    public string Name => "folder-scans";
    public string[] Tables => ["folder_scans", "folder_scan_entries"];

    public string[] Blockers(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Packet packet
    )
    {
        // Committed scan references (including in-flight recovery) always have a connector
        // intake key. ConnectorRetentionParticipant already blocks purging those packets.
        return [];
    }

    public void Purge(SqliteConnection connection, SqliteTransaction transaction, Packet packet) { }
}
