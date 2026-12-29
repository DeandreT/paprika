using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace paprika.Tests;

public sealed partial class GraphMailboxCoreTests : IDisposable
{
    private const string Prefix = "paprika:Connectors:mail:";
    private const string Hidden = "opaque-message-id";
    private const string Cursor = "https://graph.microsoft.com/private-delta";
    private readonly string root = Directory.CreateTempSubdirectory("paprika-mail-").FullName;
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly Clock clock = new();
    private readonly Mail mail = new();
    private readonly IConfigurationRoot config;
    private Store store = null!;
    private GraphMailboxLedger ledger = null!;
    private GraphMailboxSync sync = null!;

    public GraphMailboxCoreTests()
    {
        config = new ConfigurationBuilder().AddInMemoryCollection(Settings(root)).Build();
        var path = Path.Combine(root, "source.pdf");
        Pdfs.Synthetic(path, ["Synthetic shipment 123"]);
        mail.Document = File.ReadAllBytes(path);
        Restart();
    }

    private static Dictionary<string, string?> Settings(string directory) =>
        new()
        {
            ["paprika:DataDirectory"] = directory,
            ["paprika:Mode"] = "simulation",
            [Prefix + "Kind"] = "graphMailbox",
            [Prefix + "Enabled"] = "true",
            [Prefix + "IncludeHistory"] = "true",
            [Prefix + "TenantId"] = "11111111-1111-1111-1111-111111111111",
            [Prefix + "ClientId"] = "22222222-2222-2222-2222-222222222222",
            [Prefix + "Mailbox"] = "shared@example.invalid",
            [Prefix + "Folder"] = "inbox",
            [Prefix + "WorkflowId"] = "general-logistics",
            [Prefix + "WorkflowVersion"] = "1",
        };

    private void Restart()
    {
        store = new(config, clock: clock);
        ledger = new(store, keys, new OperationsPlatformStore(store, config));
        var intake = new PacketIntake(
            store,
            new LibreOfficePacketRenderer(config),
            NullLogger<PacketIntake>.Instance
        );
        sync = new(store, new(config), ledger, new(store, intake, ledger), keys, (_, _) => mail);
    }

    private Task<GraphMailboxStatus> Run(GraphSyncAction action = GraphSyncAction.Sync) =>
        sync.RunAsync("mail", action, "operator", default);

    [Theory]
    [InlineData("Enabled", null, 404)]
    [InlineData("Enabled", "false", 404)]
    [InlineData("IncludeHistory", null, 400)]
    [InlineData("IncludeHistory", "false", 400)]
    [InlineData("TenantId", "common", 400)]
    [InlineData("Mailbox", "https://example.invalid", 400)]
    [InlineData("Folder", "", 400)]
    [InlineData("MaxAttachments", "51", 400)]
    [InlineData("MaxMessageBytes", "26214401", 400)]
    [InlineData("MaxAttachmentBytes", "0", 400)]
    [InlineData("WorkflowVersion", null, 400)]
    public async Task InvalidOrDisabledConfigurationMakesNoCalls(
        string field,
        string? value,
        int code
    )
    {
        config[Prefix + field] = value;
        var denied = await Assert.ThrowsAsync<WorkflowException>(() => Run());
        Assert.Equal(code, denied.Code);
        Assert.Empty(mail.Cursors);
    }

    [Fact]
    public async Task DraftWorkflowAndMissingServerCredentialFailClosed()
    {
        config[Prefix + "WorkflowId"] = "invoice-processing";
        Assert.Equal("WorkflowUnavailable", (await Run()).Failure);
        Assert.Empty(mail.Cursors);
        var catalog = new ConnectorCatalog(config);
        using var client = new GraphMailboxClient(catalog);
        var source = GraphMailboxOptions.Read(catalog, "mail").Source;
        var error = Assert.Throws<GraphMailboxException>(() => client.Create("mail", source));
        Assert.Equal(GraphFailure.Configuration, error.Failure);
    }

    [Fact]
    public async Task PacketAndReceiptSurviveFailureWritingPagePositionWithoutAnotherDownload()
    {
        Sql(
            """
            CREATE TRIGGER interrupt_position BEFORE UPDATE ON mailbox_sync
            WHEN EXISTS(SELECT 1 FROM mailbox_receipts)
            BEGIN SELECT RAISE(ABORT, 'interrupted after packet commit'); END;
            """
        );
        await Assert.ThrowsAsync<SqliteException>(() => Run());
        var first = Assert.Single(store.All());
        Assert.True(first.MailboxReviewRequired);
        Assert.Equal(first.Id, Assert.Single(sync.Status("mail").Receipts).PacketId);
        Assert.Equal(1, sync.Status("mail").PendingMessages);
        Sql("DROP TRIGGER interrupt_position");
        Restart();
        config[Prefix + "PageSize"] = "2";
        config[Prefix + "ClientId"] = "33333333-3333-3333-3333-333333333333";
        var resumed = await Run();
        Assert.Equal("current", resumed.State);
        Assert.Equal(first.Id, Assert.Single(resumed.Receipts).PacketId);
        Assert.Single(store.All());
        Assert.Single(mail.Cursors);
        Assert.Single(mail.Downloads);
        Assert.Equal(1, mail.Lists);
    }

