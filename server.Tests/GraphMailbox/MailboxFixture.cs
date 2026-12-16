using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace paprika.Tests;

public sealed partial class GraphMailboxJourneyTests
{
    private const string Mailbox = "shared@example.invalid";
    private const string Start = "?$select=id";
    private const string Next = "?$skiptoken=private-next";
    private const string Delta = "?$deltatoken=private-checkpoint";
    private const string Later = "?$deltatoken=private-later";
    private const string ForwardDelta = "?$deltatoken=private-final";
    private const string Shipping = "private-shipping";
    private const string Billing = "private-billing";
    private const string Forward = "private-forward";
    private const string Filters = "private-filters";
    private const string Oversized = "private-oversized";

    private sealed class MailboxFixture : HttpMessageHandler
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("paprika-inbox-").FullName;
        public Dictionary<string, object> Pages { get; } = [];
        public List<string> Cursors { get; } = [];
        public List<string> Downloads { get; } = [];
        public bool DenyInvoice { get; set; }
        public byte[] Pod { get; }
        public byte[] Bol { get; }
        public byte[] Invoice { get; }

        public MailboxFixture(string invoiceShipment = "000031")
        {
            var text = PaperworkFixture.Read<Dictionary<string, string[]>>("pages.json");
            Pod = Generate("proof.pdf", text["sample.pdf"]);
            Bol = Generate("lading.pdf", [text["mixed.pdf"][0], text["mixed.pdf"][2]]);
            var invoice = text["mixed.pdf"]
                [1]
                .Replace(
                    "Shipment ID: 000031",
                    $"Shipment ID: {invoiceShipment}",
                    StringComparison.Ordinal
                );
            Invoice = Generate("billing.pdf", [invoice]);

            byte[] Generate(string name, string[] pages)
            {
                var path = Path.Combine(Root, name);
                Pdfs.Synthetic(path, pages);
                return File.ReadAllBytes(path);
            }
        }

