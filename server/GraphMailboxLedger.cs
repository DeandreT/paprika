using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace paprika;

internal sealed record GraphItemReceipt(
    string AttachmentKey,
    string Status,
    string? AttachmentId = null,
    string? DuplicateOfPacketId = null
);

internal sealed record GraphReceipt(
    string SourceKey,
    string MessageKey,
    string Status,
    string? PacketId,
    GraphItemReceipt[] Attachments,
    DateTimeOffset RecordedAt,
    long Sequence = 0
)
{
    internal GraphReceipt FilterLinks(Func<string, bool> canRead)
    {
        string? Visible(string? id) => id is not null && canRead(id) ? id : null;
        return this with
        {
            PacketId = Visible(PacketId),
            Attachments = Attachments
                .Select(item =>
                    item with
                    {
                        DuplicateOfPacketId = Visible(item.DuplicateOfPacketId),
                    }
                )
                .ToArray(),
        };
    }
}

internal sealed record GraphMailboxStatus(
    string SourceKey,
    string State,
    string? Failure,
    DateTimeOffset? NotBefore,
    DateTimeOffset? UpdatedAt,
    int PendingMessages,
    string? PendingMessageKey,
    string? PendingEventId,
    bool RecoveryRequired,
    string? RecoveryId,
    string? MissingAcknowledgementId,
    GraphReceipt[] Receipts
);

// Only the two administrator-only locator routes return this type. Store the provider IDs,
// not subjects, bodies, addresses, filenames, Graph links or credentials.
internal sealed record GraphLocator(string MessageId, Dictionary<string, string> AttachmentIds)
{
    public string[] MissingAttachmentKeys { get; set; } = [];
    public bool EvidenceTruncated { get; set; }

    public override string ToString() => nameof(GraphLocator);
}

// Only protected provider data is serialized here. A staged page is not a committed cursor.
internal sealed class GraphCheckpoint
{
    public string? Cursor { get; set; }
    public string? PendingPage { get; set; }
    public string? PageId { get; set; }
    public int Count { get; set; }
    public int Position { get; set; }
    public string? PendingMessageKey { get; set; }
    public string? PendingLocator { get; set; }
    public bool RecoveryRequired { get; set; }
    public string? RecoveryId { get; set; }
    public string? MissingAcknowledgementId { get; set; }
    internal string? PendingEventId =>
        PendingLocator is null ? null : ReferencePolicies.Hash(EventKey);
    public string State { get; set; } = "new";
    public string? Failure { get; set; }
    public DateTimeOffset? NotBefore { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    internal string EventKey => $"{PageId}:{Position}";
}

// Invoked inside Store.Accept's transaction. No provider dependency or I/O here.
internal sealed record GraphSubmission(
    string EventKey,
    GraphReceipt Receipt,
    string ProtectedLocator
)
{
    internal void Accept(SqliteConnection db, SqliteTransaction tx, Packet packet)
    {
        var items = Receipt.Attachments.ToArray();
        var next = 0;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$source", Receipt.SourceKey);
        command.Parameters.AddWithValue("$packet", packet.Id);
        var hash = command.Parameters.Add("$hash", SqliteType.Text);
        for (var i = 0; i < items.Length; i++)
        {
            if (items[i].Status != "imported")
                continue;
            var attachment = packet.Attachments[next++];
            hash.Value = attachment.Sha256!;
            command.CommandText = """
                INSERT OR IGNORE INTO mailbox_content(source,hash,packet_id)
                VALUES($source,$hash,$packet);
                SELECT packet_id FROM mailbox_content WHERE source=$source AND hash=$hash;
                """;
            var first = (string)command.ExecuteScalar()!;
            items[i] = items[i] with
            {
                AttachmentId = attachment.Id,
                DuplicateOfPacketId = first == packet.Id ? null : first,
            };
        }
        if (next != packet.Attachments.Count)
            throw new InvalidOperationException("Mailbox attachment count changed.");
        var receipt = Receipt with { PacketId = packet.Id, Attachments = items };
        ApplyHints(packet, receipt);
        packet.MailboxReceiptSequence = GraphMailboxLedger.Insert(
            db,
            tx,
            EventKey,
            receipt,
            ProtectedLocator
        );
    }

    internal static void ApplyHints(Packet packet, GraphReceipt receipt)
    {
        if (receipt.Attachments.Any(item => item.Status is "limit" or "tooLarge" or "rejected"))
            packet.Audit.Add(
                new(
                    packet.CreatedAt,
                    "some mailbox files excluded; check source receipt",
                    packet.Revision
                )
            );
        if (receipt.Attachments.Any(item => item.DuplicateOfPacketId is not null))
            packet.Audit.Add(
                new(
                    packet.CreatedAt,
                    "previously received document; check for a forwarded copy",
                    packet.Revision
                )
            );
    }
}

internal sealed class GraphMailboxLedger
{
    private readonly Store store;

