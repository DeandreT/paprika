using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PdfSharp.Pdf.IO;
using Xunit;

namespace paprika.Tests;

public sealed class ProcessorResultTests
{
    private sealed class Fixture : WebApplicationFactory<Program>
    {
        private readonly string root = Directory.CreateTempSubdirectory().FullName;
        internal readonly string Owner = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        internal readonly string Other = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        internal Store Store => Services.GetRequiredService<Store>();

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = root,
                            ["paprika:Mode"] = "simulation",
                            ["paprika:Operations:Mode"] = "shared",
                            ["paprika:Operations:Retention:ExecutionEnabled"] = "true",
                            ["paprika:Processor:Enabled"] = "true",
                            ["paprika:Processor:Clients:0:Id"] = "source-a",
                            ["paprika:Processor:Clients:0:Token"] = Owner,
                            ["paprika:Processor:Clients:0:Workflows:0"] = "cards",
                            ["paprika:Processor:Clients:0:ResultFields:0"] = "color",
                            ["paprika:Processor:Clients:1:Id"] = "source-b",
                            ["paprika:Processor:Clients:1:Token"] = Other,
                            ["paprika:Processor:Clients:1:Workflows:0"] = "cards",
                        }
                    )
            );

        internal Packet Seed(bool extraction = false)
        {
            var definition = new ExtractionDefinition(
                "details",
                1,
                [new("color", Label: "Color"), new("note", Label: "Note")],
                []
            );
            var workflow = WorkflowRegistry.Legacy() with
            {
                Id = "cards",
                RequiredIdentifierKinds = [],
                Types = [new("card", 1, "Color card", "", [], "", new())],
                Capabilities = extraction
                    ? new(
                        Extraction: new(
                            "details",
                            1,
                            ExtractionStorage.Hash(definition),
                            definition
                        )
                    )
                    : null,
            };
            var packet = new Packet
            {
                Workflow = WorkflowRegistry.WithHash(workflow),
                Status = "approved",
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-180),
            };
            Directory.CreateDirectory(Path.Combine(root, packet.Id));
            var bytes = UploadWorkflowTests.MakePng();
            var digest = ArtifactStorage.Hash(bytes);
            for (var i = 1; i <= (extraction ? 1 : 2); i++)
            {
                var file = new PacketAttachment
                {
                    Occurrence = i,
                    Name = "card.png",
                    Extension = ".png",
                    Sha256 = digest,
                    SizeBytes = bytes.Length,
                };
                var source = new Source
                {
                    Id = file.Id,
                    Name = file.Name,
                    Extension = file.Extension,
                    Sha256 = digest,
                    PageCount = 1,
                    Origin = new(file.Id, i, file.Name, digest),
                };
                packet.Attachments.Add(file);
                packet.Sources.Add(source);
                File.WriteAllBytes(Store.SourcePath(packet, source), bytes);
                var page = Worker.MakePage(packet, source, 1, "Color: Blue\nNote: not-exported");
                packet.Pages.Add(page);
                packet.Documents.Add(new() { Type = "card", PageIds = [page.Id] });
            }
            Store.Save(packet);
            using var db = Store.Open();
            using var tx = db.BeginTransaction();
            new Submission(new("source-a", ["cards"]), "item", null).Accept(db, tx, packet.Id);
            if (extraction)
                ExtractionPlatform.RunConfigured(db, tx, packet);
            tx.Commit();
            return packet;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private static string PathFor(Packet packet) =>
        $"/api/processor/v1/submissions/{packet.Id}/results/{packet.Revision}";

    private static async Task<ProcessorResult> Read(HttpClient client, Packet packet) =>
        (await client.GetFromJsonAsync<ProcessorResult>(PathFor(packet)))!;

    [Fact]
    public async Task ReapprovalReplacesSplitSetAndPreservesRepeatedOriginalsInReviewOrder()
    {
        await using var app = new Fixture();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Processor", app.Owner);
        var packet = app.Seed();
        var split = await Read(client, packet);
        Assert.Equal("approved", split.State);
        Assert.Equal(2, split.Documents.Length);
        var oldUrl = split.Documents[0].PdfUrl;
        var bytes = await client.GetByteArrayAsync(oldUrl);
        var zip = app.Store.WithApprovedRevision(packet.Id, (db, tx, p) =>
            Pdfs.ApprovedExport(db, tx, p, app.Store)
        );
        using var archive = new ZipArchive(new MemoryStream(zip));
        using var entry = archive.GetEntry("001-card.pdf")!.Open();
        using var expected = new MemoryStream();
        await entry.CopyToAsync(expected);
        Assert.Equal(expected.ToArray(), bytes);
        Assert.Equal(bytes, await client.GetByteArrayAsync(oldUrl));
        Assert.Equal(split.ResultId, (await Read(client, packet)).ResultId);

        var merged = new Document
        {
            Id = split.Documents[0].DocumentId,
            Type = "card",
            PageIds = [packet.Pages[1].Id, packet.Pages[0].Id],
        };
        var review = app.Store.Review(packet.Id, new(packet.Revision, [merged], true)).Packet!;
        Assert.Equal("blocked", (await Read(client, review)).State);
        Assert.Empty((await Read(client, review)).Documents);
        using var stale = await client.GetAsync(PathFor(packet));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(
            "superseded",
            (await stale.Content.ReadFromJsonAsync<ProcessorResult>())!.State
        );
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(oldUrl)).StatusCode);
        var approved = app.Store.Review(review.Id, new(review.Revision, [merged], true)).Packet!;
        var current = await Read(client, approved);
        Assert.NotEqual(split.ResultId, current.ResultId);
        var only = Assert.Single(current.Documents);
        Assert.Equal(merged.Id, only.DocumentId);
        Assert.Equal("Color card", only.TypeName);
        Assert.Equal(new[] { 2, 1 }, only.Pages.Select(p => p.AttachmentOccurrence));
        Assert.Equal(
            packet.Attachments.AsEnumerable().Reverse().Select(a => a.Id),
            only.Pages.Select(p => p.AttachmentId)
        );
        Assert.All(only.Pages, page => Assert.Equal(1, page.OriginalPageNumber));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(oldUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(only.PdfUrl)).StatusCode);
    }

    [Fact]
    public async Task OwnerAndArchiveAreCheckedForBothMetadataAndCachedBytes()
    {
        await using var app = new Fixture();
        using var client = app.CreateClient();
        var packet = app.Seed();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.GetAsync(PathFor(packet))).StatusCode
        );
        client.DefaultRequestHeaders.Authorization = new("Processor", app.Owner);
        var url = (await Read(client, packet)).Documents[0].PdfUrl;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Processor", app.Other);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(PathFor(packet))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Processor", app.Owner);
        app.Services.GetRequiredService<OperationsPlatformStore>()
            .Archive(new(packet.Id, packet.Revision, true), new("operator", ["administrator"], []));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(PathFor(packet))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task MissingSourceLeavesNoReceiptAndTheSameLinkWorksAfterRestore()
    {
        await using var app = new Fixture();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Processor", app.Owner);
        var packet = app.Seed();
        app.Store.PacketArtifacts.PublishOriginals(packet);
        app.Store.Save(packet);
        var url = (await Read(client, packet)).Documents[0].PdfUrl;
        var source = app.Store.SourcePath(packet, packet.Sources[0]);
        var parked = source + ".parked";

        string? Receipt()
        {
            using var db = app.Store.Open();
            using var q = db.CreateCommand();
            q.CommandText = "SELECT sha256 FROM export_receipts WHERE packet_id=$id AND key=$key";
            q.Parameters.AddWithValue("$id", packet.Id);
            q.Parameters.AddWithValue(
                "$key",
                $"packets/{packet.Id}/exports/{packet.Revision}/document-001.pdf"
            );
            return (string?)q.ExecuteScalar();
        }

        File.Move(source, parked);
        try
        {
            using var unavailable = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            Assert.Empty(await unavailable.Content.ReadAsByteArrayAsync());
            Assert.Null(Receipt());
        }
        finally
        {
            File.Move(parked, source);
        }

        using var retry = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("application/pdf", retry.Content.Headers.ContentType?.MediaType);
        var bytes = await retry.Content.ReadAsByteArrayAsync();
        using var stream = new MemoryStream(bytes);
        using var pdf = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        Assert.Equal(1, pdf.PageCount);
        Assert.Equal(ArtifactStorage.Hash(bytes), Receipt());
    }

    [Fact]
    public async Task DamagedApprovedBytesAreNeverReplacedByFreshRendering()
    {
        await using var app = new Fixture();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Processor", app.Owner);
        var packet = app.Seed();
        var url = (await Read(client, packet)).Documents[0].PdfUrl;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        var folder = Path.Combine(app.Store.Root, packet.Id, "exports", "1");
        var file = Assert.Single(Directory.GetFiles(folder, "*.pdf"));
        File.WriteAllBytes(file, [0]);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task SameRevisionFieldChangesInvalidateLinksAndMissingEvidenceBlocksCachedPdf()
    {
        await using var app = new Fixture();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Processor", app.Owner);
        var packet = app.Seed(extraction: true);
        var result = await Read(client, packet);
        var document = Assert.Single(result.Documents);
        Assert.Equal("Blue", Assert.Single(document.Fields).Value);
        Assert.DoesNotContain("not-exported", await client.GetStringAsync(PathFor(packet)));
        var bytes = await client.GetByteArrayAsync(document.PdfUrl);
        var run = ExtractionPlatform.Current(app.Store, packet)!;
        var original = Assert.Single(run.Results);
        var updated = run with
        {
            Id = Guid.NewGuid().ToString("N"),
            CreatedAt = run.CreatedAt.AddTicks(1),
            Results =
            [
                original with
                {
                    Fields = original
                        .Fields.Select(f =>
                            f.Name == "color" ? f with { Value = "Green", Status = "corrected" } : f
                        )
                        .ToArray(),
                },
            ],
        };
        ExtractionStorage.Add(app.Store, "run", updated.Id, updated);
        var changed = await Read(client, packet);
        Assert.NotEqual(result.ResultId, changed.ResultId);
        var replacement = Assert.Single(changed.Documents);
        Assert.Equal("Green", Assert.Single(replacement.Fields).Value);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(document.PdfUrl)).StatusCode);
        Assert.Equal(bytes, await client.GetByteArrayAsync(replacement.PdfUrl));
        using var db = app.Store.Open();
        using var q = db.CreateCommand();
        q.CommandText = "DELETE FROM extraction_objects WHERE kind='run'";
        q.ExecuteNonQuery();
        Assert.Equal("blocked", (await Read(client, packet)).State);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await client.GetAsync(replacement.PdfUrl)).StatusCode
        );
        packet.Status = "failed";
        app.Store.Save(packet);
        Assert.Equal("failed", (await Read(client, packet)).State);
        Assert.Empty((await Read(client, packet)).Documents);
    }
}
