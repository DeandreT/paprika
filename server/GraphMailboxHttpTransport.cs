using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure.Core;

namespace paprika;

internal sealed class GraphMailboxHttpTransport(
    HttpClient client,
    TokenCredential credential,
    GraphMailboxSource source
) : IGraphMailboxTransport
{
    private const string Root = "https://graph.microsoft.com/v1.0/";
    private const string Users = Root + "users/";
    private const int PageLimit = 4 * 1024 * 1024;
    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowDuplicateProperties = false,
    };

    public async Task<GraphDeltaPage> ReadDeltaAsync(
        string? cursor,
        int pageSize,
        CancellationToken ct
    )
    {
        var resource =
            $"{Users}{Segment(source.Mailbox)}/mailFolders/{Segment(source.Folder)}/messages/delta";
        var url = cursor is null ? resource + "?$select=id" : Continuation(cursor, resource);
        using var page = await PageAsync(url, pageSize, cursor != null, ct);
        var root = page.RootElement;
        var messages = new List<GraphMessage>();
        foreach (var row in Rows(root))
        {
            ct.ThrowIfCancellationRequested();
            var id = RequiredString(row, "id");
            var removed = row.TryGetProperty("@removed", out var marker);
            if (removed && marker.ValueKind != JsonValueKind.Object)
                throw Invalid();
            messages.Add(new(id, removed));
        }
        var terminal = root.TryGetProperty("@odata.deltaLink", out _);
        if (terminal == root.TryGetProperty("@odata.nextLink", out _))
            throw Invalid();
        var link = RequiredString(root, terminal ? "@odata.deltaLink" : "@odata.nextLink");
        return new(messages, Continuation(link, resource), terminal);
    }

    private string Attachments(string messageId) =>
        $"{Users}{Segment(source.Mailbox)}/messages/{Segment(messageId)}/attachments";

    public async IAsyncEnumerable<GraphAttachment> ReadAttachmentsAsync(
        string messageId,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        var resource = Attachments(messageId);
        string? url = resource + "?$select=id,name,isInline,size";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (url != null)
        {
            ct.ThrowIfCancellationRequested();
            // Even a sequence of distinct empty pages must eventually fail closed.
            if (seen.Count >= 1024 || !seen.Add(url))
                throw Invalid();
            using var page = await PageAsync(url, null, false, ct);
            var root = page.RootElement;
            var rows = Rows(root);
            if (root.TryGetProperty("@odata.deltaLink", out _))
                throw Invalid();
            url = root.TryGetProperty("@odata.nextLink", out _)
                ? Continuation(RequiredString(root, "@odata.nextLink"), resource)
                : null;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var id = RequiredString(row, "id");
                var name = RequiredString(row, "name");
                if (
                    !row.TryGetProperty("isInline", out var inline)
                    || inline.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                )
                    throw Invalid();
                long? size = null;
                if (
                    row.TryGetProperty("size", out var length)
                    && length.ValueKind != JsonValueKind.Null
                )
                {
                    if (
                        length.ValueKind != JsonValueKind.Number
                        || !length.TryGetInt64(out var bytes)
                        || bytes < 0
                    )
                        throw Invalid();
                    size = bytes;
                }
                row.TryGetProperty("@odata.type", out var type);
                var kind = (type.ValueKind == JsonValueKind.String ? Text(type) : null) switch
                {
                    "#microsoft.graph.fileAttachment" => GraphAttachmentKind.File,
                    "#microsoft.graph.itemAttachment" => GraphAttachmentKind.Item,
                    "#microsoft.graph.referenceAttachment" => GraphAttachmentKind.Reference,
                    _ => GraphAttachmentKind.Unknown,
                };
                yield return new(id, name, kind, inline.GetBoolean(), size);
            }
        }
    }

    public Task<byte[]> ReadFileAsync(
        string messageId,
        string attachmentId,
        int maximumBytes,
        CancellationToken ct
    ) =>
        GetAsync(
            $"{Attachments(messageId)}/{Segment(attachmentId)}/$value",
            maximumBytes,
            null,
            false,
            ct
        );

    private static GraphMailboxException Invalid() => new(GraphFailure.InvalidResponse);

    private static string Segment(string value) =>
        string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Any(char.IsControl)
            ? throw Invalid()
            : Uri.EscapeDataString(value);

    // Validate both stored and newly received links. Compare decoded IDs ordinally, not
    // URI-normalized paths (dot traversal) or case-folded IDs. Leave the query untouched.
    private static string Continuation(string link, string resource)
    {
        var query = link.IndexOf('?');
        if (
            query <= 0
            || query == link.Length - 1
            || !link.StartsWith(Root, StringComparison.OrdinalIgnoreCase)
            || link.Contains('#')
            || !Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || !uri.IsWellFormedOriginalString()
            || uri.IdnHost != "graph.microsoft.com"
        )
            throw Invalid();
        // Graph can return collection('key') even when the GET used collection/key.
        // Split before decoding so encoded slashes within an ID stay within that ID.
        var segments = link[Root.Length..query].Split('/');
        var expected = resource[Root.Length..].Split('/');
        var index = 0;
        MatchKey(expected[0], Uri.UnescapeDataString(expected[1]));
        MatchKey(expected[2], Uri.UnescapeDataString(expected[3]));
        if (!segments.Skip(index).SequenceEqual(expected.Skip(4), StringComparer.OrdinalIgnoreCase))
            throw Invalid();
        return link;

        void MatchKey(string collection, string id)
        {
            if (index >= segments.Length)
                throw Invalid();
            var segment = Uri.UnescapeDataString(segments[index++]);
            if (segment.Equals(collection, StringComparison.OrdinalIgnoreCase))
            {
                if (index >= segments.Length || Uri.UnescapeDataString(segments[index++]) != id)
                    throw Invalid();
                return;
            }
            // Compare the entire OData literal, including doubled apostrophes, ordinally.
            if (
                !segment.StartsWith(collection, StringComparison.OrdinalIgnoreCase)
                || segment[collection.Length..] != "('" + id.Replace("'", "''") + "')"
            )
                throw Invalid();
        }
    }

    private static JsonElement.ArrayEnumerator Rows(JsonElement root)
    {
        if (
            root.ValueKind != JsonValueKind.Object
            || root.TryGetProperty("error", out _)
            || !root.TryGetProperty("value", out var rows)
            || rows.ValueKind != JsonValueKind.Array
        )
            throw Invalid();
        return rows.EnumerateArray();
    }

    private static string RequiredString(JsonElement row, string name)
    {
        if (
            row.ValueKind != JsonValueKind.Object
            || !row.TryGetProperty(name, out var field)
            || field.ValueKind != JsonValueKind.String
        )
            throw Invalid();
        var value = Text(field);
        return string.IsNullOrWhiteSpace(value) ? throw Invalid() : value;
    }

    private static string Text(JsonElement field)
    {
        try
        {
            return field.GetString()!;
        }
        catch (InvalidOperationException)
        {
            // JsonDocument defers validating escaped surrogate pairs until string access.
            throw Invalid();
        }
    }

    private async Task<JsonDocument> PageAsync(
        string url,
        int? pageSize,
        bool resuming,
        CancellationToken ct
    )
    {
        var bytes = await GetAsync(url, PageLimit, pageSize, resuming, ct);
        try
        {
            return JsonDocument.Parse(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            throw Invalid();
        }
    }

    private async Task<byte[]> GetAsync(
        string url,
        int limit,
        int? pageSize,
        bool resuming,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // ResponseHeadersRead ends HttpClient's own timeout before the body arrives.
        deadline.CancelAfter(client.Timeout);
        var token = deadline.Token;
        var acquiring = true;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
            if (pageSize != null)
                request.Headers.Add("Prefer", $"odata.maxpagesize={pageSize}");
            var access = await credential.GetTokenAsync(
                new TokenRequestContext(["https://graph.microsoft.com/.default"]),
                token
            );
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Token);
            acquiring = false;
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                token
            );
            if (response.StatusCode != HttpStatusCode.OK)
                throw await FailureAsync(response, resuming, token);
            if (response.Content.Headers.ContentRange != null)
                throw Invalid();
            return await ReadAsync(response.Content, limit, token);
        }
        catch (GraphMailboxException)
        {
            throw;
        }
        catch (Exception e)
        {
            ct.ThrowIfCancellationRequested();
            throw new GraphMailboxException(
                e
                    is OperationCanceledException
                        or TimeoutException
                        or HttpRequestException
                        or IOException
                    ? GraphFailure.Transient
                : acquiring ? GraphFailure.AccessDenied
                : GraphFailure.InvalidResponse
            );
        }
    }

    private static async Task<GraphMailboxException> FailureAsync(
        HttpResponseMessage response,
        bool resuming,
        CancellationToken ct
    )
    {
        var wait = ProviderRetry.ReadHint(
            response.Headers,
            ProviderRoute.Custom,
            DateTimeOffset.UtcNow
        );
        var status = response.StatusCode;
        if (resuming && status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
        {
            try
            {
                var bytes = await ReadAsync(response.Content, 16 * 1024, ct);
                using var error = JsonDocument.Parse(bytes, JsonOptions);
                if (
                    error.RootElement.ValueKind == JsonValueKind.Object
                    && error.RootElement.TryGetProperty("error", out var detail)
                    && string.Equals(
                        RequiredString(detail, "code"),
                        "syncStateNotFound",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    return new(GraphFailure.CursorExpired, wait);
            }
            catch (Exception e) when (e is GraphMailboxException or JsonException)
            {
                // An unrelated or malformed response is not evidence of a stale cursor.
            }
        }
        var failure = status switch
        {
            HttpStatusCode.TooManyRequests => GraphFailure.Throttled,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => GraphFailure.AccessDenied,
            HttpStatusCode.NotFound => GraphFailure.NotFound,
            HttpStatusCode.Gone when resuming => GraphFailure.CursorExpired,
            HttpStatusCode.RequestTimeout => GraphFailure.Transient,
            _ when (int)status >= 500 => GraphFailure.Transient,
            _ => GraphFailure.InvalidResponse,
        };
        return new(failure, wait);
    }

    private static async Task<byte[]> ReadAsync(
        HttpContent content,
        int limit,
        CancellationToken ct
    )
    {
        var declared = content.Headers.ContentLength;
        if (declared > limit || limit < 0)
            throw new GraphMailboxException(GraphFailure.TooLarge);
        using var stream = await content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = (int)Math.Min(buffer.Length, limit - bytes.Length + 1);
            var read = await stream.ReadAsync(buffer.AsMemory(0, count), ct);
            if (read == 0)
                break;
            if (bytes.Length + read > limit)
                throw new GraphMailboxException(
                    GraphFailure.TooLarge,
                    bytesRead: checked((int)bytes.Length + read)
                );
            bytes.Write(buffer, 0, read);
        }
        if (declared != null && bytes.Length != declared)
            throw Invalid();
        return bytes.ToArray();
    }
}