    private readonly IDataProtectionProvider protection;

    private readonly OperationsPlatformStore operations;

    public GraphMailboxLedger(
        Store store,
        IDataProtectionProvider protection,
        OperationsPlatformStore operations
    )
    {
        this.store = store;
        this.protection = protection;
        this.operations = operations;
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS mailbox_sync(source TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS mailbox_receipts(
                sequence INTEGER PRIMARY KEY, event TEXT NOT NULL UNIQUE,
                source TEXT NOT NULL, message TEXT NOT NULL, packet_id TEXT UNIQUE, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS mailbox_history ON mailbox_receipts(source,sequence);
            CREATE INDEX IF NOT EXISTS mailbox_message ON mailbox_receipts(source,message);
            CREATE TABLE IF NOT EXISTS mailbox_content(
                source TEXT NOT NULL, hash TEXT NOT NULL, packet_id TEXT NOT NULL,
                PRIMARY KEY(source,hash));
            """;
        command.ExecuteNonQuery();
        command.CommandText =
            "SELECT 1 FROM pragma_table_info('mailbox_receipts') WHERE name='locator'";
        if (command.ExecuteScalar() is null)
        {
            command.CommandText = "ALTER TABLE mailbox_receipts ADD COLUMN locator TEXT";
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private IDataProtector Protector(string source, string eventKey) =>
        protection.CreateProtector("paprika.Mailbox.Locator.v1", source, eventKey);

    private GraphLocator Unseal(string source, string eventKey, string encrypted) =>
        JsonSerializer.Deserialize<GraphLocator>(
            Protector(source, eventKey).Unprotect(encrypted),
            Contract.Json
        )!;

    internal GraphLocator ObserveMessage(string source, GraphCheckpoint progress, string messageId)
    {
        var locator = progress.PendingLocator is { } encrypted
            ? Unseal(source, progress.EventKey, encrypted)
            : new GraphLocator(messageId, new());
        if (locator.MessageId != messageId)
            throw new GraphMailboxException(GraphFailure.InvalidResponse);
        if (progress.PendingLocator is null || locator.MissingAttachmentKeys.Length != 0)
        {
            locator.MissingAttachmentKeys = [];
            SaveLocator(source, progress, locator);
        }
        return locator;
    }

    internal void SaveLocator(string source, GraphCheckpoint progress, GraphLocator locator)
    {
        progress.PendingLocator = Protector(source, progress.EventKey)
            .Protect(JsonSerializer.Serialize(locator, Contract.Json));
        Save(source, progress);
    }

    internal GraphLocator? PendingLocator(string source, string eventId)
    {
        var progress = Load(source);
        if (
            progress.PendingEventId != eventId
            || progress.PendingLocator is null
            || Completed(progress.EventKey)
        )
            return null;
        return Unseal(source, progress.EventKey, progress.PendingLocator);
    }

    internal GraphLocator? ReceiptLocator(string source, long sequence)
    {
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText =
            "SELECT event,locator,packet_id FROM mailbox_receipts WHERE source=$source AND sequence=$sequence";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$sequence", sequence);
        using var reader = command.ExecuteReader();
        if (
            !reader.Read()
            || reader.IsDBNull(1)
            || (!reader.IsDBNull(2) && operations.IsArchived(reader.GetString(2)))
        )
            return null;
        return Unseal(source, reader.GetString(0), reader.GetString(1));
    }

    // OS closes the handle on process loss. Never unlink a lock file under another host.
    internal FileStream Acquire(string source)
    {
        try
        {
            return new(
                Path.Combine(store.Root, $"mailbox-{source}.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            );
        }
        catch (IOException)
        {
            throw new WorkflowException(409, "Mailbox sync is busy or its lock is unavailable.");
        }
    }

    internal GraphCheckpoint Load(string source)
    {
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT json FROM mailbox_sync WHERE source=$source";
        command.Parameters.AddWithValue("$source", source);
        return command.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<GraphCheckpoint>(json, Contract.Json)!
            : new();
    }

    internal void Save(string source, GraphCheckpoint progress)
    {
        progress.UpdatedAt = store.Clock.GetUtcNow();
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO mailbox_sync(source,json) VALUES($source,$json)
            ON CONFLICT(source) DO UPDATE SET json=excluded.json
            """;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(progress, Contract.Json));
        command.ExecuteNonQuery();
    }

    internal bool Completed(string eventKey)
    {
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM mailbox_receipts WHERE event=$event";
        command.Parameters.AddWithValue("$event", eventKey);
        return command.ExecuteScalar() is not null;
    }

    internal void Record(GraphCheckpoint progress, GraphReceipt receipt)
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        Insert(db, tx, progress.EventKey, receipt, progress.PendingLocator!);
        tx.Commit();
    }

