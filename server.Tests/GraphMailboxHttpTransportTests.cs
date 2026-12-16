using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Xunit;

namespace paprika.Tests;

[Trait("Category", ProviderRequestContracts.Category)]
public sealed class GraphMailboxHttpTransportTests : IDisposable
{
    private const string Root = "https://graph.microsoft.com/v1.0/";
    private const string User = Root + "users/Box%40example.test";
    private const string QuotedUser = Root + "users('Box@example.test')";
    private const string Delta = User + "/mailFolders/F%2B%2F%3D/messages/delta";
    private const string Next = Delta + "?%24skiptoken=A%2Bb%2F%3D&opaque=2+3";
    private const string End = Delta + "?$deltatoken=Round%2B2";
    private const string List = User + "/messages/M%2B%2F%3D/attachments";
    private const string Select = "?$select=id,name,isInline,size";
    private const string FileUrl = List + "/F%3F%23%2B%2F%3D/$value";
    private readonly FakeCredential credential = new();
    private readonly Wire wire = new();
    private readonly HttpClient client;
    private readonly GraphMailboxHttpTransport transport;

    public GraphMailboxHttpTransportTests()
    {
        client = new(wire);
        transport = new(client, credential, new("Box@example.test", "F+/="));
    }

    public void Dispose() => client.Dispose();

    // https://learn.microsoft.com/graph/api/message-delta?view=graph-rest-1.0
    // https://learn.microsoft.com/graph/outlook-immutable-id
    [Fact]
    public async Task DeltaReadsExactlyOnePageEvenWhenEmptyAndPreservesOpaqueLinksAndRepeatedIds()
    {
        wire.Json(Page("[]", "nextLink", Next));
        wire.Json(
            Page(
                """[{"id":"A","hasAttachments":false},{"id":"a"},{"id":"A","@removed":{"reason":"deleted"}}]""",
                "deltaLink",
                End
            )
        );
        wire.Json(Page("[]", "nextLink", Next));
        var first = await transport.ReadDeltaAsync(null, 7, default);
        Assert.Empty(first.Messages);
        Assert.False(first.IsDeltaLink);
        Assert.Equal(Next, first.Cursor);
        Assert.Single(wire.Requests);

        var last = await transport.ReadDeltaAsync(first.Cursor, 7, default);
        Assert.True(last.IsDeltaLink);
        Assert.Equal(End, last.Cursor);
        Assert.Equal(
            new GraphMessage[] { new("A", false), new("a", false), new("A", true) },
            last.Messages
        );
        await transport.ReadDeltaAsync(last.Cursor, 7, default);
        AssertWire(Delta + "?$select=id", Next, End);
        Assert.All(wire.Requests, r => Assert.Contains("odata.maxpagesize=7", r.Preferences));
    }

    // https://learn.microsoft.com/graph/delta-query-messages#sample-initial-response
    [Fact]
    public async Task FollowsQuotedFolderKeysVerbatimAcrossBothKindsOfDeltaLink()
    {
        const string path = "/mailfolders('AQMkADNkNAAAgEMAAAA')/messages/delta";
        const string next = User + path + "?$skiptoken=Ab%2B%2F%3D";
        const string end = QuotedUser + path + "?$deltatoken=Z%2B%2F%3D";
        var reader = new GraphMailboxHttpTransport(
            client,
            credential,
            new("Box@example.test", "AQMkADNkNAAAgEMAAAA")
        );
        wire.Json(Page("[]", "nextLink", next));
        wire.Json(Page("[]", "deltaLink", end));
        wire.Json(Page("[]", "deltaLink", end));
        var first = await reader.ReadDeltaAsync(null, 7, default);
        Assert.False(first.IsDeltaLink);
        Assert.Equal(next, first.Cursor);
        var last = await reader.ReadDeltaAsync(first.Cursor, 7, default);
        Assert.True(last.IsDeltaLink);
        Assert.Equal(end, last.Cursor);
        await reader.ReadDeltaAsync(last.Cursor, 7, default);
        AssertWire(User + "/mailFolders/AQMkADNkNAAAgEMAAAA/messages/delta?$select=id", next, end);
    }

