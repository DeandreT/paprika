using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

public sealed record OperationsWorklistQuery(
    string? View = null,
    string? Workflow = null,
    string? DocumentType = null,
    string? Owner = null,
    string? PacketId = null,
    string? Sort = null,
    int? Page = null,
    int? PageSize = null
);

public sealed record OperationsWorklistCounts(
    int Active,
    int Mine,
    int Available,
    int Overdue,
    int Clarification,
    int History,
    int Claimed,
    int Completed
);

public sealed record OperationsWorklistItem(
    OperationsTask Task,
    string[] DocumentTypes,
    bool AwaitingClarification,
    bool Overdue
);

public sealed record OperationsWorklistPage(
    OperationsWorklistItem[] Items,
    OperationsWorklistCounts Counts,
    int Total,
    int Page,
    int PageSize,
    string[] Workflows,
    string[] DocumentTypes,
    string[] Owners,
    OperationsIdentity Identity
);

public sealed partial class OperationsPlatformStore
{
    private const string Permission =
        "($admin OR w.workflow IN (SELECT value FROM json_each($allowed)))";

    private static string Allowed(OperationsIdentity identity) =>
        JsonSerializer.Serialize(identity.Workflows.Where(identity.CanRead));

    public OperationsTaskStats Stats(OperationsIdentity identity)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = DateTimeOffset.UtcNow;
        Synchronize(c, tx, now, null);
        using var q = Command(
            c,
            tx,
            """
            SELECT count(*), count(*) FILTER (WHERE state='available'), count(*) FILTER (WHERE state='claimed'),
                count(*) FILTER (WHERE state='completed'), count(*) FILTER (WHERE state IN ('available','claimed') AND due<$now)
            FROM operations_work_tasks w WHERE
            """ + Permission,
            ("$admin", identity.Administrator),
            ("$allowed", Allowed(identity)),
            ("$now", now.UtcTicks)
        );
        using var r = q.ExecuteReader();
        r.Read();
        var stats = new OperationsTaskStats(
            r.GetInt32(0),
            r.GetInt32(1),
            r.GetInt32(2),
            r.GetInt32(3),
            r.GetInt32(4)
        );
        r.Close();
        tx.Commit();
        return stats;
    }

    public OperationsWorklistPage Worklist(
        OperationsIdentity identity,
        OperationsWorklistQuery query,
        DateTimeOffset? at = null
    )
    {
        var size = query.PageSize ?? 20;
        var page = query.Page ?? 1;
        if (size is < 1 or > 100 || page < 1)
            throw new OperationsConflict("Use a positive page and a page size from 1 to 100.", 400);
        var order = query.Sort switch
        {
            null or "priority" => "priority DESC, due",
            "deadline" => "due, priority DESC",
            _ => throw new OperationsConflict("Choose priority or deadline order.", 400),
        };
        var view = query.View switch
        {
            null or "active" => "active",
            "mine" => "mine",
            "available" => "state='available'",
            "overdue" => "overdue",
            "clarification" => "pending",
            "history" => "NOT active",
            _ => throw new OperationsConflict("Unknown worklist view.", 400),
        };
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var now = at ?? DateTimeOffset.UtcNow;
        Synchronize(c, tx, now, query.PacketId);
        var scope =
            """
                WITH visible AS (
                    SELECT w.*, p.types, w.state IN ('available','claimed') AS active,
                        w.state='claimed' AND w.owner=$me AS mine,
                        w.state IN ('available','claimed') AND w.due<$now AS overdue,
                        w.state IN ('available','claimed') AND p.held AS pending
                    FROM operations_work_tasks w JOIN operations_work_packets p ON p.id=w.packet_id AND p.workflow=w.workflow
                    WHERE NOT EXISTS (SELECT 1 FROM operations_tombstones a WHERE a.packet_id=w.packet_id)
                    AND
                """
            + Permission
            + (query.PacketId is null ? "" : " AND w.packet_id=$packet")
            + " ) ";
        const string filtered = """
            , matching AS (
                SELECT * FROM visible WHERE ($workflow IS NULL OR workflow=$workflow)
                AND ($owner IS NULL OR owner=$owner)
                AND ($type IS NULL OR $type IN (SELECT value FROM json_each(types)))
            )
            """;
        var allowed = Allowed(identity);
        SqliteCommand Query(string sql) =>
            Command(
                c,
                tx,
                scope + sql,
                ("$admin", identity.Administrator),
                ("$allowed", allowed),
                ("$me", identity.Name),
                ("$now", now.UtcTicks),
                ("$packet", query.PacketId),
                ("$workflow", query.Workflow),
                ("$owner", query.Owner),
                ("$type", query.DocumentType)
            );

        // Options come only from visible tasks, never the user directory or global catalog.
        var options = new List<string>[] { new(), new(), new() };
        using (
            var facets = Query(
                """
                SELECT 0, workflow FROM visible
                UNION SELECT 1, value FROM visible, json_each(types)
                UNION SELECT 2, owner FROM visible WHERE state='claimed' AND owner IS NOT NULL
                ORDER BY 1,2
                """
            )
        )
        using (var r = facets.ExecuteReader())
            while (r.Read())
                options[r.GetInt32(0)].Add(r.GetString(1));

        OperationsWorklistCounts counts;
        int total;
        using (
            var count = Query(
                filtered
                    + $"""
                    SELECT count(*) FILTER (WHERE active), count(*) FILTER (WHERE mine),
                        count(*) FILTER (WHERE state='available'), count(*) FILTER (WHERE overdue),
                        count(*) FILTER (WHERE pending), count(*) FILTER (WHERE NOT active),
                        count(*) FILTER (WHERE state='claimed'), count(*) FILTER (WHERE state='completed'),
                        count(*) FILTER (WHERE {view}) FROM matching
                    """
            )
        )
        using (var r = count.ExecuteReader())
        {
            r.Read();
            counts = new(
                r.GetInt32(0),
                r.GetInt32(1),
                r.GetInt32(2),
                r.GetInt32(3),
                r.GetInt32(4),
                r.GetInt32(5),
                r.GetInt32(6),
                r.GetInt32(7)
            );
            total = r.GetInt32(8);
        }
        // A claim or filter change can empty the last page. Return the last valid page
        // in this same snapshot rather than forcing another client synchronization.
        page = Math.Min(page, 1 + Math.Max(0, total - 1) / size);
        var items = new List<OperationsWorklistItem>();
        using var rows = Query(
            filtered
                + $"""
                , slice AS MATERIALIZED (
                    SELECT id, types, pending, overdue, priority, due, created FROM matching WHERE {view}
                    ORDER BY {order}, created, id LIMIT $limit OFFSET $offset
                )
                SELECT t.json, types, pending, overdue FROM slice s JOIN operations_tasks t ON t.id=s.id
                ORDER BY {order}, created, s.id
                """
        );
        rows.Parameters.AddWithValue("$limit", size);
        rows.Parameters.AddWithValue("$offset", (page - 1) * size);
        using (var r = rows.ExecuteReader())
            while (r.Read())
                items.Add(
                    new(
                        Decode<OperationsTask>(r.GetString(0)),
                        Decode<string[]>(r.GetString(1)),
                        r.GetBoolean(2),
                        r.GetBoolean(3)
                    )
                );
        tx.Commit();
        return new(
            [.. items],
            counts,
            total,
            page,
            size,
            [.. options[0]],
            [.. options[1]],
            [.. options[2]],
            identity
        );
    }
}
