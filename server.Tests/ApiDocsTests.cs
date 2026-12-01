using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace paprika.Tests;

public sealed class ApiDocsTests
{
    private const string Index = "/api/docs/index.html";
    private const string Script = "/api/docs/swagger-ui-bundle.js";

    [Fact]
    public async Task LocalViewerRedirectsAndServesAssetsUnderTheApplicationBase()
    {
        await using var factory = new DocsFactory();
        factory.Server.BaseAddress = new Uri("http://localhost/paprika/");
        using var client = factory.Server.CreateClient();

        foreach (var entry in new[] { "docs", "docs/", "api/docs", "api/docs/" })
        {
            var url = new Uri(client.BaseAddress!, entry);
            var redirects = entry.StartsWith("api/") ? 1 : 2;
            for (var i = 0; i < redirects; i++)
            {
                using var redirect = await client.GetAsync(url);
                Assert.True((int)redirect.StatusCode is >= 300 and < 400);
                var target = Assert.IsType<Uri>(redirect.Headers.Location);
                Assert.False(target.IsAbsoluteUri);
                url = new Uri(url, target);
                var expected = i == redirects - 1 ? Index : "/api/docs/";
                Assert.Equal("/paprika" + expected, url.AbsolutePath);
            }
            using var viewer = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, viewer.StatusCode);
            Assert.Contains("Paprika API documentation", await viewer.Content.ReadAsStringAsync());
        }

        using var script = await client.GetAsync("api/docs/index.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        var config = await script.Content.ReadAsStringAsync();
        Assert.Contains("\"../../openapi/v1.json\"", config);
        Assert.Contains("\"supportedSubmitMethods\":[]", config);
        var specUrl = new Uri(
            new Uri(client.BaseAddress!, "api/docs/index.html"),
            "../../openapi/v1.json"
        );
        Assert.Equal("/paprika/openapi/v1.json", specUrl.AbsolutePath);
        using var spec = await client.GetAsync(specUrl);
        Assert.Equal("application/json", spec.Content.Headers.ContentType?.MediaType);
        spec.EnsureSuccessStatusCode();

        using var missing = await client.GetAsync("api/docs/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SharedViewerUsesExistingIdentityAndSessionForHtmlAndAssets()
    {
        await using var factory = new DocsFactory(shared: true);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var alias = await client.GetAsync("/docs");
        Assert.Equal(HttpStatusCode.Redirect, alias.StatusCode);
        Assert.Equal("api/docs/", alias.Headers.Location?.OriginalString);
        foreach (
            var path in new[]
            {
                "/api/docs/",
                Index,
                Script,
                "/api/docs/index.js",
                "/api/docs/swagger-ui.css",
            }
        )
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            using var request = new HttpRequestMessage(HttpMethod.Head, path);
            using var headDenied = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, headDenied.StatusCode);
        }
        using var raw = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);

        foreach (var role in new[] { "viewer", "reviewer", "administrator" })
        {
            using var viewer = await SendBearer(client, HttpMethod.Get, Index, role);
            Assert.Equal(HttpStatusCode.OK, viewer.StatusCode);
            Assert.True(viewer.Headers.CacheControl?.NoStore);
        }

        using var signedIn = await SendBearer(
            client,
            HttpMethod.Post,
            "/api/operations-platform/session",
            "viewer"
        );
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        Assert.Contains(
            "path=/api;",
            Assert.Single(signedIn.Headers.GetValues("Set-Cookie")),
            StringComparison.OrdinalIgnoreCase
        );

        using var redirect = await client.GetAsync("/api/docs/");
        Assert.Equal(HttpStatusCode.MovedPermanently, redirect.StatusCode);
        using var page = await client.GetAsync(Index);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        using var asset = await client.GetAsync(Script);
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Contains("javascript", asset.Content.Headers.ContentType?.MediaType);
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, Script);
        using var head = await client.SendAsync(headRequest);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(asset.Content.Headers.ContentLength, head.Content.Headers.ContentLength);

        using var badHostRequest = new HttpRequestMessage(HttpMethod.Get, Script);
        badHostRequest.Headers.Host = "wrong.example";
        using var badHost = await client.SendAsync(badHostRequest);
        Assert.Equal(HttpStatusCode.Forbidden, badHost.StatusCode);
        Assert.Contains("Host is not allowed.", await badHost.Content.ReadAsStringAsync());
        using var unrelated = await client.GetAsync("/api/messaging");
        Assert.Equal(HttpStatusCode.Forbidden, unrelated.StatusCode);
        using var lookalike = await client.GetAsync("/api/docs-unrelated");
        Assert.Equal(HttpStatusCode.Forbidden, lookalike.StatusCode);

        using var signOutRequest = new HttpRequestMessage(
            HttpMethod.Delete,
            "/api/operations-platform/session"
        );
        signOutRequest.Headers.Add("X-paprika", "1");
        using var signedOut = await client.SendAsync(signOutRequest);
        Assert.Equal(HttpStatusCode.NoContent, signedOut.StatusCode);
        using var denied = await client.GetAsync(Index);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    private static string Token(string role) => $"paprika-synthetic-docs-test-token-{role}";

    private static async Task<HttpResponseMessage> SendBearer(
        HttpClient client,
        HttpMethod method,
        string path,
        string role
    )
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(role));
        request.Headers.Add("X-paprika", "1");
        return await client.SendAsync(request);
    }

    private sealed class DocsFactory(bool shared = false) : WebApplicationFactory<Program>
    {
        private readonly string data = Path.Combine(
            Path.GetTempPath(),
            "paprika-docs-" + Guid.NewGuid().ToString("N")
        );

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var settings = new Dictionary<string, string?>
            {
                ["paprika:DataDirectory"] = data,
                ["paprika:Mode"] = "Simulation",
                ["paprika:Operations:Mode"] = shared ? "shared" : "local",
            };
            var roles = new[] { "viewer", "reviewer", "administrator" };
            for (var i = 0; i < roles.Length; i++)
            {
                var role = roles[i];
                settings[$"paprika:Operations:Users:{i}:Name"] = role;
                settings[$"paprika:Operations:Users:{i}:Token"] = Token(role);
                settings[$"paprika:Operations:Users:{i}:Roles:0"] = role;
            }
            builder.ConfigureAppConfiguration(
                (_, config) => config.AddInMemoryCollection(settings)
            );
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(data))
                Directory.Delete(data, true);
        }
    }
}
