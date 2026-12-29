using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

public sealed partial class OperationsPlatformStore
{
    // Packet writes come from several modules, including older clients. Keep only queue
    // metadata here and update it in the source transaction, including physical purge.
    private static void InitializeWorklist(SqliteConnection c)
    {
        using var tx = c.BeginTransaction(deferred: false);
        using var exists = Command(
            c,
            tx,
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='operations_work_packets'"
        );
        if (exists.ExecuteScalar() is not null)
            return;
        using var create = Command(
            c,
            tx,
            """
            CREATE VIEW operations_packet_metadata AS
            SELECT id, json_extract(json,'$.status') AS status,
                coalesce(json_extract(json,'$.revision'),1) AS revision,
                coalesce(json_extract(json,'$.workflow.id'),'legacy-logistics') AS workflow,
                json_extract(json,'$.clarification') IS NOT NULL AND
                    json_extract(json,'$.clarification.resolution') IS NULL AS held,
                (SELECT json_group_array(DISTINCT json_extract(d.value,'$.type'))
                    FROM json_each(packets.json,'$.documents') d
                    WHERE json_extract(d.value,'$.type') IS NOT NULL) AS types
            FROM packets;
            CREATE TABLE operations_work_packets(id TEXT PRIMARY KEY, status TEXT, revision INTEGER,
                workflow TEXT NOT NULL, held INTEGER NOT NULL, types TEXT NOT NULL);
            INSERT INTO operations_work_packets SELECT * FROM operations_packet_metadata;
            CREATE INDEX operations_work_status ON operations_work_packets(status,id,revision);
            CREATE TRIGGER operations_packet_added AFTER INSERT ON packets BEGIN
                INSERT INTO operations_work_packets SELECT * FROM operations_packet_metadata WHERE id=NEW.id
                ON CONFLICT(id) DO UPDATE SET status=excluded.status, revision=excluded.revision,
                    workflow=excluded.workflow, held=excluded.held, types=excluded.types;
            END;
            CREATE TRIGGER operations_packet_changed AFTER UPDATE OF json ON packets BEGIN
                UPDATE operations_work_packets SET (status,revision,workflow,held,types) =
                    (SELECT status,revision,workflow,held,types FROM operations_packet_metadata WHERE id=NEW.id)
                    WHERE id=NEW.id;
            END;
            CREATE TRIGGER operations_packet_deleted AFTER DELETE ON packets BEGIN
                DELETE FROM operations_work_packets WHERE id=OLD.id;
            END;
            CREATE TABLE operations_work_tasks(id TEXT PRIMARY KEY, packet_id TEXT NOT NULL,
                packet_revision INTEGER NOT NULL, workflow TEXT, state TEXT NOT NULL DEFAULT 'pending',
                priority INTEGER, due INTEGER, created INTEGER, owner TEXT, lease INTEGER);
            INSERT INTO operations_work_tasks(id,packet_id,packet_revision)
                SELECT id,packet_id,packet_revision FROM operations_tasks;
            CREATE INDEX operations_work_packet ON operations_work_tasks(packet_id,packet_revision);
            CREATE INDEX operations_work_scope ON operations_work_tasks(workflow,state);
            CREATE INDEX operations_work_state ON operations_work_tasks(state,lease);
            CREATE TRIGGER operations_task_added AFTER INSERT ON operations_tasks BEGIN
                INSERT INTO operations_work_tasks(id,packet_id,packet_revision)
                    VALUES(NEW.id,NEW.packet_id,NEW.packet_revision);
            END;
            CREATE TRIGGER operations_task_changed AFTER UPDATE OF json ON operations_tasks BEGIN
                UPDATE operations_work_tasks SET state='pending' WHERE id=OLD.id;
            END;
            CREATE TRIGGER operations_task_deleted AFTER DELETE ON operations_tasks BEGIN
                DELETE FROM operations_work_tasks WHERE id=OLD.id;
            END;
            """
        );
        create.ExecuteNonQuery();
        tx.Commit();
    }

    private static void IndexTask(SqliteConnection c, SqliteTransaction tx, OperationsTask task)
    {
        using var update = Command(
            c,
            tx,
            """
            UPDATE operations_work_tasks SET workflow=$workflow, state=$state, priority=$priority,
                due=$due, created=$created, owner=$owner, lease=$lease WHERE id=$id
            """,
            ("$id", task.Id),
            ("$workflow", task.WorkflowId),
            ("$state", task.State),
            ("$priority", task.Priority),
            ("$due", task.DueAt.UtcTicks),
            ("$created", task.CreatedAt.UtcTicks),
            ("$owner", task.ClaimedBy),
            ("$lease", task.LeaseUntil?.UtcTicks)
        );
        update.ExecuteNonQuery();
    }