    // https://learn.microsoft.com/graph/api/message-list-attachments?view=graph-rest-1.0
    // https://learn.microsoft.com/graph/api/attachment-get?view=graph-rest-1.0
    [Fact]
    public async Task ListsMetadataAcrossEmptyPagesAndOnlyFetchesRawBytesWhenRequested()
    {
        const string next = List + "?$skip=3&$select=id%2Cname%2CisInline%2Csize";
        const string final =
            QuotedUser + "/messages('M%2B%2F%3D')/attachments?$skiptoken=Case%2B%2F";
        wire.Json(
            Page(
                """
                [
                  {"id":"F?#+/=","name":"a.pdf","@odata.type":"#microsoft.graph.fileAttachment","isInline":true,"size":4},
                  {"id":"i","name":"i","@odata.type":"#microsoft.graph.itemAttachment","isInline":false,"size":0},
                  {"id":"r","name":"r","@odata.type":"#microsoft.graph.referenceAttachment","isInline":false,"size":null}
                ]
                """,
                "nextLink",
                next
            )
        );
        wire.Json(Page("[]", "nextLink", final));
        wire.Json(
            """
            {"value":[
              {"id":"u","name":"u","@odata.type":"#microsoft.graph.futureAttachment","isInline":false},
              {"id":"x","name":"x","isInline":false,"size":3000000000}
            ]}
            """
        );
        var items = await Attachments();
        Assert.Equal(
            new GraphAttachment("F?#+/=", "a.pdf", GraphAttachmentKind.File, true, 4),
            items[0]
        );
        Assert.Equal(GraphAttachmentKind.Item, items[1].Kind);
        Assert.Equal(GraphAttachmentKind.Reference, items[2].Kind);
        Assert.Null(items[2].Size);
        Assert.Equal(GraphAttachmentKind.Unknown, items[3].Kind);
        Assert.Equal(GraphAttachmentKind.Unknown, items[4].Kind);
        Assert.Equal(3000000000L, items[4].Size);
        AssertWire(List + Select, next, final);
        byte[] expected = [0, 255, 13, 10];
        wire.Content(new ByteArrayContent(expected));
        var actual = await transport.ReadFileAsync("M+/=", items[0].Id, 4, default);
        Assert.Equal(expected, actual);
        AssertWire(List + Select, next, final, FileUrl);
    }

    [Theory]
    [InlineData(
        "http://graph.microsoft.com/v1.0/users/Box%40example.test/mailFolders/F%2B%2F%3D/messages/delta?$skiptoken=X"
    )]
    [InlineData(
        "https://graph.microsoft.com.evil.test/v1.0/users/Box%40example.test/mailFolders/F%2B%2F%3D/messages/delta?$skiptoken=X"
    )]
    [InlineData("https://graph.microsoft.com@evil.test/v1.0/users/X?$skiptoken=X")]
    [InlineData("https://graph.microsoft.com:9000/v1.0/users/X?$skiptoken=X")]
    [InlineData("/v1.0/users/X?$skiptoken=X")]
    [InlineData(User + "/mailFolders/f%2B%2F%3D/messages/delta?$skiptoken=X")]
    [InlineData(Root + "me/mailfolders('F%2B%2F%3D')/messages/delta?$skiptoken=X")]
    [InlineData(
        Root + "users('box@example.test')/mailfolders/F%2B%2F%3D/messages/delta?$skiptoken=X"
    )]
    [InlineData(QuotedUser + "/mailfolders('f%2B%2F%3D')/messages/delta?$skiptoken=X")]
    [InlineData(QuotedUser + "/mailfolders('F%2B%2F%3D','X')/messages/delta?$skiptoken=X")]
    [InlineData(QuotedUser + "/mailfolders('F%2B%2F%3D')/messages?$skiptoken=X")]
    [InlineData(User + "/mailFolders/other/../F%2B%2F%3D/messages/delta?$skiptoken=X")]
    [InlineData(List + "?$skiptoken=X")]
    [InlineData(Next + "#fragment")]
    [InlineData(Next + "%ZZ")]
    [InlineData(Delta)]
    [InlineData(Delta + "?")]
    [InlineData("")]
    public async Task RejectsInvalidCheckpointsBeforeRequestingAnyToken(string cursor)
    {
        await Failure(GraphFailure.InvalidResponse, () =>
            transport.ReadDeltaAsync(cursor, 7, default)
        );
        Assert.Empty(credential.Scopes);
        Assert.Empty(wire.Requests);
    }