    [Fact]
    public async Task ThrottleHoldsThePageAcrossRestartAndControlsEvenExplicitRetry()
    {
        var until = clock.GetUtcNow().AddMinutes(8);
        mail.DownloadError = new(GraphFailure.Throttled, new(until));
        var failed = await Run();
        Assert.Equal("waiting", failed.State);
        Assert.Equal(until, failed.NotBefore);
        Assert.Empty(failed.Receipts);
        var json =
            JsonSerializer.Serialize(failed)
            + JsonSerializer.Serialize(ledger.Load(failed.SourceKey));
        Assert.DoesNotContain(Hidden, json);
        Assert.DoesNotContain("graph.microsoft.com", json);
        Assert.DoesNotContain("shared@example.invalid", json);
        Restart();
        mail.DownloadError = null;
        clock.Now = until.AddSeconds(-1);
        Assert.Equal("waiting", (await Run(GraphSyncAction.Retry)).State);
        Assert.Single(mail.Downloads);
        clock.Now = until;
        Assert.Equal("current", (await Run()).State);
        Assert.Single(mail.Cursors);
        Assert.Equal(2, mail.Downloads.Count);
        mail.Messages = [new("later", false)];
        mail.DownloadError = new(GraphFailure.Transient);
        Assert.Equal(until.AddSeconds(30), (await Run()).NotBefore);
    }

    [Fact]
    public async Task ServerPageAndFileCountsRemainBoundedWhenTheProviderReturnsMore()
    {
        config[Prefix + "PageSize"] = "1";
        config[Prefix + "MaxAttachments"] = "1";
        mail.Messages = [new("one", false), new("two", false)];
        mail.Parts = [Part("b"), Part("a")];
        var page = await Run();
        Assert.Equal("more", page.State);
        Assert.Equal(1, page.PendingMessages);
        Assert.Equal("limit", Assert.Single(page.Receipts).Attachments[1].Status);
        Restart();
        var done = await Run();
        Assert.Equal("current", done.State);
        Assert.Equal(2, done.Receipts.Length);
        Assert.Equal(new[] { "a", "a" }, mail.Downloads);
        Assert.Single(mail.Cursors);
        var earlier = sync.Status("mail", done.Receipts[0].Sequence);
        Assert.Equal(page.Receipts[0].PacketId, Assert.Single(earlier.Receipts).PacketId);
    }

    [Fact]
    public async Task ExpirationRequiresExplicitHistoryResetAndKeepsOriginalOccurrences()
    {
        var first = Assert.Single((await Run()).Receipts);
        mail.DeltaError = new(GraphFailure.CursorExpired);
        Assert.Equal("resyncRequired", (await Run()).State);
        mail.DeltaError = null;
        Assert.Equal("resyncRequired", (await Run()).State);
        await Assert.ThrowsAsync<WorkflowException>(() => Run(GraphSyncAction.Retry));
        var reset = await Run(GraphSyncAction.Resync);
        Assert.Equal(first.PacketId, Assert.Single(reset.Receipts).PacketId);
        Assert.Equal(new string?[] { null, Cursor, null }, mail.Cursors);
        Assert.Single(mail.Downloads);
        await Assert.ThrowsAsync<WorkflowException>(() => Run(GraphSyncAction.Resync));
    }

    [Fact]
    public async Task UnfinishedDownloadCannotDisappearWhenAttachmentListChangesOnRetry()
    {
        mail.DownloadError = new(GraphFailure.Transient);
        var waiting = await Run();
        Restart();
        clock.Now = waiting.NotBefore!.Value;
        mail.DownloadError = null;
        mail.Parts = [];
        var missing = await Run();
        Assert.Equal("blocked", missing.State);
        Assert.Equal("NotFound", missing.Failure);
        Assert.Equal(1, missing.PendingMessages);
        Assert.Empty(missing.Receipts);
        mail.Parts = [Part("a")];
        Assert.Equal("imported", Assert.Single((await Run(GraphSyncAction.Retry)).Receipts).Status);
    }

