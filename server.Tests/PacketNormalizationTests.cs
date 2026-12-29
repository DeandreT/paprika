using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PdfSharp.Pdf.IO;
using Xunit;

namespace paprika.Tests;

public sealed class PacketNormalizationTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "paprika-packet-intake-" + Guid.NewGuid().ToString("N")
    );

    [Fact]
    public async Task ZipRetainsEntryOccurrencesAndOrderInReviewExportAndNewRun()
    {
        using var app = new Host(root);
        using var client = Client(app);
        var first = Pdf("BILL OF LADING First bound page");
        var second = Pdf("BILL OF LADING Second bound page");
        var zip = Zip(
            ("first/sample.pdf", first),
            ("second/sample.pdf", second),
            ("second/sample.pdf", second)
        );
        using var response = await Upload(client, "archive", ("forms.zip", zip));
        response.EnsureSuccessStatusCode();
        var submitted = (await response.Content.ReadFromJsonAsync<PacketResponse>())!;
        var review = await ReviewReady(client, submitted.Id);
        var attachment = Assert.Single(review.Attachments);
        Assert.Equal("forms.zip", attachment.Name);
        Assert.Equal(zip, await client.GetByteArrayAsync(attachment.DownloadUrl));
        Assert.Equal(3, review.ReviewSources.Length);
        Assert.Equal(3, review.ReviewSources.Select(s => s.Id).Distinct().Count());
        Assert.Equal(
            ["first/sample.pdf", "second/sample.pdf", "second/sample.pdf"],
            review.Pages.Select(p => p.Origin!.Source.ArchiveMember!.Path).ToArray()
        );
        Assert.Equal(
            [1, 2, 3],
            review.Pages.Select(p => p.Origin!.Source.ArchiveMember!.Occurrence).ToArray()
        );
        Assert.NotEqual(review.ReviewSources[0].Sha256, review.ReviewSources[1].Sha256);
        Assert.Equal(review.ReviewSources[1].Sha256, review.ReviewSources[2].Sha256);
        Assert.All(review.Pages, page =>
        {
            var origin = page.Origin!;
            Assert.Equal(1, origin.OriginalPageNumber);
            Assert.Null(origin.RenderedPageNumber);
            Assert.Equal(1, origin.Source.AttachmentOccurrence);
            Assert.Equal(attachment.Id, origin.Source.AttachmentId);
            Assert.Equal(attachment.Sha256, origin.Source.AttachmentSha256);
        });

        using var replay = await Upload(client, "archive", ("forms.zip", zip));
        Assert.Equal(review.Id, (await replay.Content.ReadFromJsonAsync<PacketResponse>())!.Id);
        Assert.Single(app.Services.GetRequiredService<Store>().All());
        foreach (var page in review.Pages)
        {
            var member = page.Origin!.Source.ArchiveMember!.Occurrence;
            Assert.Equal(
                member == 1 ? first : second,
                await client.GetByteArrayAsync(page.PreviewUrl)
            );
        }

        using var approve = await client.PutAsJsonAsync(
            $"/api/packets/{review.Id}/review",
            new ReviewRequest(
                review.Revision,
                [
                    new Document
                    {
                        Id = "ordered",
                        Type = "bol",
                        PageIds = review
                            .Pages.AsEnumerable()
                            .Reverse()
                            .Select(page => page.Id)
                            .ToList(),
                    },
                ],
                true
            )
        );
        approve.EnsureSuccessStatusCode();
        var approved = (await approve.Content.ReadFromJsonAsync<PacketResponse>())!;
        using var exported = new ZipArchive(
            new MemoryStream(await client.GetByteArrayAsync($"/api/packets/{review.Id}/export"))
        );
        using var manifest = JsonDocument.Parse(exported.GetEntry("manifest.json")!.Open());
        var pages = manifest.RootElement.GetProperty("documents")[0].GetProperty("pages");
        Assert.Equal(
            [3, 2, 1],
            pages
                .EnumerateArray()
                .Select(p =>
                    p.GetProperty("origin")
                        .GetProperty("source")
                        .GetProperty("archiveMember")
                        .GetProperty("occurrence")
                        .GetInt32()
                )
                .ToArray()
        );
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(
            await EntryBytes(exported.GetEntry("001-bol.pdf")!)
        );
        Assert.Equal(3, pdf.NumberOfPages);
        Assert.Contains("Second bound page", pdf.GetPage(1).Text);
        Assert.Contains("Second bound page", pdf.GetPage(2).Text);
        Assert.Contains("First bound page", pdf.GetPage(3).Text);

        using var reprocess = await client.PostAsJsonAsync(
            $"/api/packets/{review.Id}/reprocess",
            new ReprocessRequest(approved.Revision)
        );
        reprocess.EnsureSuccessStatusCode();
        var child = (await reprocess.Content.ReadFromJsonAsync<PacketResponse>())!;
        var reprocessed = await ReviewReady(client, child.Id);
        Assert.Equal(review.Id, reprocessed.ParentPacketId);
        Assert.Equal(review.Pages.Select(p => p.Origin), reprocessed.Pages.Select(p => p.Origin));
        Assert.Equal(
            zip,
            await client.GetByteArrayAsync(Assert.Single(reprocessed.Attachments).DownloadUrl)
        );
    }

    [Fact]
    public async Task LegacyNativeIntakeReceiptCanReplayFromRawBytes()
    {
        using var app = new Host(root);
        using var client = Client(app);
        var store = app.Services.GetRequiredService<Store>();
        var original = new Packet { Name = "legacy.pdf" };
        var source = new Source
        {
            Name = original.Name,
            Extension = ".pdf",
            PageCount = 1,
        };
        var bytes = Pdf("BILL OF LADING Legacy fixture");
        Directory.CreateDirectory(Path.Combine(store.Root, original.Id));
        File.WriteAllBytes(store.SourcePath(original, source), bytes);
        source.Sha256 = Pdfs.SourceHash(store.SourcePath(original, source));
        original.Sources.Add(source);
        Assert.Equal(200, store.Accept(original, "legacy", new()).Code);

        using var replay = await Upload(client, "legacy", ("legacy.pdf", bytes));
        replay.EnsureSuccessStatusCode();
        var packet = (await replay.Content.ReadFromJsonAsync<PacketResponse>())!;
        Assert.Equal(original.Id, packet.Id);
        Assert.Empty(packet.Attachments);
        Assert.Equal(
            bytes,
            await client.GetByteArrayAsync($"/api/packets/{packet.Id}/sources/{source.Id}")
        );
        Assert.Single(store.All());
    }

    [Fact]
    public async Task MixedInvalidPacketReportsEachFileAndCorrectedRetryCommitsOnce()
    {
        using var app = new Host(root);
        using var client = Client(app);
        var good = Pdf("BILL OF LADING Readable");
        using var secured = PdfReader.Open(new MemoryStream(good), PdfDocumentOpenMode.Modify);
        secured.SecuritySettings.UserPassword = "fixture-only";
        using var encrypted = new MemoryStream();
        secured.Save(encrypted, closeStream: false);
        var bad = "%PDF-1.7\nDamaged fixture"u8.ToArray();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await Upload(
                client,
                "retry",
                ("sample.pdf", good),
                ("sample.pdf", encrypted.ToArray()),
                ("damaged.pdf", bad)
            );
            using var error = await ReadError(response, HttpStatusCode.BadRequest);
            var files = error.RootElement.GetProperty("files");
            Assert.Equal(
                [1, 2, 3],
                files.EnumerateArray().Select(f => f.GetProperty("occurrence").GetInt32()).ToArray()
            );
            Assert.Equal("validatedNotAccepted", files[0].GetProperty("status").GetString());
            Assert.Contains("encrypted", files[1].GetProperty("reason").GetString());
            Assert.Contains("damaged", files[2].GetProperty("reason").GetString());
            Assert.Empty(app.Services.GetRequiredService<Store>().All());
        }
        using var wrongField = await Upload(
            client,
            null,
            ("missed.pdf", good),
            ("added.pdf", good)
        );
        using var wrongFieldError = await ReadError(wrongField, HttpStatusCode.BadRequest);
        Assert.Contains(
            "files field",
            wrongFieldError.RootElement.GetProperty("files")[0].GetProperty("reason").GetString()
        );

        using var fixedResponse = await Upload(
            client,
            "retry",
            ("sample.pdf", good),
            ("sample.pdf", good)
        );
        fixedResponse.EnsureSuccessStatusCode();
        var saved = (await fixedResponse.Content.ReadFromJsonAsync<PacketResponse>())!;
        Assert.Equal(2, saved.Attachments.Length);
        Assert.NotEqual(saved.Attachments[0].Id, saved.Attachments[1].Id);
        Assert.Equal(saved.Attachments[0].Sha256, saved.Attachments[1].Sha256);
        using var duplicate = await Upload(
            client,
            "retry",
            ("sample.pdf", good),
            ("sample.pdf", good)
        );
        Assert.Equal(saved.Id, (await duplicate.Content.ReadFromJsonAsync<PacketResponse>())!.Id);
        using var conflict = await Upload(
            client,
            "retry",
            ("sample.pdf", bad),
            ("sample.pdf", good)
        );
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Single(app.Services.GetRequiredService<Store>().All());
        Assert.Empty(
            Directory.EnumerateDirectories(root, ".normalize", SearchOption.AllDirectories)
        );
    }

    [Fact]
    public async Task InvalidAndUnavailableInputsAreReportedSeparatelyInTheSamePacket()
    {
        using var app = new Host(root, new TestRenderer());
        using var client = Client(app);
        using var response = await Upload(
            client,
            "partial",
            ("unavailable.xlsx", "adapter-boundary fixture"u8.ToArray()),
            ("damaged.pdf", [1, 2, 3]),
            ("verified.pdf", Pdf("BILL OF LADING Readable"))
        );
        using var error = await ReadError(response, HttpStatusCode.BadRequest);
        var results = error.RootElement.GetProperty("files");
        Assert.Equal(
            ["unavailable", "rejected", "validatedNotAccepted"],
            results
                .EnumerateArray()
                .Select(file => file.GetProperty("status").GetString()!)
                .ToArray()
        );
        Assert.Empty(app.Services.GetRequiredService<Store>().All());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IntakeDeadlineRetainsEarlierPermanentFailure(bool damagedFirst)
    {
        using var app = new Host(root, new TestRenderer { TimesOut = true });
        using var client = Client(app);
        (string, byte[]) damaged = ("damaged.pdf", [1, 2, 3]);
        (string, byte[]) office = ("deadline.docx", "adapter deadline fixture"u8.ToArray());
        using var response = await Upload(
            client,
            "deadline",
            damagedFirst ? [damaged, office] : [office, damaged]
        );
        using var error = await ReadError(
            response,
            damagedFirst ? HttpStatusCode.BadRequest : HttpStatusCode.ServiceUnavailable
        );
        var problem = error.RootElement.GetProperty("files");
        var damagedOutcome = problem[damagedFirst ? 0 : 1];
        var officeOutcome = problem[damagedFirst ? 1 : 0];
        Assert.Equal(
            damagedFirst ? "rejected" : "notChecked",
            damagedOutcome.GetProperty("status").GetString()
        );
        Assert.Equal("unavailable", officeOutcome.GetProperty("status").GetString());
        Assert.Contains("processing limit", officeOutcome.GetProperty("reason").GetString());
        Assert.Contains(
            damagedFirst ? "Correct the reported problems" : "Retry the same files",
            error.RootElement.GetProperty("retry").GetString()
        );
        Assert.Empty(app.Services.GetRequiredService<Store>().All());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZipDeadlinePreservesEarlierMemberFailureAndDoesNotAcceptAnyFile(
        bool sizeLimit
    )
    {
        using var app = new Host(root, new TestRenderer { TimesOut = true });
        using var client = Client(app);
        var good = Pdf("BILL OF LADING Unchecked");
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var first = zip.CreateEntry("first/invalid.pdf").Open())
            {
                if (sizeLimit)
                {
                    var block = new byte[1024 * 1024];
                    for (var i = 0; i < 65; i++)
                        first.Write(block);
                }
                else
                    first.WriteByte(42);
            }
            using (var office = zip.CreateEntry("second/deadline.docx").Open())
                office.Write("adapter deadline fixture"u8);
            using (var remaining = zip.CreateEntry("third/review.pdf").Open())
                remaining.Write(good);
        }

        using var response = await Upload(
            client,
            "archive-deadline",
            ("submission.zip", buffer.ToArray()),
            ("after.pdf", good)
        );
        using var error = await ReadError(
            response,
            sizeLimit ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.BadRequest
        );
        var files = error.RootElement.GetProperty("files");
        Assert.Equal("rejected", files[0].GetProperty("status").GetString());
        Assert.Equal("notChecked", files[1].GetProperty("status").GetString());
        var entries = files[0].GetProperty("entries");
        Assert.Equal("first/invalid.pdf", entries[0].GetProperty("name").GetString());
        Assert.Contains(
            sizeLimit ? "64 MiB source limit" : "damaged",
            entries[0].GetProperty("reason").GetString()
        );
        Assert.Equal("second/deadline.docx", entries[1].GetProperty("name").GetString());
        Assert.Equal("unavailable", entries[1].GetProperty("status").GetString());
        Assert.Equal("notChecked", entries[2].GetProperty("status").GetString());
        Assert.Contains(
            "Correct the reported problems",
            error.RootElement.GetProperty("retry").GetString()
        );
        Assert.Empty(app.Services.GetRequiredService<Store>().All());
    }

    [Fact]
    public async Task ArchiveFailureNamesEntryAndWholeRequestLimitsDoNotAcceptAnyFiles()
    {
        using var app = new Host(root);
        using var client = Client(app);
        var good = Pdf("BILL OF LADING Readable");
        using var invalid = await Upload(
            client,
            null,
            (
                "archive.zip",
                Zip(("valid.pdf", good), ("../outside.pdf", good), ("broken.pdf", [1, 2, 3]))
            )
        );
        using var error = await ReadError(invalid, HttpStatusCode.BadRequest);
        var entries = error.RootElement.GetProperty("files")[0].GetProperty("entries");
        Assert.Equal(3, entries.GetArrayLength());
        Assert.Equal("validatedNotAccepted", entries[0].GetProperty("status").GetString());
        Assert.Contains("unsafe path", entries[1].GetProperty("reason").GetString());
        Assert.Contains("damaged", entries[2].GetProperty("reason").GetString());

        var many = Zip(
            Enumerable.Range(0, 251).Select(i => ($"dir-{i}/", Array.Empty<byte>())).ToArray()
        );
        using var entryLimit = await Upload(client, null, ("many.zip", many), ("after.pdf", good));
        using var entryError = await ReadError(entryLimit, HttpStatusCode.RequestEntityTooLarge);
        var entryFiles = entryError.RootElement.GetProperty("files");
        Assert.Contains("250-entry", entryFiles[0].GetProperty("reason").GetString());
        Assert.Equal("notChecked", entryFiles[1].GetProperty("status").GetString());

        using var archive = new MemoryStream();
        using (var writer = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var data = writer.CreateEntry("large.pdf").Open();
            var block = new byte[1024 * 1024];
            for (var i = 0; i < 101; i++)
                data.Write(block);
        }
        using var expansion = await Upload(client, null, ("large.zip", archive.ToArray()));
        using var expansionError = await ReadError(expansion, HttpStatusCode.RequestEntityTooLarge);
        Assert.Contains(
            "expanded-byte limit",
            expansionError
                .RootElement.GetProperty("files")[0]
                .GetProperty("entries")[0]
                .GetProperty("reason")
                .GetString()
        );

        using var pages = await Upload(
            client,
            null,
            ("many.pdf", Pdf(Enumerable.Repeat("page", 251).ToArray()))
        );
        using var pageError = await ReadError(pages, HttpStatusCode.RequestEntityTooLarge);
        Assert.Contains(
            "250-page limit",
            pageError.RootElement.GetProperty("files")[0].GetProperty("reason").GetString()
        );
        using var raw = await Upload(
            client,
            null,
            ("large.pdf", new byte[25 * 1024 * 1024]),
            ("another.pdf", good)
        );
        using var rawError = await ReadError(raw, HttpStatusCode.RequestEntityTooLarge);
        Assert.Contains(
            "25 MiB raw-file limit",
            rawError.RootElement.GetProperty("error").GetString()
        );
        Assert.All(rawError.RootElement.GetProperty("files").EnumerateArray(), file =>
            Assert.Equal("notChecked", file.GetProperty("status").GetString())
        );
        Assert.Empty(app.Services.GetRequiredService<Store>().All());
    }

    [Fact]
    public async Task FolderImportKeepsIndependentOutcomesAndReportsWorkflowAndMemberFailures()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName;
        var valid = Pdf("BILL OF LADING Folder");
        File.WriteAllBytes(Path.Combine(folder, "accepted.pdf"), valid);
        File.WriteAllBytes(
            Path.Combine(folder, "retry.zip"),
            Zip(("valid.pdf", valid), ("broken.pdf", [0, 1, 2]))
        );
        using var app = new Host(root, folder: folder);
        using var client = Client(app);

        async Task<Dictionary<string, JsonElement>> Scan(ConnectorImportRequest request)
        {
            using var response = await client.PostAsJsonAsync(
                "/api/connectors/folder/import",
                request
            );
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>())
                .EnumerateArray()
                .ToDictionary(item => item.GetProperty("name").GetString()!);
        }

        var wrongWorkflow = await Scan(new("missing-workflow", 1));
        Assert.Contains(
            "Catalog version not found",
            wrongWorkflow["accepted.pdf"].GetProperty("error").GetString()
        );
        Assert.Empty(app.Services.GetRequiredService<Store>().All());

        var first = await Scan(new());
        Assert.Equal("imported", first["accepted.pdf"].GetProperty("status").GetString());
        Assert.Equal("rejected", first["retry.zip"].GetProperty("status").GetString());
        var entries = first["retry.zip"].GetProperty("file").GetProperty("entries");
        Assert.Equal("validatedNotAccepted", entries[0].GetProperty("status").GetString());
        Assert.Equal("broken.pdf", entries[1].GetProperty("name").GetString());
        Assert.Contains("damaged", entries[1].GetProperty("reason").GetString());
        Assert.Single(app.Services.GetRequiredService<Store>().All());

        File.WriteAllBytes(Path.Combine(folder, "retry.zip"), Zip(("valid.pdf", valid)));
        var retry = await Scan(new());
        Assert.Equal("duplicate", retry["accepted.pdf"].GetProperty("status").GetString());
        Assert.Equal(
            first["accepted.pdf"].GetProperty("packetId").GetString(),
            retry["accepted.pdf"].GetProperty("packetId").GetString()
        );
        Assert.Equal("imported", retry["retry.zip"].GetProperty("status").GetString());
        Assert.Equal(2, app.Services.GetRequiredService<Store>().All().Count);
    }

    private static async Task<Dictionary<string, ConnectorImportResult>> ImportFolder(
        HttpClient client,
        ConnectorImportRequest request
    )
    {
        using var response = await client.PostAsJsonAsync("/api/connectors/folder/import", request);
        response.EnsureSuccessStatusCode();
        var results = await response.Content.ReadFromJsonAsync<ConnectorImportResult[]>();
        return results!.ToDictionary(item => item.Name);
    }

    [Fact]
    public async Task FolderPreviewPinsDraftRevisionAndRejectsStaleNewInputWithoutBreakingReplay()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "first.pdf"), Pdf("Invoice 100"));
        using var app = new Host(root, folder: folder);
        using var client = Client(app);
        var store = app.Services.GetRequiredService<Store>();
        var draft = store.Workflows.NewVersion("workflow", "general-logistics", 1, 1);
        var request = new ConnectorImportRequest(draft.Id, draft.Version, true, draft.Revision);
        var missing = await ImportFolder(client, request with { WorkflowRevision = null });
        Assert.Equal("rejected", missing["first.pdf"].Status);
        Assert.Empty(store.All());

        var first = (await ImportFolder(client, request))["first.pdf"];
        Assert.Equal("imported", first.Status);
        var packet = Assert.Single(store.All());
        Assert.Equal(first.PacketId, packet.Id);
        Assert.True(packet.TestRun);
        Assert.Equal(
            new WorkflowSelection(draft.Id, draft.Version, true, draft.Revision),
            packet.IntakeSelection
        );
        Assert.Equal(draft.Name, packet.EffectiveWorkflow.Name);

        var edited = store.Workflows.Edit(
            "workflow",
            draft.Id,
            draft.Version,
            draft with
            {
                Name = "Edited draft",
            }
        );
        File.WriteAllBytes(Path.Combine(folder, "next.pdf"), Pdf("Invoice 101"));
        var stale = await ImportFolder(client, request);
        Assert.Equal("duplicate", stale["first.pdf"].Status);
        Assert.Equal(first.PacketId, stale["first.pdf"].PacketId);
        Assert.Equal("rejected", stale["next.pdf"].Status);
        Assert.Contains("Revision changed", stale["next.pdf"].Error);
        Assert.Null(stale["next.pdf"].PacketId);
        Assert.Equal(draft.Name, Assert.Single(store.All()).EffectiveWorkflow.Name);

        var updated = await ImportFolder(
            client,
            request with
            {
                WorkflowRevision = edited.Revision,
            }
        );
        Assert.All(updated.Values, item => Assert.Equal("imported", item.Status));
        Assert.NotEqual(first.PacketId, updated["first.pdf"].PacketId);
        Assert.Equal(3, store.All().Count);
        foreach (var item in updated.Values)
        {
            var preview = store.Get(item.PacketId!)!;
            Assert.Equal(edited.Revision, preview.IntakeSelection!.WorkflowRevision);
            Assert.Equal(edited.Name, preview.EffectiveWorkflow.Name);
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("general-logistics", 1)]
    public async Task PublishedFolderImportsKeepLegacyKeysAndRejectPreviewRevisions(
        string? id,
        int? version
    )
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "published.pdf"), Pdf("Invoice 102"));
        using var app = new Host(root, folder: folder);
        using var client = Client(app);
        var request = new ConnectorImportRequest(id, version);
        var invalid = await ImportFolder(client, request with { WorkflowRevision = 1 });
        Assert.Equal("rejected", invalid["published.pdf"].Status);
        var first = (await ImportFolder(client, request))["published.pdf"];
        Assert.Equal("imported", first.Status);
        var store = app.Services.GetRequiredService<Store>();
        var packet = Assert.Single(store.All());
        Assert.False(packet.TestRun);
        Assert.Equal("general-logistics", packet.EffectiveWorkflow.Id);
        Assert.Equal(1, packet.EffectiveWorkflow.Version);
        var file = Assert.Single(packet.Attachments);
        // Match the persisted key generated by the original three-field request.
        var legacy = ReferencePolicies.Hash(
            new
            {
                id = "folder",
                file.Name,
                file.Sha256,
                request = new
                {
                    WorkflowId = id,
                    WorkflowVersion = version,
                    TestRun = false,
                },
            }
        );
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT key FROM intake_keys WHERE packet_id=$id";
        command.Parameters.AddWithValue("$id", packet.Id);
        Assert.Equal("connector:" + legacy, command.ExecuteScalar());
        var replay = (await ImportFolder(client, request))["published.pdf"];
        Assert.Equal("duplicate", replay.Status);
        Assert.Equal(first.PacketId, replay.PacketId);
        Assert.Single(store.All());
    }

    [Fact]
    public async Task ConcurrentReplayDoesNotInvokeAcceptedOfficeConversionAgain()
    {
        var renderer = new TestRenderer();
        using var app = new Host(root, renderer);
        using var client = Client(app);
        var bytes = "adapter-boundary fixture"u8.ToArray();
        using var unavailable = await Upload(client, "workbook", ("example.xlsx", bytes));
        using var error = await ReadError(unavailable, HttpStatusCode.ServiceUnavailable);
        Assert.Equal(
            "unavailable",
            error.RootElement.GetProperty("files")[0].GetProperty("status").GetString()
        );
        renderer.Available = true;
        var attempts = Enumerable
            .Range(0, 6)
            .Select(async _ =>
            {
                using var response = await Upload(client, "workbook", ("example.xlsx", bytes));
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<PacketResponse>())!;
            });
        var packets = await Task.WhenAll(attempts);
        var id = Assert.Single(packets.Select(p => p.Id).Distinct());
        Assert.Equal(2, renderer.Calls); // One unavailable attempt plus one accepted conversion.
        renderer.Available = false;
        using var replay = await Upload(client, "workbook", ("example.xlsx", bytes));
        Assert.Equal(id, (await replay.Content.ReadFromJsonAsync<PacketResponse>())!.Id);
        Assert.Equal(2, renderer.Calls);
        var packet = await ReviewReady(client, id);
        var page = Assert.Single(packet.Pages);
        Assert.Null(page.Origin!.OriginalPageNumber);
        Assert.Equal(1, page.Origin.RenderedPageNumber);
        Assert.Equal(2, page.Origin.Source.WorksheetOrdinal);
        Assert.Equal("Zebra", page.Origin.Source.WorksheetName);
        Assert.Equal(
            bytes,
            await client.GetByteArrayAsync(Assert.Single(packet.Attachments).DownloadUrl)
        );
    }

    [Fact]
    public async Task RolledBackAcceptanceLeavesNeitherReceiptNorScratchAndCanRetry()
    {
        using var app = new Host(root);
        using var client = Client(app);
        var store = app.Services.GetRequiredService<Store>();
        using var db = new SqliteConnection(store.ConnectionString);
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            CREATE TRIGGER intake_fault BEFORE INSERT ON packets
            BEGIN SELECT RAISE(ABORT, 'fixture: fail acceptance after local artifact publication'); END;
            """;
        query.ExecuteNonQuery();
        var fixture = Zip(("source.pdf", Pdf("BILL OF LADING Recovery")));
        using var failure = await Upload(client, "storage-retry", ("forms.zip", fixture));
        using var error = await ReadError(failure, HttpStatusCode.ServiceUnavailable);
        Assert.Empty(store.All());
        Assert.Empty(
            Directory
                .EnumerateDirectories(root)
                .Where(dir => Guid.TryParseExact(Path.GetFileName(dir), "N", out _))
        );
        query.CommandText = "SELECT COUNT(*) FROM intake_keys";
        Assert.Equal(0L, query.ExecuteScalar());
        query.CommandText = "DROP TRIGGER intake_fault";
        query.ExecuteNonQuery();
        using var retry = await Upload(client, "storage-retry", ("forms.zip", fixture));
        retry.EnsureSuccessStatusCode();
        Assert.Single(store.All());
    }

    private static HttpClient Client(Host app)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        return client;
    }

    private static async Task<HttpResponseMessage> Upload(
        HttpClient client,
        string? key,
        params (string Name, byte[] Bytes)[] files
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/packets");
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        var body = new MultipartFormDataContent();
        foreach (var file in files)
            body.Add(
                new ByteArrayContent(file.Bytes),
                file.Name == "missed.pdf" ? "different" : "files",
                file.Name
            );
        request.Content = body;
        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> ReadError(
        HttpResponseMessage response,
        HttpStatusCode expected
    )
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == expected,
            $"Expected {expected}, received {response.StatusCode}: {body}"
        );
        var error = JsonDocument.Parse(body);
        Assert.False(error.RootElement.GetProperty("accepted").GetBoolean());
        return error;
    }

    private static async Task<PacketResponse> ReviewReady(HttpClient client, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var packet = (
                await client.GetFromJsonAsync<PacketResponse>($"/api/packets/{id}", timeout.Token)
            )!;
            Assert.NotEqual("failed", packet.Status);
            if (packet.Status == "review")
                return packet;
            await Task.Delay(50, timeout.Token);
        }
    }

    private byte[] Pdf(params string[] pages)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, $"{Guid.NewGuid():N}.pdf");
        try
        {
            Pdfs.Synthetic(path, pages);
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] Zip(params (string Name, byte[] Bytes)[] members)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var member in members)
            {
                using var file = zip.CreateEntry(member.Name).Open();
                file.Write(member.Bytes);
            }
        return buffer.ToArray();
    }

    private static async Task<byte[]> EntryBytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private sealed class Host(
        string root,
        IPacketOfficeRenderer? renderer = null,
        string? folder = null
    ) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["paprika:DataDirectory"] = root,
                            ["paprika:Storage:Provider"] = "filesystem",
                            ["paprika:Mode"] = "simulation",
                            ["paprika:Operations:Mode"] = "local",
                            ["paprika:Connectors:folder:Kind"] = folder is null
                                ? null
                                : "folderIntake",
                            ["paprika:Connectors:folder:Root"] = folder,
                        }
                    )
            );
            if (renderer is not null)
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IPacketOfficeRenderer>();
                    services.AddSingleton(renderer);
                });
        }
    }

    private sealed class TestRenderer : IPacketOfficeRenderer
    {
        internal int Calls;
        internal bool Available;
        internal bool TimesOut;

        public Task<IReadOnlyList<OfficeRenderOutput>> RenderAsync(
            OfficeRenderInput input,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref Calls);
            if (TimesOut)
                throw new OperationCanceledException(
                    "The test Office renderer exceeded the intake deadline."
                );
            if (!Available)
                throw new PacketIntakeException("Local test renderer unavailable.", 503);
            var output = Path.Combine(input.ScratchDirectory, "sheet.pdf");
            Pdfs.Synthetic(output, ["BILL OF LADING Sheet fixture"]);
            input.ChargeExpansion?.Invoke(new FileInfo(output).Length);
            return Task.FromResult<IReadOnlyList<OfficeRenderOutput>>([
                new(output, 2, "Zebra", "test-renderer"),
            ]);
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
