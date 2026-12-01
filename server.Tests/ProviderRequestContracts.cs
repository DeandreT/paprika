using System.Net;
using System.Text.Json;
using Xunit;
using Xunit.Sdk;

namespace paprika.Tests;

// Independent wire expectations. The request is captured after the production builder runs.
internal static class ProviderRequestContracts
{
    internal const string Category = "ProviderContract";

    internal static void JsonPost(HttpRequestMessage request, string path)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https", request.RequestUri!.Scheme);
        Assert.Equal(path, request.RequestUri.AbsolutePath);
        Assert.Empty(request.RequestUri.Query);
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
    }

    internal static void Bearer(HttpRequestMessage request, string key)
    {
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(key, request.Headers.Authorization?.Parameter);
    }

    // OpenAI Create Decision REST v1: Choice requires at least two options; Predicate is
    // independently valid. https://developers.openai.com/api/reference/resources/decisions/methods/create
    internal static void OpenAiDecision(HttpRequestMessage request, JsonElement body)
    {
        JsonPost(request, "/v1/decisions");
        Bearer(request, "test-placeholder");
        Assert.Equal("gpt-6-luna", body.GetProperty("model").GetString());
        Assert.False(body.TryGetProperty("store", out _));
        var input = body.GetProperty("input");
        Assert.Equal("developer", input[0].GetProperty("role").GetString());
        Assert.Equal("user", input[1].GetProperty("role").GetString());
        var part = Assert.Single(input[1].GetProperty("content").EnumerateArray());
        Assert.Equal("input_json", part.GetProperty("type").GetString());
        var data = part.GetProperty("data");
        Assert.Equal(JsonValueKind.String, data.GetProperty("currentPage").ValueKind);
        Assert.Equal(JsonValueKind.String, data.GetProperty("previousPage").ValueKind);
        var questions = body.GetProperty("questions").EnumerateArray().ToArray();
        Assert.NotEmpty(questions);
        foreach (var question in questions)
        {
            Assert.False(string.IsNullOrWhiteSpace(question.GetProperty("name").GetString()));
            Assert.False(
                string.IsNullOrWhiteSpace(question.GetProperty("instructions").GetString())
            );
            var kind = question.GetProperty("type").GetString();
            Assert.Contains(kind, new[] { "choice", "predicate" });
            if (kind == "choice")
            {
                var choices = question.GetProperty("choices").EnumerateArray().ToArray();
                Assert.True(
                    choices.Length >= 2,
                    "OpenAI Decisions Choice needs at least two options."
                );
                Assert.Equal(
                    choices.Length,
                    choices
                        .Select(choice => choice.GetProperty("value").GetString())
                        .Distinct()
                        .Count()
                );
            }
            else
                Assert.False(question.TryGetProperty("choices", out _));
        }
    }
}

public sealed class ProviderRequestContractTests
{
    [Theory]
    [Trait("Category", ProviderRequestContracts.Category)]
    [InlineData(
        "/v1/decisions",
        "Bearer",
        """{"type":"choice","name":"documentType","instructions":"Choose","choices":[{"value":"unknown"}]}""",
        "at least two"
    )]
    [InlineData(
        "/v1/responses",
        "Bearer",
        """{"type":"predicate","name":"startsDocument","instructions":"Assess the boundary"}""",
        "/v1/decisions"
    )]
    [InlineData(
        "/v1/decisions",
        "Basic",
        """{"type":"predicate","name":"startsDocument","instructions":"Assess the boundary"}""",
        "Bearer"
    )]
    public async Task ContractCatchesInvalidRequestsEvenWhenTheFakeReturnsOk(
        string path,
        string scheme,
        string question,
        string error
    )
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://fixture.example" + path
        )
        {
            Content = new StringContent(
                $$$"""
                {
                  "model":"gpt-6-luna",
                  "input":[{"role":"developer","content":"Classify text"},{"role":"user","content":[{"type":"input_json","data":{"currentPage":"Example","previousPage":""}}]}],
                  "questions":[{{{question}}}]
                }
                """,
                System.Text.Encoding.UTF8,
                "application/json"
            ),
        };
        request.Headers.Authorization = new(scheme, "test-placeholder");
        using var transport = new HttpMessageInvoker(new PermissiveTransport());
        using var response = await transport.SendAsync(request, CancellationToken.None);
        Assert.True(response.IsSuccessStatusCode);
        using var body = JsonDocument.Parse(request.Content.ReadAsStream());
        var failure = Assert.ThrowsAny<XunitException>(() =>
            ProviderRequestContracts.OpenAiDecision(request, body.RootElement)
        );
        Assert.Contains(error, failure.Message);
    }

    private sealed class PermissiveTransport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        ) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