    [Fact]
    public async Task MissingWorkIsNotConsumedUntilMatchingAcknowledgement()
    {
        mail.DownloadError = new(GraphFailure.NotFound);
        var blocked = await Run();
        Assert.Equal("blocked", blocked.State);
        Assert.NotNull(blocked.PendingMessageKey);
        Assert.Equal("blocked", (await Run()).State);
        Assert.Single(mail.Downloads);
        await Assert.ThrowsAsync<WorkflowException>(() =>
            sync.RunAsync("mail", GraphSyncAction.AcknowledgeMissing, "operator", default, "wrong")
        );
        var result = await sync.RunAsync(
            "mail",
            GraphSyncAction.AcknowledgeMissing,
            "operator",
            default,
            blocked.MissingAcknowledgementId
        );
        Assert.Equal("missingAcknowledged", Assert.Single(result.Receipts).Status);
        Assert.Equal("current", result.State);
        Assert.Empty(store.All());
    }

    [Fact]
    public async Task SourceLocksAreExclusiveAndDifferentFoldersDoNotShareProgress()
    {
        var source = sync.Status("mail").SourceKey;
        using (ledger.Acquire(source))
        {
            Assert.Equal(409, (await Assert.ThrowsAsync<WorkflowException>(() => Run())).Code);
            Assert.Empty(mail.Cursors);
        }
        await Run();
        config[Prefix + "Folder"] = "another";
        var other = await Run();
        Assert.NotEqual(source, other.SourceKey);
        Assert.Null(Assert.Single(Assert.Single(other.Receipts).Attachments).DuplicateOfPacketId);
        config[Prefix + "Folder"] = "inbox";
        Assert.Equal(source, (await Run()).SourceKey);
        Assert.Equal(new string?[] { null, null, Cursor }, mail.Cursors);
        Assert.Equal(2, store.All().Count());
    }

    [Fact]
    public async Task EmptyPageTombstonesLateAttachmentsAndCaseDistinctCopiesAreNotConflated()
    {
        mail.Messages = [];
        mail.Terminal = false;
        Assert.Equal("more", (await Run()).State);
        mail.Terminal = true;
        mail.Messages = [new(Hidden, true), new(Hidden, false), new(Hidden, false)];
        var first = await Run();
        Assert.Contains(first.Receipts, r => r.Status == "removed");
        var imported = Assert.Single(first.Receipts, r => r.Status == "imported");
        Assert.Single(mail.Downloads);
        mail.Messages = [new(Hidden, false)];
        mail.Parts = [Part("A"), Part("a")];
        var added = (await Run()).Receipts[0];
        Assert.Equal(imported.MessageKey, added.MessageKey);
        Assert.Equal(imported.PacketId, Assert.Single(added.Attachments).DuplicateOfPacketId);
        mail.Messages = [new(Hidden.ToUpperInvariant(), false)];
        var copy = (await Run()).Receipts[0];
        Assert.NotEqual(imported.MessageKey, copy.MessageKey);
        Assert.NotEqual(imported.PacketId, copy.PacketId);
        Assert.Equal(2, copy.Attachments.Length);
        Assert.All(copy.Attachments, item =>
            Assert.Equal(imported.PacketId, item.DuplicateOfPacketId)
        );
        Assert.Equal(3, store.All().Count());
    }

