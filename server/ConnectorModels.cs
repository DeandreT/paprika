namespace paprika;

public sealed record ConnectorImportRequest(
    string? WorkflowId = null,
    int? WorkflowVersion = null,
    bool TestRun = false,
    // Keep the serialized request in existing folder intake keys unchanged when unpinned.
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )] int? WorkflowRevision = null
);

public sealed record ConnectorImportResult(
    string Name,
    string Status,
    string? PacketId,
    string? Error = null,
    IntakeFileOutcome? File = null
);

public sealed record ConnectorDeliveryRequest(string PacketId, int Revision);

public sealed record ConnectorReceiptRequest(string BusinessStatus, string ReceiptId);

public sealed record ConnectorDelivery(
    string Id,
    string ConnectorId,
    string PacketId,
    int Revision,
    string IdempotencyKey,
    string ContentHash,
    string Status,
    int Attempts,
    bool TransportAcknowledged,
    string BusinessStatus,
    string? ReceiptId,
    DateTimeOffset CreatedAt,
    string? Error,
    string WorkflowHash = "",
    string? RequestedBy = null,
    string? ReceiptRecordedBy = null,
    string ConnectorBindingHash = "",
    bool SyntheticReferenceEvidence = false
);
