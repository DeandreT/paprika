using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using SkiaSharp;

namespace paprika;

public interface IGoogleDocumentAiTokenSource
{
    Task<(string AccessToken, string? QuotaProject)> GetAsync(CancellationToken ct);
}

public sealed class GoogleDocumentAiAdcTokenSource : IGoogleDocumentAiTokenSource
{
    private const string Scope = "https://www.googleapis.com/auth/cloud-platform";
    private GoogleCredential? credential;

    public async Task<(string AccessToken, string? QuotaProject)> GetAsync(CancellationToken ct)
    {
        // Discover credentials only when an allowed, supported source is ready to send.
        var scoped = Volatile.Read(ref credential);
        if (scoped is null)
        {
            scoped = (await GoogleCredential.GetApplicationDefaultAsync(ct))
                .CreateScoped(Scope)
                .CreateWithEnvironmentQuotaProject();
            scoped = Interlocked.CompareExchange(ref credential, scoped, null) ?? scoped;
        }
        var token = await ((ITokenAccess)scoped).GetAccessTokenForRequestAsync(
            cancellationToken: ct
        );
        return (token, scoped.QuotaProject);
    }
}

public sealed class GoogleDocumentAiException(string message) : Exception(message);

public sealed record GoogleDocumentAiGroup(
    int FirstPage,
    int LastPage,
    string Type,
    double Confidence,
    string? ReviewReason = null
);

public sealed class GoogleDocumentAiClassifier(HttpClient http, IGoogleDocumentAiTokenSource tokens)
{
    private const int MaxPages = 15;
    private const int MaxSourceBytes = 40_000_000;
    private const int MaxResponseBytes = 1024 * 1024;
    private const double MinimumConfidence = 0.5;
    private const double MinimumLead = 0.10;
    private const string Unknown = "unknown";
    private const string SplitReview =
        "Google Document AI did not provide clear, complete boundaries. Review all pages of this source.";
    private const string LabelReview =
        "Google Document AI did not identify a clear type in the published taxonomy. Review the document type.";