    [Fact]
    public async Task OnlyEligibleFilesAreReadAndAnInvalidSiblingDoesNotDiscardValidBytes()
    {
        config[Prefix + "MaxAttachmentBytes"] = mail.Document.Length.ToString();
        config[Prefix + "MaxMessageBytes"] = (mail.Document.Length + 10).ToString();
        mail.Parts =
        [
            Part("a") with
            {
                IsInline = true,
            },
            Part("b") with
            {
                Kind = GraphAttachmentKind.Reference,
            },
            Part("c") with
            {
                Name = "note.txt",
            },
            Part("d") with
            {
                Size = mail.Document.Length + 1,
            },
            Part("e"),
            Part("f") with
            {
                Name = "../valid.pdf",
            },
            Part("g") with
            {
                Size = 10,
            },
        ];
        mail.Invalid = "e";
        var receipt = Assert.Single((await Run()).Receipts);
        Assert.Equal(
            new[]
            {
                "inline",
                "nonDocument",
                "unsupported",
                "tooLarge",
                "rejected",
                "imported",
                "limit",
            },
            receipt.Attachments.Select(item => item.Status)
        );
        Assert.Equal(new[] { "e", "f" }, mail.Downloads);
        var file = Assert.Single(Assert.Single(store.All()).Attachments);
        Assert.Equal("valid.pdf", file.Name);
        Assert.Equal(file.Id, receipt.Attachments[5].AttachmentId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAcceptedArchivesSpendThePageBudgetAcrossRestartAndDelta(bool invalidEntry)
    {
        var path = Path.Combine(root, "full.pdf");
        Pdfs.Synthetic(path, Enumerable.Repeat("Shipment", 250).ToArray());
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var pdf = zip.CreateEntry("full.pdf").Open())
                pdf.Write(File.ReadAllBytes(path));
            if (invalidEntry)
            {
                using var text = zip.CreateEntry("note.txt").Open();
                text.Write("unsupported"u8);
            }
        }
        mail.Files["a"] = buffer.ToArray();
        mail.Parts =
        [
            Part("c") with
            {
                Name = "C.pdf",
            },
            Part("a") with
            {
                Name = "A.zip",
            },
            Part("b") with
            {
                Name = "B.pdf",
            },
        ];

        var first = await Run();
        Assert.Equal("current", first.State);
        var receipt = Assert.Single(first.Receipts);
        Assert.Equal("imported", receipt.Status);
        Assert.Equal(
            invalidEntry
                ? new[] { "rejected", "imported", "imported" }
                : new[] { "imported", "rejected", "rejected" },
            receipt.Attachments.Select(item => item.Status)
        );
        Restart();
        var replay = await Run();
        Assert.Equal("current", replay.State);
        var saved = Assert.Single(replay.Receipts);
        Assert.Equal(receipt.Sequence, saved.Sequence);
        Assert.Equal(receipt.Attachments, saved.Attachments);
        var packet = Assert.Single(store.All());
        Assert.Equal(receipt.PacketId, packet.Id);
        Assert.Equal(
            invalidEntry ? new[] { "B.pdf", "C.pdf" } : new[] { "A.zip" },
            packet.Attachments.Select(file => file.Name)
        );
        Assert.Equal(invalidEntry ? 2 : 250, packet.Sources.Sum(source => source.PageCount));
        Assert.Equal(
            packet.Attachments.Select(file => file.Id),
            saved
                .Attachments.Where(item => item.Status == "imported")
                .Select(item => item.AttachmentId)
        );
        Assert.Equal(new string?[] { null, Cursor }, mail.Cursors);
        Assert.Equal(new[] { "a", "b", "c" }, mail.Downloads);
    }

    [Fact]
    public async Task FailedCommitAfterRemovingInvalidFileLeavesTheWholeMessagePending()
    {
        mail.Parts = [Part("a"), Part("b")];
        mail.Invalid = "a";
        Sql(
            "CREATE TRIGGER pause_import BEFORE INSERT ON packets BEGIN SELECT RAISE(ABORT, 'paused'); END;"
        );
        var paused = await Run();
        Assert.Equal("waiting", paused.State);
        Assert.Equal(1, paused.PendingMessages);
        Assert.Empty(paused.Receipts);
        Assert.Empty(store.All());

        Sql("DROP TRIGGER pause_import");
        Restart();
        clock.Now = paused.NotBefore!.Value;
        var receipt = Assert.Single((await Run()).Receipts);
        Assert.Equal(
            new[] { "rejected", "imported" },
            receipt.Attachments.Select(item => item.Status)
        );
        Assert.Equal(Assert.Single(store.All()).Id, receipt.PacketId);
    }

