using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace paprika;

internal enum ProviderRoute
{
    OpenAi,
    Claude,
    TypeSafe,
    AzureSubmit,
    AzurePoll,
    Gemini,
    DocumentAi,
    Custom,
}

internal sealed class ProviderRequestException(
    HttpStatusCode status,
    bool retryable,
    ProviderWait wait,
    bool quota
)
    : HttpRequestException(
        quota ? ProviderRetry.QuotaMessage
            : retryable ? "Provider is temporarily unavailable."
            : status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "Provider rejected credentials or access. Check the configured key and permissions before retrying."
            : "Provider request failed. Check configuration and quota, then retry.",
        null,
        status
    )
{
    internal bool Retryable { get; } = retryable;
    internal ProviderWait Wait { get; } = wait;
    internal DateTimeOffset? NotBefore => Wait.NotBefore;
    internal bool Quota { get; } = quota;
}

internal sealed class ProviderDeferredException(ProviderWait wait)
    : Exception(ProviderRetry.WaitMessage(wait))
{
    internal ProviderWait Wait { get; } = wait;
    internal DateTimeOffset? NotBefore => Wait.NotBefore;
}

internal readonly record struct ProviderWait(
    DateTimeOffset? NotBefore = null,
    bool RecoveryRequired = false
)
{
    internal ProviderWait Merge(ProviderWait other) =>
        new(
            NotBefore is null || other.NotBefore > NotBefore ? other.NotBefore : NotBefore,
            RecoveryRequired || other.RecoveryRequired
        );

    internal bool IsActive(DateTimeOffset now) => RecoveryRequired || NotBefore > now;
}

internal static class ProviderRetry
{
    internal const string QuotaMessage =
        "The provider's billing, credit or spend limit was reached. Correct it before retrying.";
    private const int ErrorLimit = 8 * 1024;
    internal static readonly TimeSpan PollFloor = TimeSpan.FromSeconds(2);

    internal static string WaitMessage(ProviderWait wait) =>
        wait.RecoveryRequired
            ? "The provider returned a delay outside the supported time range. After correcting it, acknowledge the delay in administrator dead-letter replay."
            : $"The provider requested a wait. Retry is available at {wait.NotBefore:yyyy-MM-dd HH:mm:ss.fffffff} UTC.";

    internal static async Task<ProviderRequestException> ReadFailure(
        HttpResponseMessage response,
        ProviderRoute route,
        DateTimeOffset now,
        CancellationToken ct
    )
    {
        var status = response.StatusCode;
        var retryable =
            status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
            || (int)status >= 500;
        if (
            route == ProviderRoute.Claude
            && Header(response.Headers, "x-should-retry") is { } directive
        )
        {
            if (directive == "false")
                retryable = false;
            else if (directive == "true")
                retryable = true;
        }
        bool quota =
            route == ProviderRoute.Gemini && status == HttpStatusCode.PaymentRequired
            || status == HttpStatusCode.TooManyRequests
                && route is ProviderRoute.OpenAi or ProviderRoute.Claude
                && await IsPermanentQuota(response.Content, route, ct);
        var wait = retryable && !quota ? ReadHint(response.Headers, route, now) : default;
        if (retryable && route == ProviderRoute.AzurePoll)
            wait = wait.Merge(new(now + PollFloor));
        return new(status, retryable && !quota, wait, quota);
    }

    private static async Task<bool> IsPermanentQuota(
        HttpContent content,
        ProviderRoute route,
        CancellationToken ct
    )
    {
        if (content.Headers.ContentLength > ErrorLimit)
            return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var stream = await content.ReadAsStreamAsync(budget.Token);
            var buffer = new byte[ErrorLimit + 1];
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, budget.Token);
            if (count > ErrorLimit)
                return false;
            using var json = JsonDocument.Parse(
                buffer.AsMemory(0, count),
                new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false }
            );
            var error = Field(json.RootElement, "error");
            if (route == ProviderRoute.Claude)
                return StringField(Field(error, "details"), "error_code")
                    == "enforced_spend_limit_reached";
            return StringField(error, "type") == "insufficient_quota"
                || StringField(error, "code")
                    is "insufficient_quota"
                        or "credit_balance_exhausted"
                        or "organization_spend_limit_exceeded"
                        or "project_spend_limit_exceeded"
                        or "organization_usage_limit_exceeded";
        }
        catch (Exception ex)
            when (ex
                    is JsonException
                        or InvalidOperationException
                        or IOException
                        or HttpRequestException
                        or OperationCanceledException
            )
        {
            return false;
        }
    }

    private static JsonElement Field(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value)
            ? value
            : default;

    private static string? StringField(JsonElement json, string name) =>
        Field(json, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static string? Header(HttpResponseHeaders headers, string name) =>
        headers.NonValidated.TryGetValues(name, out var values) && values.Count == 1
            ? values.First().Trim()
            : null;

    internal static ProviderWait ReadHint(
        HttpResponseHeaders headers,
        ProviderRoute route,
        DateTimeOffset now
    )
    {
        var standard = Header(headers, "Retry-After");
        var wait = NumericDeadline(standard, now, TimeSpan.TicksPerSecond);
        if (
            !wait.IsActive(now)
            && RetryConditionHeaderValue.TryParse(standard, out var typed)
            && typed.Date is { } date
            && date > now
        )
            wait = new(date.ToUniversalTime());
        if (route == ProviderRoute.TypeSafe)
            wait = wait.Merge(
                NumericDeadline(
                    Header(headers, "retry-after-ms"),
                    now,
                    TimeSpan.TicksPerMillisecond
                )
            );
        return wait;
    }

    private static ProviderWait NumericDeadline(
        string? value,
        DateTimeOffset now,
        long ticksPerUnit
    )
    {
        if (string.IsNullOrEmpty(value) || !value.All(char.IsAsciiDigit))
            return default;
        return
            long.TryParse(
                value.TrimStart('0').PadLeft(1, '0'),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var amount
            )
            && amount <= (DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks) / ticksPerUnit
            ? amount > 0
                ? new(now.AddTicks(amount * ticksPerUnit))
                : default
            : new(RecoveryRequired: true);
    }

    internal static ProviderWait ReadWait(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string packetId
    )
    {
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText =
            "SELECT not_before_utc_ticks,recovery_required FROM provider_waits WHERE packet_id=$id";
        query.Parameters.AddWithValue("$id", packetId);
        using var row = query.ExecuteReader();
        if (!row.Read())
            return default;
        long ticks = row.GetInt64(0);
        return new(ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null, row.GetBoolean(1));
    }
}
