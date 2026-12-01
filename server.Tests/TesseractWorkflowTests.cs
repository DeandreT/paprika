using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PdfSharp.Drawing;
using Xunit;

namespace paprika.Tests;

public sealed class TesseractWorkflowTests
{
    private const string DirectoryVariable = "PAPRIKA_TEST_TESSERACT_DIRECTORY";
    private const string VersionVariable = "PAPRIKA_TEST_TESSERACT_VERSION";
    private const string Shipment = "00824751";
    private const string WorkflowId = "local-tesseract";
    private static string ExecutableName =>
        OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract";

    public sealed class LocalTesseractFactAttribute : FactAttribute
    {
        public LocalTesseractFactAttribute()
        {
            if (
                Environment.GetEnvironmentVariable(DirectoryVariable) is null
                && Environment.GetEnvironmentVariable(VersionVariable) is null
            )
                Skip =
                    "Set the local Tesseract runtime directory and exact version to run real OCR.";
        }
    }

    [Fact]
    public async Task DefaultSimulationLeavesImageOnlySourcesUnknownWithoutProviderClients()
    {
        await using var app = new Host();
        using var client = app.Client();
        var catalog = (await client.GetFromJsonAsync<WorkflowCatalogResponse>("/api/workflows"))!;
        var defaultReader = catalog.Entries.Single(entry =>
            entry.Kind == "workflow"
            && new VersionRef(entry.Id, entry.Version) == catalog.DefaultWorkflow
        );
        Assert.Null(defaultReader.Workflow!.PageReader);
        using var upload = await Upload(
            client,
            null,
            ("scan.pdf", ScanPdf()),
            ("scan.png", Scan("delivery"))
        );
        var packet = await ReadPacket(upload);
        var review = await Finished(client, packet.Id);
        Assert.Equal("review", review.Status);
        Assert.Null(review.Workflow.PageReader);
        Assert.Equal(3, review.Pages.Count);
        Assert.All(review.Pages, page =>
        {
            Assert.Equal("unknown", page.PredictedType);
            Assert.True(string.IsNullOrWhiteSpace(page.Text));
        });
        Assert.Equal(0, app.Outbound.Attempts);
    }

    [Fact]
    public async Task MissingEngineAndMissingEnglishDataAreActionableAtAdmission()
    {
        await using var app = new Host();
        using var client = app.Client();
        app.PublishWorkflow();
        var root = Path.Combine(app.Root, "empty-ocr");
        Directory.CreateDirectory(root);
        var config = app.Services.GetRequiredService<IConfiguration>();
        config["paprika:Tesseract:ExecutablePath"] = Path.Combine(root, ExecutableName);
        config["paprika:Tesseract:TessdataDirectory"] = root;
        config["paprika:Tesseract:Version"] = "5.4.0";
        using var missingEngine = await Upload(client, WorkflowId, ("scan.png", Scan("delivery")));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, missingEngine.StatusCode);
        Assert.Contains("ExecutablePath", await missingEngine.Content.ReadAsStringAsync());