    [Fact]
    public async Task SharedHostRestrictsSyncAndStatusAndChecksWorkflowForProvenance()
    {
        await using var app = new SharedApp(Path.Combine(root, "shared"), mail);
        using var client = app.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        const string path = "/api/connectors/mail";
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.PostAsync(path + "/sync", null)).StatusCode
        );
        client.DefaultRequestHeaders.Authorization = new("Bearer", SharedApp.Reviewer);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.GetAsync(path + "/status")).StatusCode
        );
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.PostAsync(path + "/sync", null)).StatusCode
        );
        Assert.Empty(mail.Cursors);
        client.DefaultRequestHeaders.Authorization = new("Bearer", SharedApp.Admin);
        using var response = await client.PostAsync(path + "/sync", null);
        response.EnsureSuccessStatusCode();
        var status = JsonSerializer.Deserialize<GraphMailboxStatus>(
            await response.Content.ReadAsStringAsync(),
            Contract.Json
        )!;
        var url = $"/api/packets/{Assert.Single(status.Receipts).PacketId}/mailbox-source";
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        var locatorUrl = $"{path}/receipts/{status.Receipts[0].Sequence}/locator";
        using var locator = await client.GetAsync(locatorUrl);
        locator.EnsureSuccessStatusCode();
        Assert.True(locator.Headers.CacheControl?.NoStore);
        Assert.Contains(Hidden, await locator.Content.ReadAsStringAsync());
        mail.Messages = [new("missing", false)];
        mail.DownloadError = new(GraphFailure.NotFound);
        using var interrupted = await client.PostAsync(path + "/sync", null);
        var missing = JsonSerializer.Deserialize<GraphMailboxStatus>(
            await interrupted.Content.ReadAsStringAsync(),
            Contract.Json
        )!;
        var pending = $"{path}/pending/{missing.PendingEventId}/locator";
        var decision = $"{path}/acknowledge-missing/{missing.MissingAcknowledgementId}";
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(pending)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", SharedApp.Reviewer);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(locatorUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(pending)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(decision, null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.PostAsync(path + "/recover-wait/test", null)).StatusCode
        );
        client.DefaultRequestHeaders.Authorization = new("Bearer", SharedApp.Admin);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(decision, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(decision, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(pending)).StatusCode);
    }

    private void Sql(string sql)
    {
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, true);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static GraphAttachment Part(string id) =>
        new(id, "document.pdf", GraphAttachmentKind.File, false, null);

    private sealed class Mail : IGraphMailboxTransport
    {
        internal byte[] Document = [];
        internal Dictionary<string, byte[]> Files = [];
        internal GraphMessage[] Messages = [new(Hidden, false)];
        internal GraphAttachment[] Parts = [Part("a")];
        internal List<string?> Cursors = [];
        internal List<string> Downloads = [];
        internal int Lists;
        internal string? Invalid;
        internal bool Terminal = true;
        internal GraphMailboxException? DeltaError;
        internal GraphMailboxException? DownloadError;
        internal Exception? ListingError;
        internal HashSet<string> Oversized = [];
        internal HashSet<string> HeaderOnly = [];
        internal List<int> Limits = [];

        public Task<GraphDeltaPage> ReadDeltaAsync(
            string? cursor,
            int pageSize,
            CancellationToken ct
        )
        {
            Cursors.Add(cursor);
            if (DeltaError is not null)
                throw DeltaError;
            return Task.FromResult(new GraphDeltaPage(Messages, Cursor, Terminal));
        }

        public async IAsyncEnumerable<GraphAttachment> ReadAttachmentsAsync(
            string messageId,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            Lists++;
            await Task.Yield();
            foreach (var part in Parts)
                yield return part;
            if (ListingError is not null)
                throw ListingError;
        }

        public Task<byte[]> ReadFileAsync(
            string messageId,
            string attachmentId,
            int maximumBytes,
            CancellationToken ct
        )
        {
            Downloads.Add(attachmentId);
            Limits.Add(maximumBytes);
            if (Oversized.Contains(attachmentId))
                throw new GraphMailboxException(GraphFailure.TooLarge, default, maximumBytes + 1);
            if (HeaderOnly.Contains(attachmentId))
                throw new GraphMailboxException(GraphFailure.TooLarge);
            if (DownloadError is not null)
                throw DownloadError;
            var bytes =
                attachmentId == Invalid
                    ? "broken"u8.ToArray()
                    : Files.GetValueOrDefault(attachmentId, Document);
            return bytes.Length <= maximumBytes
                ? Task.FromResult(bytes)
                : throw new GraphMailboxException(GraphFailure.TooLarge);
        }
    }

    private sealed class SharedApp(string directory, Mail mail) : WebApplicationFactory<Program>
    {
        internal const string Admin = "synthetic-administrator-for-mailbox-tests";
        internal const string Reviewer = "synthetic-reviewer-for-mailbox-tests";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(
                (_, sources) =>
                {
                    var values = Settings(directory);
                    values["paprika:Operations:Mode"] = "shared";
                    values["paprika:Operations:Users:0:Name"] = "operator";
                    values["paprika:Operations:Users:0:Token"] = Admin;
                    values["paprika:Operations:Users:0:Roles:0"] = "administrator";
                    values["paprika:Operations:Users:1:Name"] = "reviewer";
                    values["paprika:Operations:Users:1:Token"] = Reviewer;
                    values["paprika:Operations:Users:1:Roles:0"] = "reviewer";
                    values["paprika:Operations:Users:1:Workflows:0"] = "another-workflow";
                    sources.Sources.Clear();
                    sources.AddInMemoryCollection(values);
                }
            );
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<Func<string, GraphMailboxSource, IGraphMailboxTransport>>();
                services.AddSingleton<Func<string, GraphMailboxSource, IGraphMailboxTransport>>(
                    (_, _) => mail
                );
            });
        }
    }
}
