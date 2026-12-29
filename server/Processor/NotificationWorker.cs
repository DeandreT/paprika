using Microsoft.Data.Sqlite;

namespace paprika;

internal sealed record NotificationClaim(
    ProcessorEvent Event,
    string Owner,
    string Workflow,
    string Binding,
    string Lease,
    int Attempt
);

internal sealed class NotificationWorker(
    IServiceProvider services,
    ILogger<NotificationWorker> logger
) : BackgroundService
{
    private const int MaxAttempts = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var store = services.GetRequiredService<Store>();
        if (!NotificationRoute.Enabled(store.Configuration))
            return;
        _ = services.GetRequiredService<OperationsPlatformStore>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await DispatchAsync(store, stoppingToken))
                    continue;
            }
            catch (SqliteException)
            {
                logger.LogWarning("Notification queue unavailable; will retry.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }

    // Reserve an attempt before sending. A crash after receipt but before our commit
    // can cause a duplicate, never a new event ID or an unbounded attempt count.
    internal static NotificationClaim? Claim(Store store)
    {
        using var db = store.Open();
        using var tx = db.BeginTransaction();
        using var q = db.CreateCommand();
        q.Transaction = tx;
        var now = store.Clock.GetUtcNow().ToUnixTimeSeconds();
        q.CommandText = $"""
            SELECT {EventStore.Columns},s.client_id,p.json->>'$.workflow.id',e.binding
            FROM processor_events e
            JOIN processor_submissions s ON s.packet_id=e.packet_id
            JOIN packets p ON p.id=e.packet_id
            WHERE e.due<=$now
            AND NOT EXISTS (SELECT 1 FROM operations_tombstones WHERE packet_id=e.packet_id)
            -- Due determines eligibility only. Fresh rows use zero and must not
            -- outrank older eligible retries or expired leases indefinitely.
            ORDER BY e.rowid LIMIT 1
            """;
        q.Parameters.AddWithValue("$now", now);
        using var row = q.ExecuteReader();
        if (!row.Read())
            return null;
        var item = EventStore.Item(row);
        var claim = new NotificationClaim(
            item.Event,
            row.GetString(9),
            row.GetString(10),
            row.GetString(11),
            Guid.NewGuid().ToString("N"),
            item.Attempts + 1
        );
        row.Close();
        q.Parameters.AddWithValue("$id", claim.Event.PacketId);
        q.Parameters.AddWithValue("$sequence", claim.Event.Sequence);
        if (claim.Attempt > MaxAttempts)
        {
            q.CommandText = """
                UPDATE processor_events SET delivery='failed',lease=NULL,due=NULL
                WHERE packet_id=$id AND sequence=$sequence
                """;
            q.ExecuteNonQuery();
            tx.Commit();
            return null;
        }
        q.CommandText = """
            UPDATE processor_events SET delivery='sending',attempts=attempts+1,lease=$lease,due=$now+60
            WHERE packet_id=$id AND sequence=$sequence
            """;
        q.Parameters.AddWithValue("$lease", claim.Lease);
        q.ExecuteNonQuery();
        tx.Commit();
        return claim;
    }

    internal static async Task<bool> DispatchAsync(
        Store store,
        CancellationToken ct,
        HttpMessageHandler? receiver = null
    )
    {
        if (!NotificationRoute.Enabled(store.Configuration) || Claim(store) is not { } claim)
            return false;
        int status;
        try
        {
            status = await NotificationRoute.SendAsync(store.Configuration, claim, ct, receiver);
        }
        catch (Exception ex)
            when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            status = 503;
        }
        catch (Exception ex)
            when (ex is InvalidDataException or FormatException or ArgumentException)
        {
            status = 400;
        }
        var retry = claim.Attempt < MaxAttempts && (status is 408 or 429 or >= 500);
        var state =
            status is >= 200 and < 300 ? "delivered"
            : retry ? "pending"
            : "failed";
        using var db = store.Open();
        using var q = db.CreateCommand();
        q.CommandText = """
            UPDATE processor_events SET delivery=$state,lease=NULL,due=$due
            WHERE packet_id=$id AND sequence=$sequence AND lease=$lease
            """;
        q.Parameters.AddWithValue("$id", claim.Event.PacketId);
        q.Parameters.AddWithValue("$sequence", claim.Event.Sequence);
        q.Parameters.AddWithValue("$lease", claim.Lease);
        q.Parameters.AddWithValue("$state", state);
        var due = store.Clock.GetUtcNow().ToUnixTimeSeconds() + (5 << (claim.Attempt - 1));
        q.Parameters.AddWithValue("$due", retry ? due : DBNull.Value);
        q.ExecuteNonQuery();
        return true;
    }
}