        // Admission next checks the English data and never executes this fake file.
        File.WriteAllText(Path.Combine(root, ExecutableName), "test-only placeholder");
        using var missingLanguage = await Upload(
            client,
            WorkflowId,
            ("scan.png", Scan("delivery"))
        );
        Assert.Equal(HttpStatusCode.ServiceUnavailable, missingLanguage.StatusCode);
        Assert.Contains("eng.traineddata", await missingLanguage.Content.ReadAsStringAsync());
        Assert.Empty(app.Services.GetRequiredService<Store>().All());
        Assert.Equal(0, app.Outbound.Attempts);
    }

    [LocalTesseractFact]
    public async Task ReadsRealEnglishPdfAndNativeImageThroughUploadReviewAndNewRunWithoutHttp()
    {
        await using var app = new Host(RealRuntime());
        using var client = app.Client();
        app.PublishWorkflow();
        var pdf = ScanPdf();
        var png = Scan("delivery");
        using var upload = await Upload(client, WorkflowId, ("scan.pdf", pdf), ("scan.png", png));
        var packet = await ReadPacket(upload);
        var review = await Finished(client, packet.Id);
        AssertReview(review);
        Assert.Equal("tesseract", review.Workflow.PageReader);
        Assert.Equal("eng", review.Workflow.PageReaderBinding!.Language);
        Assert.Equal(
            Environment.GetEnvironmentVariable(VersionVariable),
            review.Workflow.PageReaderBinding.Version
        );
        Assert.Equal("tesseract-raster-v1", review.Workflow.PageReaderBinding.Method);
        Assert.All(app.Services.GetRequiredService<Store>().Get(packet.Id)!.Sources, source =>
        {
            Assert.Null(source.OcrJson);
            Assert.Null(source.OperationUrl);
        });

        using var rerun = await client.PostAsJsonAsync(
            $"/api/packets/{packet.Id}/reprocess",
            new ReprocessRequest(review.Revision)
        );
        var child = await ReadPacket(rerun);
        var newReview = await Finished(client, child.Id);
        Assert.Equal(packet.Id, newReview.ParentPacketId);
        Assert.Equal(review.Workflow.Hash, newReview.Workflow.Hash);
        Assert.Equal(review.Workflow.PageReaderBinding, newReview.Workflow.PageReaderBinding);
        AssertReview(newReview);
        Assert.Equal(0, app.Outbound.Attempts);
    }

    [LocalTesseractFact]
    public async Task UnavailablePdfRasterFailsActionablyAndRetryKeepsCompletedPage()
    {
        var rendererAvailable = false;
        await using var app = new Host(RealRuntime(), (store, packet, source, number) =>
        {
            if (number == 2 && !rendererAvailable)
                throw new DllNotFoundException("test-only private loader details");
            return PreprocessingPdfRaster.Load(store, packet, source, number);
        });
        using var client = app.Client();
        app.PublishWorkflow();
        using var upload = await Upload(client, WorkflowId, ("scan.pdf", ScanPdf()));
        var packet = await ReadPacket(upload);
        var failed = await Finished(client, packet.Id);
        Assert.Equal("failed", failed.Status);
        Assert.Contains("source 1, page 2", failed.Error);
        Assert.Contains("PDFium/Skia", failed.Error);
        Assert.DoesNotContain("private loader", failed.Error);
        var checkpoint = Assert.Single(failed.Pages);
        Assert.Contains(Shipment, checkpoint.Text);

        rendererAvailable = true;
        using var retry = await client.PostAsync($"/api/packets/{packet.Id}/retry", null);
        retry.EnsureSuccessStatusCode();
        var review = await Finished(client, packet.Id);
        Assert.Equal("review", review.Status);
        Assert.Equal([1, 2], review.Pages.Select(p => p.PageNumber).ToArray());
        Assert.Equal(checkpoint.Id, review.Pages[0].Id);
        Assert.Equal(failed.Workflow.PageReaderBinding, review.Workflow.PageReaderBinding);
        Assert.Equal(0, app.Outbound.Attempts);
    }

    private static void AssertReview(PacketResponse review)
    {
        Assert.True(review.Status == "review", review.Error);
        Assert.Equal(
            ["scan.pdf", "scan.pdf", "scan.png"],
            review.Pages.Select(p => p.SourceName).ToArray()
        );
        Assert.Equal([1, 2, 1], review.Pages.Select(p => p.PageNumber).ToArray());
        Assert.Equal(
            [1, 1, 2],
            review.Pages.Select(p => p.Origin!.Source.AttachmentOccurrence).ToArray()
        );
        Assert.Contains("Page 1 of 2", review.Pages[0].Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Page 2 of 2", review.Pages[1].Text, StringComparison.OrdinalIgnoreCase);
        Assert.All(review.Pages, p =>
        {
            Assert.Contains(Shipment, p.Text);
            Assert.Equal("pod", p.PredictedType);
        });
        var candidate = Assert.Single(review.IdentifierCandidates, item => item.Kind == "shipment");
        Assert.Equal(Shipment, candidate.Value);
        Assert.Equal(review.Pages.Select(p => p.Id), candidate.PageIds);
    }

    private static async Task<HttpResponseMessage> Upload(
        HttpClient client,
        string? workflow,
        params (string Name, byte[] Bytes)[] files
    )
    {
        using var form = new MultipartFormDataContent();
        if (workflow is not null)
        {
            form.Add(new StringContent(workflow), "workflowId");
            form.Add(new StringContent("1"), "workflowVersion");
        }
        foreach (var file in files)
            form.Add(new ByteArrayContent(file.Bytes), "files", file.Name);
        return await client.PostAsync("/api/packets", form);
    }

    private static async Task<PacketResponse> ReadPacket(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<PacketResponse>())!;
    }

    private static async Task<PacketResponse> Finished(HttpClient client, string id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            var packet = (
                await client.GetFromJsonAsync<PacketResponse>($"/api/packets/{id}", deadline.Token)
            )!;
            if (packet.Status is "review" or "approved" or "failed")
                return packet;
            await Task.Delay(50, deadline.Token);
        }
    }

    private static byte[] Scan(string name)
    {
        using var input = typeof(TesseractWorkflowTests).Assembly.GetManifestResourceStream(
            $"tesseract/{name}.png"
        )!;
        using var copy = new MemoryStream();
        input.CopyTo(copy);
        return copy.ToArray();
    }

    private static byte[] ScanPdf()
    {
        using var pdf = new PdfSharp.Pdf.PdfDocument();
        foreach (var name in new[] { "delivery", "continuation" })
        {
            var page = pdf.AddPage();
            page.Width = XUnit.FromPoint(550);
            page.Height = XUnit.FromPoint(400);
            using var image = XImage.FromStream(new MemoryStream(Scan(name)));
            using var graphics = XGraphics.FromPdfPage(page);
            graphics.DrawImage(image, 0, 0, 550, 400);
        }
        using var output = new MemoryStream();
        pdf.Save(output, false);
        return output.ToArray();
    }

    private static Dictionary<string, string?> RealRuntime()
    {
        var directory = Environment.GetEnvironmentVariable(DirectoryVariable);
        var version = Environment.GetEnvironmentVariable(VersionVariable);
        Assert.False(string.IsNullOrWhiteSpace(directory));
        Assert.False(string.IsNullOrWhiteSpace(version));
        return new()
        {
            ["paprika:Tesseract:ExecutablePath"] = Path.Combine(directory!, ExecutableName),
            ["paprika:Tesseract:TessdataDirectory"] = Path.Combine(directory!, "tessdata"),
            ["paprika:Tesseract:Version"] = version,
        };
    }

    private sealed class Host(
        Dictionary<string, string?>? settings = null,
        Func<Store, Packet, Source, int, SkiaSharp.SKBitmap>? raster = null
    ) : WebApplicationFactory<Program>
    {
        public string Root { get; } =
            Directory.CreateTempSubdirectory("paprika-tesseract-test-").FullName;
        public RejectNetwork Outbound { get; } = new();

        public HttpClient Client()
        {
            var client = CreateClient();
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            return client;
        }

        public void PublishWorkflow()
        {
            var registry = Services.GetRequiredService<Store>().Workflows;
            var existing = registry
                .Catalog()
                .Entries.Single(e => e.Kind == "workflow" && e.Id == "general-logistics");
            var draft = registry.Create(
                new(
                    "workflow",
                    WorkflowId,
                    "English scans",
                    "",
                    Workflow: existing.Workflow! with
                    {
                        PageReader = "tesseract",
                    }
                )
            );
            registry.Publish("workflow", draft.Id, draft.Version, draft.Revision);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var values = new Dictionary<string, string?>
            {
                ["paprika:DataDirectory"] = Root,
                ["paprika:Mode"] = "simulation",
                ["paprika:Operations:Mode"] = "local",
                ["paprika:AzureEndpoint"] = "https://invalid.example",
                ["paprika:AzureKey"] = "never-used-test-value",
                ["paprika:JevApiKey"] = "never-used-test-value",
                ["paprika:OpenAiApiKey"] = "",
                ["paprika:Anthropic:ApiKey"] = "",
                ["paprika:Tesseract:ExecutablePath"] = "",
                ["paprika:Tesseract:TessdataDirectory"] = "",
                ["paprika:Tesseract:Version"] = "",
            };
            foreach (var value in settings ?? [])
                values[value.Key] = value.Value;
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(Outbound);
                if (raster is not null)
                {
                    services.RemoveAll<TesseractPageReader>();
                    services.AddSingleton(provider => new TesseractPageReader(
                        provider.GetRequiredService<IConfiguration>()
                    )
                    {
                        Raster = raster,
                    });
                }
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(Root, true);
        }
    }

    private sealed class RejectNetwork : IHttpClientFactory
    {
        public int Attempts { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Attempts++;
            throw new InvalidOperationException("The local OCR test must not create HTTP clients.");
        }
    }
}