    [Fact]
    public async Task NeverReturnsAnUntrustedCheckpointOrFollowsAnotherMessagesLink()
    {
        wire.Json(Page("[]", "deltaLink", End.Replace("Box", "box")));
        await Failure(GraphFailure.InvalidResponse, () =>
            transport.ReadDeltaAsync(null, 7, default)
        );
        wire.Json(Page("[]", "nextLink", List.Replace("/M", "/m") + "?$skip=2"));
        await Failure(GraphFailure.InvalidResponse, Attachments);
        wire.Json(
            Page("[]", "nextLink", QuotedUser + "/messages('m%2B%2F%3D')/attachments?$skip=2")
        );
        await Failure(GraphFailure.InvalidResponse, Attachments);
        AssertWire(Delta + "?$select=id", List + Select, List + Select);
    }

    [Fact]
    public async Task DetectsRepeatedAttachmentLinksInsteadOfLooping()
    {
        var repeated = Page("[]", "nextLink", List + "?$skip=2");
        wire.Json(repeated);
        wire.Json(repeated);
        await Failure(GraphFailure.InvalidResponse, Attachments);
        AssertWire(List + Select, List + "?$skip=2");
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"value\":[]}")]
    [InlineData("{\"value\":null,\"@odata.nextLink\":\"" + Next + "\"}")]
    [InlineData(
        "{\"value\":[],\"@odata.nextLink\":\"" + Next + "\",\"@odata.deltaLink\":\"" + End + "\"}"
    )]
    [InlineData("{\"value\":[],\"value\":[],\"@odata.nextLink\":\"" + Next + "\"}")]
    [InlineData("{\"value\":[{}],\"@odata.nextLink\":\"" + Next + "\"}")]
    [InlineData(
        "{\"value\":[{\"id\":\"X\",\"@removed\":false}],\"@odata.nextLink\":\"" + Next + "\"}"
    )]
    public async Task IncompleteOrAmbiguousDeltaNeverYieldsACheckpoint(string json)
    {
        wire.Json(json);
        await Failure(GraphFailure.InvalidResponse, () =>
            transport.ReadDeltaAsync(null, 7, default)
        );
    }

    [Theory]
    [InlineData("""{"value":[{"id":"1","name":"a"}]}""")]
    [InlineData("""{"value":[{"id":"1","name":"a","isInline":false,"size":-1}]}""")]
    [InlineData("""{"value":[],"@odata.nextLink":null}""")]
    [InlineData("""{"value":[],"error":{"code":"private"}}""")]
    public async Task RejectsIncompleteAttachmentMetadata(string json)
    {
        wire.Json(json);
        await Failure(GraphFailure.InvalidResponse, Attachments);
    }

    [Theory]
    [InlineData(5, 5, 0, nameof(GraphFailure.TooLarge))]
    [InlineData(100, null, 5, nameof(GraphFailure.TooLarge))]
    [InlineData(100, 1, 5, nameof(GraphFailure.TooLarge))]
    [InlineData(2, 4, 2, nameof(GraphFailure.InvalidResponse))]
    [InlineData(4, 2, 4, nameof(GraphFailure.InvalidResponse))]
    public async Task BoundsTheStreamAndRejectsIncompleteOrLyingLengths(
        int length,
        int? declared,
        int consumed,
        string expected
    )
    {
        using var stream = new Body(new byte[length]);
        var content = new StreamContent(stream);
        content.Headers.ContentLength = declared;
        wire.Content(content);
        var error = await Failure(Enum.Parse<GraphFailure>(expected), FileRead);
        Assert.Equal(consumed, stream.Consumed);
        Assert.Equal(error.Failure == GraphFailure.TooLarge ? consumed : 0, error.BytesRead);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task StreamedOverflowCountsAllChunksAndOnlyOneProbeByte(int? declared)
    {
        const int limit = 128 * 1024;
        using var stream = new Body(new byte[limit * 2]);
        var content = new StreamContent(stream);
        content.Headers.ContentLength = declared;
        wire.Content(content);
        var error = await Failure(GraphFailure.TooLarge, () =>
            transport.ReadFileAsync("M+/=", "F?#+/=", limit, default)
        );
        Assert.Equal(limit + 1, stream.Consumed);
        Assert.Equal(stream.Consumed, error.BytesRead);
        AssertWire(FileUrl);
    }

    [Fact]
    public async Task ExactCapWithoutLengthIsValidAndOversizedMetadataIsBounded()
    {
        using var stream = new Body([1, 2, 3, 4]);
        wire.Content(new StreamContent(stream));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await FileRead());
        using var page = new Body(new byte[4 * 1024 * 1024 + 50]);
        wire.Content(new StreamContent(page));
        await Failure(GraphFailure.TooLarge, Attachments);
        Assert.Equal(4 * 1024 * 1024 + 1, page.Consumed);
    }

    [Theory]
    [InlineData(401, nameof(GraphFailure.AccessDenied))]
    [InlineData(403, nameof(GraphFailure.AccessDenied))]
    [InlineData(404, nameof(GraphFailure.NotFound))]
    [InlineData(408, nameof(GraphFailure.Transient))]
    [InlineData(410, nameof(GraphFailure.InvalidResponse))]
    [InlineData(500, nameof(GraphFailure.Transient))]
    [InlineData(503, nameof(GraphFailure.Transient))]
    [InlineData(206, nameof(GraphFailure.InvalidResponse))]
    [InlineData(204, nameof(GraphFailure.InvalidResponse))]
    [InlineData(302, nameof(GraphFailure.InvalidResponse))]
    public async Task RejectsRedirectsPartialResponsesAndHttpErrorsWithoutRetry(
        int status,
        string expected
    )
    {
        wire.Replies.Enqueue(() =>
            new((HttpStatusCode)status)
            {
                Headers = { Location = new Uri("https://elsewhere.example.test/private") },
                Content = new StringContent("private"),
            }
        );
        await Failure(Enum.Parse<GraphFailure>(expected), FileRead);
        AssertWire(FileUrl);
    }

    [Theory]
    [InlineData(410, "", nameof(GraphFailure.CursorExpired))]
    [InlineData(
        400,
        """{"error":{"code":"SyncStateNotFound"}}""",
        nameof(GraphFailure.CursorExpired)
    )]
    [InlineData(
        404,
        """{"error":{"code":"syncStateNotFound"}}""",
        nameof(GraphFailure.CursorExpired)
    )]
    [InlineData(404, "syncStateNotFound", nameof(GraphFailure.NotFound))]
    [InlineData(
        400,
        """{"error":{"message":"syncStateNotFound"}}""",
        nameof(GraphFailure.InvalidResponse)
    )]
    [InlineData(
        403,
        """{"error":{"code":"syncStateNotFound"}}""",
        nameof(GraphFailure.AccessDenied)
    )]
    public async Task OnlyAnExpiredDeltaCursorTriggersRecovery(
        int status,
        string json,
        string expected
    )
    {
        wire.Json(json, status);
        await Failure(Enum.Parse<GraphFailure>(expected), () =>
            transport.ReadDeltaAsync(Next, 7, default)
        );
        AssertWire(Next);
    }

    [Theory]
    [InlineData(429, "120", false)]
    [InlineData(503, "120", false)]
    [InlineData(429, "9999999999999999999999", true)]
    public async Task CarriesProviderMinimumWaitWithoutSleeping(
        int status,
        string header,
        bool recovery
    )
    {
        wire.Replies.Enqueue(() =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.TryAddWithoutValidation("Retry-After", header);
            return response;
        });
        var before = DateTimeOffset.UtcNow;
        var error = await Failure(
            status == 429 ? GraphFailure.Throttled : GraphFailure.Transient,
            FileRead
        );
        Assert.Equal(recovery, error.Wait.RecoveryRequired);
        if (!recovery)
            Assert.True(error.Wait.NotBefore >= before.AddSeconds(120));
        AssertWire(FileUrl);
    }

    [Fact]
    public async Task PreservesAnAbsoluteRetryDeadlineEvenIfTheErrorBodyIsNotJson()
    {
        var due = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        wire.Replies.Enqueue(() =>
            new(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new(due) },
                Content = new StringContent("private"),
            }
        );
        var error = await Failure(GraphFailure.Throttled, FileRead);
        Assert.Equal(due, error.Wait.NotBefore);
    }

    [Fact]
    public async Task RejectsPartialContentEvenWithOkStatusAndInvalidUnicodeInIds()
    {
        var content = new ByteArrayContent([1, 2]);
        content.Headers.ContentRange = new(0, 1, 4);
        wire.Content(content);
        await Failure(GraphFailure.InvalidResponse, FileRead);
        wire.Json(Page("""[{"id":"\uD800"}]""", "nextLink", Next));
        await Failure(GraphFailure.InvalidResponse, () =>
            transport.ReadDeltaAsync(null, 7, default)
        );
    }

    [Fact]
    public async Task SanitizesCredentialHttpAndTimeoutFailures()
    {
        credential.Fail = true;
        await Failure(GraphFailure.AccessDenied, FileRead);
        Assert.Empty(wire.Requests);
        credential.Fail = false;
        wire.Replies.Enqueue(() => throw new HttpRequestException("private " + Next));
        wire.Replies.Enqueue(() => throw new TaskCanceledException("private"));
        await Failure(GraphFailure.Transient, FileRead);
        await Failure(GraphFailure.Transient, FileRead);
    }

    [Fact]
    public async Task CallerCancellationBeforeAuthAndDuringBodyReadIsPreserved()
    {
        using var stop = new CancellationTokenSource();
        using var stream = new Body([1, 2], stop);
        wire.Content(new StreamContent(stream));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.ReadFileAsync("M+/=", "F?#+/=", 4, stop.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.ReadDeltaAsync(null, 7, stop.Token)
        );
        AssertWire(FileUrl);
    }

    private Task<byte[]> FileRead() => transport.ReadFileAsync("M+/=", "F?#+/=", 4, default);

    private async Task<List<GraphAttachment>> Attachments()
    {
        var items = new List<GraphAttachment>();
        await foreach (var item in transport.ReadAttachmentsAsync("M+/=", default))
            items.Add(item);
        return items;
    }

    private static string Page(string rows, string kind, string url) =>
        $$"""{"value":{{rows}},"@odata.{{kind}}":{{JsonSerializer.Serialize(url)}}}""";

    private static async Task<GraphMailboxException> Failure(GraphFailure expected, Func<Task> read)
    {
        var error = await Assert.ThrowsAsync<GraphMailboxException>(read);
        Assert.Equal(expected, error.Failure);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private", error.ToString());
        Assert.DoesNotContain("graph.microsoft.com", error.ToString());
        return error;
    }

    private void AssertWire(params string[] urls)
    {
        Assert.Equal(urls, wire.Requests.Select(r => r.Url));
        Assert.Equal(urls.Length, credential.Scopes.Count);
        Assert.All(credential.Scopes, scopes =>
            Assert.Equal("https://graph.microsoft.com/.default", Assert.Single(scopes))
        );
        Assert.All(wire.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.False(request.HasBody);
            Assert.Equal("Bearer private-token", request.Authorization);
            Assert.Contains("IdType=\"ImmutableId\"", request.Preferences);
        });
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    private sealed record Request(
        HttpMethod Method,
        string Url,
        bool HasBody,
        string? Authorization,
        string[] Preferences
    );

    private sealed class Wire : HttpMessageHandler
    {
        public List<Request> Requests { get; } = [];
        public Queue<Func<HttpResponseMessage>> Replies { get; } = new();

        public void Json(string body, int status = 200) =>
            Replies.Enqueue(() =>
                new((HttpStatusCode)status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }
            );

        public void Content(HttpContent body) =>
            Replies.Enqueue(() => new(HttpStatusCode.OK) { Content = body });

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(
                new(
                    request.Method,
                    request.RequestUri!.AbsoluteUri,
                    request.Content != null,
                    request.Headers.Authorization?.ToString(),
                    request.Headers.GetValues("Prefer").ToArray()
                )
            );
            return Task.FromResult(Replies.Dequeue()());
        }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public List<string[]> Scopes { get; } = [];
        public bool Fail { get; set; }

        public override AccessToken GetToken(TokenRequestContext context, CancellationToken ct) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext context,
            CancellationToken ct
        )
        {
            Scopes.Add(context.Scopes);
            if (Fail)
                throw new InvalidOperationException("private credential details");
            return ValueTask.FromResult(new AccessToken("private-token", DateTimeOffset.MaxValue));
        }
    }

    private sealed class Body(byte[] bytes, CancellationTokenSource? stop = null)
        : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public int Consumed { get; private set; }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken ct = default
        )
        {
            stop?.Cancel();
            ct.ThrowIfCancellationRequested();
            var read = Read(buffer.Span);
            Consumed += read;
            return ValueTask.FromResult(read);
        }
    }
}
