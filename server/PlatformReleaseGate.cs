using Microsoft.Data.Sqlite;

namespace paprika;

public static class PlatformReleaseGate
{
    public static void Ensure(Store store, Packet packet)
    {
        if (
            packet.EffectiveWorkflow.Capabilities?.Reference?.RequireVerified != true
            && packet.EffectiveWorkflow.Capabilities?.Extraction is null
        )
            return;
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: true);
        Ensure(c, tx, packet, new ConnectorCatalog(store.Configuration));
    }

    public static void Ensure(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet packet,
        ConnectorCatalog? connectors = null
    )
    {
        if (Blocker(c, tx, packet, connectors) is { } blocker)
            throw new WorkflowException(409, blocker.Message);
    }

    internal static (string Kind, string Message)? Blocker(
        SqliteConnection c,
        SqliteTransaction tx,
        Packet packet,
        ConnectorCatalog? connectors,
        bool? allVerified = null
    )
    {
        if (ExtractionPlatform.Blockers(c, tx, packet).FirstOrDefault() is { } error)
            return ("extraction", error);
        if (
            packet.EffectiveWorkflow.Capabilities?.Reference?.RequireVerified == true
            && !(
                allVerified
                ?? ReferenceService.IsVerified(
                    c,
                    tx,
                    packet,
                    allowSynthetic: true,
                    config: connectors
                )
            )
        )
            return (
                "references",
                "Verify required business references for this exact revision before exporting or delivering."
            );
        return null;
    }
}