    public async Task<IReadOnlyList<GoogleDocumentAiGroup>> ClassifyAsync(
        Store store,
        Packet packet,
        Source source,
        GoogleDocumentAiProfile profile,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        var workflow = packet.EffectiveWorkflow;
        if (
            packet.Mode != "live"
            || workflow.Mode != "live"
            || workflow.ProviderProfile != GoogleDocumentAiProfile.Id
            || workflow.Model != profile.Binding
            || !GoogleDocumentAiProfile
                .Configured(store.Configuration)
                .Any(p => p.Binding == profile.Binding)
        )
            throw new GoogleDocumentAiException(
                "The pinned Google Document AI processor is unavailable."
            );
        if (!packet.Sources.Contains(source) || source.PageCount < 1)
            throw new GoogleDocumentAiException("The Google Document AI source is unavailable.");

        string? mimeType = source.Extension switch
        {
            ".pdf" => "application/pdf",
            ".png" when !profile.IsSplitter => "image/png",
            ".jpg" or ".jpeg" when !profile.IsSplitter => "image/jpeg",
            _ => null,
        };
        if (mimeType is null)
            return Uncertain(
                source.PageCount,
                "The selected Google Document AI processor does not support this source format. Review the source."
            );
        if (source.PageCount > MaxPages)
            return Uncertain(
                source.PageCount,
                "This source exceeds the Google Document AI online page limit. Review the entire source."
            );

        byte[] content;
        try
        {
            var path = store.SourcePath(packet, source);
            await using var input = File.OpenRead(path);
            if (input.Length > MaxSourceBytes)
                return Uncertain(
                    source.PageCount,
                    "This source exceeds the Google Document AI online file size limit. Review the source."
                );

            if (mimeType != "application/pdf")
            {
                // The codec owns its stream. Keep the upload stream at byte zero.
                using var imageInput = File.OpenRead(path);
                using var image = SKCodec.Create(imageInput) ?? throw new InvalidDataException();
                if ((long)image.Info.Width * image.Info.Height > 40_000_000)
                    return Uncertain(
                        source.PageCount,
                        "This image exceeds the Google Document AI resolution limit. Review the source."
                    );
            }
            content = new byte[checked((int)input.Length)];
            await input.ReadExactlyAsync(content, ct);
            bool matchesFormat = mimeType switch
            {
                "application/pdf" => content.AsSpan().StartsWith("%PDF-"u8),
                "image/png" => content
                    .AsSpan()
                    .StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                _ => content.AsSpan().StartsWith(new byte[] { 255, 216, 255 }),
            };
            if (!matchesFormat)
                throw new InvalidDataException();
        }
        catch (Exception ex)
            when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new GoogleDocumentAiException(
                "Paprika could not read the normalized Google Document AI source."
            );
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        store.RequireProviderReady(packet.Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint)
        {
            Content = JsonContent.Create(
                new
                {
                    rawDocument = new { content, mimeType },
                    fieldMask = "entities,pages.pageNumber",
                    skipHumanReview = true,
                }
            ),
        };
        try
        {
            var (token, quotaProject) = await tokens.GetAsync(deadline.Token);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (quotaProject is not null)
                request.Headers.Add("x-goog-user-project", quotaProject);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TokenResponseException ex) when (ex.StatusCode is { } status)
        {
            throw HttpFailure(status);
        }
        catch (HttpRequestException ex)
        {
            throw HttpFailure(ex.StatusCode);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            throw new TimeoutException(
                "Google Document AI authentication timed out. Retry the packet."
            );
        }
        catch (Exception)
        {
            throw new GoogleDocumentAiException(
                "Google Document AI authentication failed. Check the API server's Application Default Credentials."
            );
        }
        byte[] buffer = new byte[MaxResponseBytes + 1];
        int length;
        try
        {
            using var response = await http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                deadline.Token
            );
            if (!response.IsSuccessStatusCode)
            {
                var failure = await ProviderRetry.ReadFailure(
                    response,
                    ProviderRoute.DocumentAi,
                    store.Clock.GetUtcNow(),
                    deadline.Token
                );
                if (failure.Wait.IsActive(store.Clock.GetUtcNow()))
                    store.SaveProviderWait(packet.Id, failure.Wait);
                ct.ThrowIfCancellationRequested();
                if (failure.Retryable)
                    throw failure;
                throw HttpFailure(failure.StatusCode);
            }
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            length = await body.ReadAtLeastAsync(
                buffer,
                buffer.Length,
                throwOnEndOfStream: false,
                deadline.Token
            );
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Google Document AI timed out. Retry the packet.");
        }
        catch (HttpRequestException ex) when (ex is not ProviderRequestException)
        {
            throw HttpFailure(ex.StatusCode);
        }
        catch (IOException)
        {
            throw HttpFailure();
        }
        try
        {
            if (length > MaxResponseBytes)
                throw new GoogleDocumentAiException(
                    "Google Document AI returned an oversized processing response."
                );
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            var document = Field(json.RootElement, "document");
            if (document.ValueKind != JsonValueKind.Object)
                throw new GoogleDocumentAiException(
                    "Google Document AI returned an invalid processing response."
                );
            return Parse(document, workflow, source.PageCount, profile.IsSplitter);
        }
        catch (JsonException)
        {
            throw new GoogleDocumentAiException(
                "Google Document AI returned an invalid processing response."
            );
        }
    }

    private static Exception HttpFailure(HttpStatusCode? status = null)
    {
        var message = status is { } code
            ? $"Google Document AI returned HTTP {(int)code}."
            : "Google Document AI could not return the processing result.";
        var transport = new HttpRequestException(message, null, status);
        return Messaging.SafeFailure(transport) is TransientWorkException
            ? transport
            : new GoogleDocumentAiException(
                $"{message} Check the configured processor version, source and service permissions."
            );
    }

    private static IReadOnlyList<GoogleDocumentAiGroup> Parse(
        JsonElement document,
        WorkflowSnapshot workflow,
        int pageCount,
        bool splitter
    )
    {
        var pages = Field(document, "pages");
        var entities = Field(document, "entities");
        if (
            pages.ValueKind != JsonValueKind.Array
            || pages.GetArrayLength() != pageCount
            || entities.ValueKind != JsonValueKind.Array
            || entities.GetArrayLength() == 0
        )
            return Uncertain(pageCount, splitter ? SplitReview : LabelReview);

        // PageRef.page indexes document.pages. Require the complete original sequence before using it.
        for (int i = 0; i < pageCount; i++)
            if (!TryIndex(Field(pages[i], "pageNumber"), out var page) || page != i + 1)
                return Uncertain(pageCount, splitter ? SplitReview : LabelReview);

        return splitter
            ? ParseSplits(entities, workflow, pageCount)
            : ParseClass(entities, workflow, pageCount);
    }

    private static IReadOnlyList<GoogleDocumentAiGroup> ParseClass(
        JsonElement entities,
        WorkflowSnapshot workflow,
        int pageCount
    )
    {
        var labels = new List<(string Label, double Score)>();
        foreach (var entity in entities.EnumerateArray())
        {
            if (
                !TryScore(entity, out var score)
                || Field(entity, "type") is not { ValueKind: JsonValueKind.String } label
                || string.IsNullOrWhiteSpace(label.GetString())
            )
                return Uncertain(pageCount, LabelReview);
            labels.Add((label.GetString()!, score));
        }
        var ordered = labels.OrderByDescending(candidate => candidate.Score).ToArray();
        var best = ordered[0];
        string type =
            best.Score >= MinimumConfidence
            && (ordered.Length == 1 || best.Score - ordered[1].Score >= MinimumLead)
                ? TaxonomyType(workflow, best.Label)
                : Unknown;
        if (pageCount == 1)
            return type == Unknown ? Uncertain(1, LabelReview) : [new(1, 1, type, best.Score)];

        const string boundaryReview =
            "The Custom Classifier does not identify page boundaries. Review the entire source.";
        var reason =
            type == Unknown
                ? boundaryReview
                : $"Google Document AI suggested '{type}' for the entire source. {boundaryReview}";
        return Uncertain(pageCount, reason);
    }

    private static IReadOnlyList<GoogleDocumentAiGroup> ParseSplits(
        JsonElement entities,
        WorkflowSnapshot workflow,
        int pageCount
    )
    {
        var groups = new List<GoogleDocumentAiGroup>();
        foreach (var entity in entities.EnumerateArray())
        {
            var refs = Field(Field(entity, "pageAnchor"), "pageRefs");
            if (
                !TryScore(entity, out var score)
                || score < MinimumConfidence
                || refs.ValueKind != JsonValueKind.Array
                || refs.GetArrayLength() is < 1 or > 2
                || !TryPageRef(refs[0], pageCount, out var first)
                || !TryPageRef(refs[refs.GetArrayLength() - 1], pageCount, out var last)
                || (refs.GetArrayLength() == 2 && first >= last)
            )
                return Uncertain(pageCount, SplitReview);

            var label = Field(entity, "type");
            string type =
                label.ValueKind == JsonValueKind.String
                    ? TaxonomyType(workflow, label.GetString()!)
                    : Unknown;
            groups.Add(
                new(
                    first,
                    last,
                    type,
                    type == Unknown ? 0 : score,
                    type == Unknown ? LabelReview : null
                )
            );
        }
        // Google describes ranges with inclusive endpoints; require a complete, disjoint partition.
        groups.Sort((a, b) => a.FirstPage.CompareTo(b.FirstPage));
        int next = 1;
        foreach (var group in groups)
        {
            if (group.FirstPage != next)
                return Uncertain(pageCount, SplitReview);
            next = group.LastPage + 1;
        }
        return next == pageCount + 1 ? groups : Uncertain(pageCount, SplitReview);
    }

    private static bool TryPageRef(JsonElement reference, int pageCount, out int page)
    {
        page = 0;
        if (reference.ValueKind != JsonValueKind.Object)
            return false;
        // Protobuf JSON omits the default int64 value, so {} refers to the first page.
        var field = Field(reference, "page");
        int index = 0;
        if (field.ValueKind != JsonValueKind.Undefined && !TryIndex(field, out index))
            return false;
        if (index < 0 || index >= pageCount)
            return false;
        page = index + 1;
        return true;
    }

    private static bool TryIndex(JsonElement value, out int index)
    {
        index = 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out index),
            JsonValueKind.String => int.TryParse(
                value.GetString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out index
            ),
            _ => false,
        };
    }

    private static bool TryScore(JsonElement entity, out double score)
    {
        score = 0;
        var field = Field(entity, "confidence");
        return entity.ValueKind == JsonValueKind.Object
            && (
                field.ValueKind == JsonValueKind.Undefined
                || field.ValueKind == JsonValueKind.Number
                    && field.TryGetDouble(out score)
                    && score is >= 0 and <= 1
            );
    }

    private static string TaxonomyType(WorkflowSnapshot workflow, string label)
    {
        var normalized = label.Replace('_', '-');
        var matches = workflow
            .Types.Where(type =>
                type.Id != Unknown
                && string.Equals(
                    type.Id.Replace('_', '-'),
                    normalized,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0].Id : Unknown;
    }

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
            ? field
            : default;

    private static IReadOnlyList<GoogleDocumentAiGroup> Uncertain(int count, string reason) =>
        [new(1, count, Unknown, 0, reason)];
}
