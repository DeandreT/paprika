using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace paprika.Tests;

public sealed class OpenApiTests
{
    [Fact]
    public async Task SpecificationCoversRoutesPublicContractsAndFileTransfers()
    {
        var data = Path.Combine(
            Path.GetTempPath(),
            "paprika-openapi-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            await using var factory = new ApiFactory(data);
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/openapi/v1.json");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            Assert.StartsWith("3.0.", root.GetProperty("openapi").GetString());
            var paths = root.GetProperty("paths");
            var routeSource = factory.Services.GetRequiredService<EndpointDataSource>();
            var routes = routeSource
                .Endpoints.OfType<RouteEndpoint>()
                .Where(e =>
                    e.RoutePattern.RawText?.StartsWith("/api/") == true
                    && e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IExcludeFromDescriptionMetadata>()?.ExcludeFromDescription
                        != true
                )
                .ToList();
            Assert.True(
                routes.Count >= 94,
                "The original and platform API operations must be present."
            );
            Assert.Equal(
                routes
                    .Select(r =>
                        r.RoutePattern.RawText!.Replace(":int", "")
                            .Replace(":long", "")
                            .TrimEnd('/')
                    )
                    .Distinct()
                    .Order(),
                paths.EnumerateObject().Select(p => p.Name.TrimEnd('/')).Order()
            );
            var names = new HashSet<string>();
            foreach (var route in routes)
            {
                foreach (
                    var method in route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                )
                {
                    var path = paths
                        .EnumerateObject()
                        .Single(p =>
                            p.Name.TrimEnd('/')
                            == route
                                .RoutePattern.RawText!.Replace(":int", "")
                                .Replace(":long", "")
                                .TrimEnd('/')
                        );
                    var operation = path.Value.GetProperty(method.ToLowerInvariant());
                    Assert.True(names.Add(operation.GetProperty("operationId").GetString()!));
                    Assert.True(operation.GetProperty("responses").TryGetProperty("403", out _));
                    Assert.True(operation.GetProperty("responses").TryGetProperty("500", out _));
                    if (method is "POST" or "PUT")
                    {
                        var marker = operation
                            .GetProperty("parameters")
                            .EnumerateArray()
                            .Single(p => p.GetProperty("name").GetString() == "X-paprika");
                        Assert.True(marker.GetProperty("required").GetBoolean());
                        Assert.Equal(
                            "1",
                            marker.GetProperty("schema").GetProperty("enum")[0].GetString()
                        );
                    }
                }
            }
            var schemas = root.GetProperty("components").GetProperty("schemas");
            var catalogEdit = schemas.GetProperty("EditCatalogRequest").GetProperty("properties");
            Assert.Equal(
                "boolean",
                catalogEdit.GetProperty("rebindPageReader").GetProperty("type").GetString()
            );
            Assert.False(
                schemas
                    .GetProperty("CatalogEntry")
                    .GetProperty("properties")
                    .TryGetProperty("rebindPageReader", out _)
            );
            Assert.True(
                schemas
                    .GetProperty("ClassifierProviderInfo")
                    .GetProperty("properties")
                    .TryGetProperty("modelLabels", out _)
            );
            foreach (var providerName in new[] { "ClassifierProviderInfo", "PageReaderInfo" })
            {
                var provider = schemas.GetProperty(providerName);
                var models = provider.GetProperty("properties").GetProperty("models");
                Assert.Equal("array", models.GetProperty("type").GetString());
                Assert.Equal("string", models.GetProperty("items").GetProperty("type").GetString());
                Assert.DoesNotContain(provider.GetProperty("required").EnumerateArray(), key =>
                    key.GetString() == "models"
                );
            }
            var workflowConfig = schemas.GetProperty("WorkflowConfig");
            Assert.DoesNotContain(workflowConfig.GetProperty("required").EnumerateArray(), key =>
                key.GetString() == "model"
            );
            Assert.True(
                workflowConfig
                    .GetProperty("properties")
                    .GetProperty("model")
                    .GetProperty("nullable")
                    .GetBoolean()
            );
            Assert.True(
                schemas
                    .GetProperty("CatalogEntry")
                    .GetProperty("properties")
                    .TryGetProperty("pageReaderBindingUnavailable", out _)
            );
            var packetSchema = schemas.GetProperty("PacketResponse");
            var packet = packetSchema.GetProperty("properties");
            Assert.True(packet.TryGetProperty("pages", out _));
            var digest = packet.GetProperty("workflowSha256");
            Assert.Contains(packetSchema.GetProperty("required").EnumerateArray(), key =>
                key.GetString() == "workflowSha256"
            );
            Assert.True(digest.GetProperty("readOnly").GetBoolean());
            Assert.Equal("string", digest.GetProperty("type").GetString());
            Assert.Equal("^[0-9a-f]{64}$", digest.GetProperty("pattern").GetString());
            Assert.False(packet.TryGetProperty("sources", out _));
            Assert.True(packet.TryGetProperty("reviewSources", out _));
            Assert.True(packet.TryGetProperty("attachments", out _));
            Assert.DoesNotContain("ocrJson", schemas.GetRawText());
            Assert.DoesNotContain("operationUrl", schemas.GetRawText());
            var upload = paths
                .GetProperty("/api/packets")
                .GetProperty("post")
                .GetProperty("requestBody")
                .GetProperty("content")
                .GetProperty("multipart/form-data")
                .GetProperty("schema");
            Assert.Equal("files", upload.GetProperty("required")[0].GetString());
            Assert.Equal(
                "binary",
                upload
                    .GetProperty("properties")
                    .GetProperty("files")
                    .GetProperty("items")
                    .GetProperty("format")
                    .GetString()
            );
            const string processor = "/api/processor/v1/submissions";
            var submit = paths.GetProperty(processor).GetProperty("post");
            Assert.Contains("Disabled by default", submit.GetProperty("description").GetString());
            Assert.True(submit.GetProperty("responses").TryGetProperty("401", out _));
            var occurrenceHeader = submit
                .GetProperty("parameters")
                .EnumerateArray()
                .Single(p => p.GetProperty("name").GetString() == "Idempotency-Key");
            Assert.True(occurrenceHeader.GetProperty("required").GetBoolean());
            var parts = submit
                .GetProperty("requestBody")
                .GetProperty("content")
                .GetProperty("multipart/form-data")
                .GetProperty("schema");
            Assert.Contains(parts.GetProperty("required").EnumerateArray(), p =>
                p.GetString() == "workflowVersion"
            );
            Assert.False(parts.GetProperty("properties").TryGetProperty("testRun", out _));
            var pdf = paths
                .GetProperty(
                    processor + "/{packetId}/results/{revision}/{resultId}/documents/{ordinal}"
                )
                .GetProperty("get")
                .GetProperty("responses")
                .GetProperty("200")
                .GetProperty("content");
            Assert.Equal(
                "binary",
                pdf.GetProperty("application/pdf")
                    .GetProperty("schema")
                    .GetProperty("format")
                    .GetString()
            );
            var review = paths.GetProperty("/api/packets/{id}/review").GetProperty("put");
            Assert.Contains("ReviewRequest", review.GetProperty("requestBody").GetRawText());
            Assert.True(review.GetProperty("responses").TryGetProperty("409", out _));
            var export = paths.GetProperty("/api/packets/{id}/export").GetProperty("get");
            Assert.Equal(
                "binary",
                export
                    .GetProperty("responses")
                    .GetProperty("200")
                    .GetProperty("content")
                    .GetProperty("application/zip")
                    .GetProperty("schema")
                    .GetProperty("format")
                    .GetString()
            );

            var history = paths.GetProperty("/api/packets/{id}/history").GetProperty("get");
            Assert.Contains(
                "HistoryResponse",
                history.GetProperty("responses").GetProperty("200").GetRawText()
            );
            var download = paths
                .GetProperty("/api/packets/{id}/documents/{documentId}/download")
                .GetProperty("get");
            Assert.True(download.GetProperty("responses").TryGetProperty("404", out _));
            Assert.True(download.GetProperty("responses").TryGetProperty("409", out _));
            Assert.Equal(
                "binary",
                download
                    .GetProperty("responses")
                    .GetProperty("200")
                    .GetProperty("content")
                    .GetProperty("application/pdf")
                    .GetProperty("schema")
                    .GetProperty("format")
                    .GetString()
            );
            // Runtime JSON must still match the named response shape after replacing anonymous DTOs.
            using var demoRequest = new HttpRequestMessage(HttpMethod.Post, "/api/packets/demo");
            demoRequest.Headers.Add("X-paprika", "1");
            using var demoResponse = await client.SendAsync(demoRequest);
            demoResponse.EnsureSuccessStatusCode();
            using var demo = JsonDocument.Parse(await demoResponse.Content.ReadAsStringAsync());
            Assert.True(packet.TryGetProperty("clarification", out _));
            Assert.DoesNotContain(packetSchema.GetProperty("required").EnumerateArray(), key =>
                key.GetString() == "clarification"
            );
            Assert.False(demo.RootElement.TryGetProperty("clarification", out _));
            var properties = packet.EnumerateObject().Select(p => p.Name).Order();
            Assert.Equal(
                properties.Where(name => name != "clarification"),
                demo.RootElement.EnumerateObject().Select(p => p.Name).Order()
            );

            var held = new Packet
            {
                Status = "review",
                Workflow = WorkflowRegistry.Legacy() with
                {
                    Capabilities = new(Clarifications: true),
                },
                Clarification = new(new(1, "Check page order.", "reviewer", DateTimeOffset.UtcNow)),
            };
            factory.Services.GetRequiredService<Store>().Save(held);
            using var current = JsonDocument.Parse(
                await client.GetStringAsync($"/api/packets/{held.Id}")
            );
            Assert.Equal(
                properties,
                current.RootElement.EnumerateObject().Select(p => p.Name).Order()
            );
            var hold = current.RootElement.GetProperty("clarification").GetProperty("hold");
            Assert.Equal(held.Clarification.Hold.Reason, hold.GetProperty("reason").GetString());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(data))
                Directory.Delete(data, true);
        }
    }

    private sealed class ApiFactory(string data) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = data,
                            ["paprika:Mode"] = "Demo",
                        }
                    )
            );
    }
}
