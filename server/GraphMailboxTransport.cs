namespace paprika;

// One transport per configured source. Cursors are opaque, private provider links. Only the
// caller owns checkpoints; a successful read never acknowledges a page or advances a cursor.
internal interface IGraphMailboxTransport
{
    // null starts a sync. Return exactly one page and its nextLink or terminal deltaLink.
    Task<GraphDeltaPage> ReadDeltaAsync(string? cursor, int pageSize, CancellationToken ct);

    // Enumerate all attachment pages, including inline items. Never silently truncate.
    IAsyncEnumerable<GraphAttachment> ReadAttachmentsAsync(string messageId, CancellationToken ct);

    // Fetch raw file bytes. Enforce the cap while reading, even without Content-Length.
    Task<byte[]> ReadFileAsync(
        string messageId,
        string attachmentId,
        int maximumBytes,
        CancellationToken ct
    );
}

internal sealed record GraphMailboxSource(string Mailbox, string Folder)
{
    internal Guid TenantId { get; init; }
    internal Guid ClientId { get; init; }

    public override string ToString() => nameof(GraphMailboxSource);
}

internal sealed record GraphDeltaPage(
    IReadOnlyList<GraphMessage> Messages,
    string Cursor,
    bool IsDeltaLink
)
{
    public override string ToString() => nameof(GraphDeltaPage);
}

// Do not use hasAttachments to filter: messages with only inline attachments report false.
internal sealed record GraphMessage(string Id, bool Removed)
{
    public override string ToString() => nameof(GraphMessage);
}

internal enum GraphAttachmentKind
{
    File,
    Item,
    Reference,
    Unknown,
}

internal sealed record GraphAttachment(
    string Id,
    string Name,
    GraphAttachmentKind Kind,
    bool IsInline,
    long? Size
)
{
    public override string ToString() => nameof(GraphAttachment);
}

internal enum GraphFailure
{
    Throttled,
    Transient,
    AccessDenied,
    CursorExpired,
    NotFound,
    TooLarge,
    InvalidResponse,
    Configuration,
}

// Preserve cancellation. Translate other failures without retaining provider text, URLs or
// inner exceptions. The integration persists waits and decides when to retry or recover.
internal sealed class GraphMailboxException(
    GraphFailure failure,
    ProviderWait wait = default,
    int bytesRead = 0
) : Exception($"Mailbox read failed: {failure}.")
{
    internal GraphFailure Failure { get; } = failure;
    internal ProviderWait Wait { get; } = wait;

    // Charge streamed overflow, including the probe byte, against the message budget.
    internal int BytesRead { get; } = Math.Max(0, bytesRead);
}