    internal static long Insert(
        SqliteConnection db,
        SqliteTransaction tx,
        string eventKey,
        GraphReceipt receipt,
        string encrypted
    )
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO mailbox_receipts(event,source,message,packet_id,json,locator)
            VALUES($event,$source,$message,$packet,$json,$locator) RETURNING sequence
            """;
        command.Parameters.AddWithValue("$locator", encrypted);
        command.Parameters.AddWithValue("$event", eventKey);
        command.Parameters.AddWithValue("$source", receipt.SourceKey);
        command.Parameters.AddWithValue("$message", receipt.MessageKey);
        command.Parameters.AddWithValue("$packet", (object?)receipt.PacketId ?? DBNull.Value);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(receipt, Contract.Json));
        return (long)command.ExecuteScalar()!;
    }

    internal static void RestoreHints(
        SqliteConnection db,
        SqliteTransaction tx,
        long sequence,
        Packet packet
    )
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT json FROM mailbox_receipts WHERE sequence=$sequence";
        command.Parameters.AddWithValue("$sequence", sequence);
        if (command.ExecuteScalar() is not string json)
            throw new WorkflowException(409, "The original mailbox receipt is unavailable.");
        GraphSubmission.ApplyHints(
            packet,
            JsonSerializer.Deserialize<GraphReceipt>(json, Contract.Json)!
        );
    }

    internal GraphReceipt? ForPacket(string id) =>
        store.Get(id)?.MailboxReceiptSequence is { } sequence
            ? Read("WHERE sequence=$sequence", ("$sequence", sequence)).SingleOrDefault()
            : Read("WHERE packet_id=$packet", ("$packet", id)).SingleOrDefault();

    internal GraphReceipt[] ForMessage(string source, string message) =>
        Read(
            "WHERE source=$source AND message=$message",
            ("$source", source),
            ("$message", message)
        );

    internal GraphMailboxStatus Status(string source, long? before = null)
    {
        var progress = Load(source);
        return new(
            source,
            progress.State,
            progress.Failure,
            progress.NotBefore,
            progress.UpdatedAt,
            progress.Count - progress.Position,
            progress.PendingMessageKey,
            progress.PendingEventId,
            progress.RecoveryRequired,
            progress.RecoveryId,
            progress.MissingAcknowledgementId,
            Read(
                    "WHERE source=$source AND sequence<$before ORDER BY sequence DESC LIMIT 50",
                    ("$source", source),
                    ("$before", before ?? long.MaxValue)
                )
                .Select(receipt => receipt.FilterLinks(id => !operations.IsArchived(id)))
                .ToArray()
        );
    }

    private GraphReceipt[] Read(string clause, params (string Name, object Value)[] parameters)
    {
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT json,sequence FROM mailbox_receipts " + clause;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var receipts = new List<GraphReceipt>();
        while (reader.Read())
        {
            var receipt = JsonSerializer.Deserialize<GraphReceipt>(
                reader.GetString(0),
                Contract.Json
            )!;
            receipts.Add(receipt with { Sequence = reader.GetInt64(1) });
        }
        return receipts.ToArray();
    }
}