    internal void Synchronize(
        SqliteConnection c,
        SqliteTransaction tx,
        DateTimeOffset now,
        string? packetId
    )
    {
        // Pending rows are pre-upgrade tasks or writes from an older binary. Materialize
        // only their IDs before updating the state index that identified them.
        using var missing = Command(
            c,
            tx,
            "SELECT id FROM operations_work_tasks WHERE state='pending'"
                + (packetId is null ? "" : " AND packet_id=$packet"),
            ("$packet", packetId)
        );
        var pending = new List<string>();
        using (var reader = missing.ExecuteReader())
            while (reader.Read())
                pending.Add(reader.GetString(0));
        foreach (var id in pending)
        {
            using var read = Command(
                c,
                tx,
                "SELECT json FROM operations_tasks WHERE id=$id",
                ("$id", id)
            );
            IndexTask(c, tx, Decode<OperationsTask>((string)read.ExecuteScalar()!));
        }

        using var reviews = Command(
            c,
            tx,
            """
            SELECT p.json FROM operations_work_packets w JOIN packets p ON p.id=w.id
            WHERE w.status='review' AND NOT EXISTS
                (SELECT 1 FROM operations_tasks t WHERE t.packet_id=w.id AND t.packet_revision=w.revision)
            AND NOT EXISTS (SELECT 1 FROM operations_tombstones a WHERE a.packet_id=w.id)
            """ + (packetId is null ? "" : " AND w.id=$packet"),
            ("$packet", packetId)
        );
        using (var reader = reviews.ExecuteReader())
        {
            while (reader.Read())
            {
                var packet = Decode<Packet>(reader.GetString(0));
                CreateTask(c, tx, packet, now, null);
            }
        }

        using var changed = Command(
            c,
            tx,
            """
            SELECT t.json, p.id IS NULL OR p.status NOT IN ('review','approved')
                OR p.revision<>w.packet_revision OR p.workflow<>w.workflow OR a.packet_id IS NOT NULL AS obsolete
            FROM operations_work_tasks w
            LEFT JOIN operations_work_packets p ON p.id=w.packet_id
            LEFT JOIN operations_tombstones a ON a.packet_id=w.packet_id
            JOIN operations_tasks t ON t.id=w.id
            WHERE w.state IN ('available','claimed') AND (obsolete OR w.lease<=$now)
            """ + (packetId is null ? "" : " AND w.packet_id=$packet"),
            ("$now", now.UtcTicks),
            ("$packet", packetId)
        );
        var updates = new List<OperationsTask>();
        using (var reader = changed.ExecuteReader())
        {
            while (reader.Read())
            {
                var task = Expire(Decode<OperationsTask>(reader.GetString(0)), now);
                if (reader.GetBoolean(1))
                    task = Event(
                        task with
                        {
                            State = "superseded",
                            ClaimedBy = null,
                            LeaseUntil = null,
                            Outcome = "packet changed",
                        },
                        now,
                        "system",
                        "superseded"
                    );
                updates.Add(task);
            }
        }
        foreach (var task in updates)
            Save(c, tx, task);
    }

    private OperationsTask CreateTask(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet packet,
        DateTimeOffset now,
        string? requester
    )
    {
        var workflow = packet.EffectiveWorkflow;
        var policy = workflow.Capabilities?.Operations;
        var task = new OperationsTask(
            Guid.NewGuid().ToString("N"),
            packet.Id,
            workflow.Id,
            packet.Revision,
            1,
            "available",
            policy?.DefaultPriority ?? 0,
            now,
            (requester is null ? packet.CreatedAt : now).AddHours(ReviewSlaHours(policy)),
            null,
            null,
            null,
            [
                new(
                    now,
                    requester ?? "system",
                    requester is null ? "created" : "review requested",
                    1
                ),
            ],
            policy?.LeaseSeconds ?? 900
        );
        using var insert = Command(
            c,
            tx,
            "INSERT INTO operations_tasks VALUES($id,$packet,$revision,$json)",
            ("$id", task.Id),
            ("$packet", packet.Id),
            ("$revision", packet.Revision),
            ("$json", JsonSerializer.Serialize(task, Contract.Json))
        );
        insert.ExecuteNonQuery();
        IndexTask(c, tx, task);
        return task;
    }
}