        public void Page(string query, string resume, params string[] messages)
        {
            var key = resume == Next ? "@odata.nextLink" : "@odata.deltaLink";
            Pages[query] = new Dictionary<string, object>
            {
                ["value"] = messages.Select(id => new { id }),
                [key] =
                    $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(Mailbox)}/mailFolders/inbox/messages/delta{resume}",
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("fixture-only", request.Headers.Authorization?.Parameter);
            var uri = request.RequestUri!;
            Assert.Equal("graph.microsoft.com", uri.Host);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            var prefix = $"/v1.0/users/{Mailbox}/";
            Assert.StartsWith(prefix, path);
            var route = path[prefix.Length..];
            if (route == "mailFolders/inbox/messages/delta")
            {
                Cursors.Add(uri.Query);
                return Json(Pages[uri.Query]);
            }
            if (route.EndsWith("/$value", StringComparison.Ordinal))
            {
                Downloads.Add(route);
                if (
                    DenyInvoice
                    && route == $"messages/{Billing}/attachments/private-invoice/$value"
                )
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                var bytes = route switch
                {
                    $"messages/{Shipping}/attachments/private-a/$value" => Pod,
                    $"messages/{Shipping}/attachments/private-b/$value" => Bol,
                    $"messages/{Billing}/attachments/private-invoice/$value" => Invoice,
                    $"messages/{Forward}/attachments/private-new/$value" => Invoice,
                    $"messages/{Oversized}/attachments/private-broken/$value" =>
                        "not a PDF"u8.ToArray(),
                    _ => throw new InvalidOperationException(route),
                };
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(bytes),
                    }
                );
            }
            object[] value = route switch
            {
                // Metadata order deliberately differs from immutable attachment ID order.
                $"messages/{Shipping}/attachments" =>
                [
                    FileRow("private-b", "lading.pdf", Bol.Length),
                    FileRow("private-logo", "signature.png", 72, inline: true),
                    FileRow("private-a", "proof.pdf", Pod.Length),
                ],
                $"messages/{Billing}/attachments" =>
                [
                    FileRow("private-invoice", "billing.pdf", Invoice.Length),
                ],
                $"messages/{Forward}/attachments" =>
                [
                    FileRow("private-new", "forwarded.pdf", Invoice.Length),
                ],
                $"messages/{Filters}/attachments" =>
                [
                    FileRow("private-text", "notice.txt", 32),
                    FileRow("private-item", "included.eml", 10, kind: "itemAttachment"),
                ],
                $"messages/{Oversized}/attachments" =>
                [
                    FileRow("private-large", "large.pdf", PacketIntake.MaximumRawBytes + 1),
                    FileRow("private-broken", "broken.pdf", 9),
                ],
                _ => throw new InvalidOperationException(route),
            };
            return Json(new { value });
        }

        private static object FileRow(
            string id,
            string name,
            long size,
            bool inline = false,
            string kind = "fileAttachment"
        ) =>
            new Dictionary<string, object>
            {
                ["@odata.type"] = "#microsoft.graph." + kind,
                ["id"] = id,
                ["name"] = name,
                ["size"] = size,
                ["isInline"] = inline,
            };

        private static Task<HttpResponseMessage> Json(object body) =>
            Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) }
            );

        protected override void Dispose(bool disposing)
        {
            if (disposing && Directory.Exists(Root))
            {
                SqliteConnection.ClearAllPools();
                Directory.Delete(Root, true);
            }
            base.Dispose(disposing);
        }
    }

    private sealed class FixtureCredential : TokenCredential
    {
        public override AccessToken GetToken(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => new("fixture-only", DateTimeOffset.UtcNow.AddMinutes(5));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class NoProviders : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException($"Unexpected provider: {name}.");
    }

    private sealed class MailApp(MailboxFixture fixture) : WebApplicationFactory<Program>
    {
        private readonly HttpClient graph = new(fixture, disposeHandler: false);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            const string connector = "paprika:Connectors:mail:";
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration(
                (_, config) =>
                {
                    config.Sources.Clear();
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = Path.Combine(fixture.Root, "data"),
                            ["paprika:Storage:Provider"] = "filesystem",
                            ["paprika:Mode"] = "simulation",
                            ["paprika:Operations:Mode"] = "local",
                            [connector + "Kind"] = "graphMailbox",
                            [connector + "Enabled"] = "true",
                            [connector + "IncludeHistory"] = "true",
                            [connector + "TenantId"] = "11111111-2222-4333-8444-555555555555",
                            [connector + "ClientId"] = "66666666-7777-4888-8999-000000000000",
                            [connector + "Mailbox"] = Mailbox,
                            [connector + "Folder"] = "inbox",
                            [connector + "WorkflowId"] = MailWorkflow,
                            [connector + "WorkflowVersion"] = "1",
                            ["Logging:LogLevel:Default"] = "Warning",
                        }
                    );
                }
            );
            builder.ConfigureServices(services =>
            {
                services
                    .AddDataProtection()
                    .SetApplicationName("paprika-mailbox-fixture")
                    .PersistKeysToFileSystem(
                        Directory.CreateDirectory(Path.Combine(fixture.Root, "keys"))
                    );
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new NoProviders());
                services.RemoveAll<Func<string, GraphMailboxSource, IGraphMailboxTransport>>();
                services.AddSingleton<Func<string, GraphMailboxSource, IGraphMailboxTransport>>(
                    (id, source) =>
                    {
                        Assert.Equal("mail", id);
                        Assert.Equal(Mailbox, source.Mailbox);
                        Assert.Equal("inbox", source.Folder);
                        return new GraphMailboxHttpTransport(
                            graph,
                            new FixtureCredential(),
                            source
                        );
                    }
                );
            });
        }

        public HttpClient Open()
        {
            var client = CreateClient(new() { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            return client;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            graph.Dispose();
        }
    }

    private static async Task<T> Get<T>(HttpClient client, string path, CancellationToken ct) =>
        await Read<T>(await client.GetAsync(path, ct), ct);

    private static async Task<T> Post<T>(
        HttpClient client,
        string path,
        object body,
        CancellationToken ct
    ) => await Read<T>(await client.PostAsJsonAsync(path, body, Contract.Json, ct), ct);

    private static async Task<T> Read<T>(HttpResponseMessage response, CancellationToken ct)
    {
        using (response)
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            Assert.True(
                response.IsSuccessStatusCode,
                $"{response.RequestMessage?.RequestUri}: {response.StatusCode} {json}"
            );
            if (typeof(T) == typeof(GraphMailboxStatus) || typeof(T) == typeof(GraphReceipt))
            {
                Assert.DoesNotContain("private-", json);
                Assert.DoesNotContain("graph.microsoft.com", json);
                Assert.DoesNotContain(Mailbox, json);
            }
            return JsonSerializer.Deserialize<T>(json, Contract.Json)!;
        }
    }

    private static async Task<T> Until<T>(
        Func<Task<T>> read,
        Func<T, bool> done,
        CancellationToken ct
    )
    {
        while (true)
        {
            var result = await read();
            if (done(result))
                return result;
            await Task.Delay(100, ct);
        }
    }
}
