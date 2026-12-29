using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace paprika.Tests;

public sealed class FolderScanTests : IDisposable
{
    private readonly ConnectorTestFixture fixture = new();
    private readonly string inbox;
    private readonly ConnectorIntake legacy;
    private readonly FolderScans scans;
    private static readonly FolderScanRequest Start = new("start", null, 0);

    public FolderScanTests()
    {
        inbox = Directory.CreateDirectory(Path.Combine(fixture.Root, "inbox")).FullName;
        fixture.SetConnector("inbox", "folderIntake", inbox);
        legacy = Intake(fixture.Store);
        scans = new(fixture.Store, fixture.Catalog, legacy);
    }

    private ConnectorIntake Intake(Store store) =>
        new(
            fixture.Catalog,
            new PacketIntake(
                store,
                new LibreOfficePacketRenderer(fixture.Config),
                NullLogger<PacketIntake>.Instance
            )
        );

    private FolderScans Restart()
    {
        var store = new Store(fixture.Config);
        return new(store, new ConnectorCatalog(fixture.Config), Intake(store));
    }

    private static FolderScanRequest Step(
        FolderScanStatus status,
        string action = "next",
        ConnectorImportRequest? selection = null
    ) => new(action, status.ScanId, status.Generation, selection);

    public void Dispose() => fixture.Dispose();

    private sealed class PausedRenderer : IPacketOfficeRenderer
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<OfficeRenderOutput>> RenderAsync(
            OfficeRenderInput input,
            CancellationToken cancellationToken
        )
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return []; // Intake rejects a document with no rendered pages.
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompetingOperatorCannotFinishFromPartialProgress(bool cancel)
    {
        File.WriteAllBytes(Path.Combine(inbox, "a-empty.pdf"), []);
        File.WriteAllText(Path.Combine(inbox, "b-paused.docx"), "Synthetic renderer input");
        var renderer = new PausedRenderer();
        var writer = new FolderScans(
            fixture.Store,
            fixture.Catalog,
            new ConnectorIntake(
                fixture.Catalog,
                new PacketIntake(fixture.Store, renderer, NullLogger<PacketIntake>.Instance)
            )
        );
        var initial = await scans.ApplyAsync("inbox", Start, default);
        using var stop = new CancellationTokenSource();
        var batch = writer.ApplyAsync("inbox", Step(initial), stop.Token);
        try
        {
            await renderer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The generation and first rejection are durable; the next outcome isn't.
            using var db = fixture.Store.Open();
            var (header, rows) = new FolderScanLedger(db, "inbox").Read();
            Assert.Equal(initial.Generation + 1, header!.Generation);
            Assert.Equal("rejected", rows[0].Status);
            Assert.Equal("pending", rows[1].Status);
            var busy = Assert.Throws<InvalidOperationException>(() =>
                scans.Status("INBOX", errorsOnly: true)
            );
            Assert.Contains("busy", busy.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scans.ApplyAsync("inbox", Step(initial, "finish"), default)
            );
        }
        finally
        {
            if (cancel)
                stop.Cancel();
            renderer.Resume.TrySetResult();
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch);
            else
                await batch;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scans.ApplyAsync("inbox", Step(initial, "finish"), default)
        );
        var refreshed = scans.Status("inbox");
        Assert.Equal(initial.Generation + 1, refreshed.Generation);
        Assert.Equal(cancel ? 1 : 2, refreshed.Counts.Rejected);
        Assert.Equal(cancel ? 1 : 0, refreshed.Counts.Remaining);
        Assert.Equal("This file is empty.", refreshed.Results[0].Error);
        if (!cancel)
            Assert.Equal(
                "The Office document did not produce any pages.",
                refreshed.Results[1].Error
            );
        var finished = await scans.ApplyAsync("inbox", Step(refreshed, "finish"), default);
        Assert.False(finished.Active);
        Assert.Equal(refreshed.Counts, finished.Counts);
        Assert.Empty(finished.Results);
    }

    [Fact]
    public async Task BeyondFirstHundredIncludesUnsupportedAndLegacyDuplicatesAcrossRestart()
    {
        var original = Path.Combine(inbox, "z.pdf");
        Pdfs.Synthetic(original, ["Fictional invoice"]);
        var previous = Assert.Single(await legacy.ImportAsync("inbox", new(), default));
        Assert.Equal("imported", previous.Status);
        for (var i = 0; i < 102; i++)
            File.WriteAllBytes(Path.Combine(inbox, $"empty-{i:D3}.pdf"), []);
        File.WriteAllText(Path.Combine(inbox, "zz.txt"), "Unsupported");
        var start = await scans.ApplyAsync("INBOX", Start, default);
        Assert.Equal(104, start.Counts.Total);
        Assert.Equal(1, start.Counts.Unsupported);
        Assert.Equal(103, start.Counts.Remaining);
        Assert.Equal(50, start.Results.Length);
        var batch = await scans.ApplyAsync("inbox", Step(start), default);
        Assert.Equal(3, batch.Counts.Remaining);
        var restarted = Restart();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            restarted.ApplyAsync("inbox", Step(start), default)
        );
        var resumed = await restarted.ApplyAsync("inbox", Step(restarted.Status("inbox")), default);
        Assert.Equal(0, resumed.Counts.Remaining);
        Assert.Equal(102, resumed.Counts.Rejected);
        Assert.Equal(1, resumed.Counts.Duplicate);
        Assert.Equal(2, restarted.Status("inbox", 3, true).Results.Length);
        Assert.Equal(previous.PacketId, restarted.Status("inbox", 3).Results[2].PacketId);
        Assert.Equal(104, Directory.GetFiles(inbox).Length);
        Assert.Single(fixture.Store.All());
    }

    [Fact]
    public async Task ChangesWaitForRescanMissingFilesRetryAndBindingCannotSwitch()
    {
        var path = Path.Combine(inbox, "first.pdf");
        var held = Path.Combine(fixture.Root, "held.pdf");
        var changed = Path.Combine(inbox, "second.pdf");
        Pdfs.Synthetic(path, ["Synthetic A"]);
        File.WriteAllBytes(changed, []);
        var start = await scans.ApplyAsync("inbox", Start, default);
        Assert.DoesNotContain(
            fixture.Root,
            System.Text.Json.JsonSerializer.Serialize(start, Contract.Json)
        );
        Assert.Throws<InvalidDataException>(() => scans.Status("inbox", 201));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            scans.ApplyAsync("inbox", Step(start, selection: new()), default)
        );
        fixture.SetConnector("inbox", "folderIntake", fixture.Root);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scans.ApplyAsync("inbox", Step(start), default)
        );
        fixture.SetConnector("inbox", "folderIntake", inbox);
        File.Move(path, held);
        File.Copy(held, changed, overwrite: true);
        File.Copy(held, Path.Combine(inbox, "added.pdf"));
        var batch = await scans.ApplyAsync("inbox", Step(start), default);
        Assert.Equal(1, batch.Counts.Changed);
        Assert.Equal(1, batch.Counts.Unavailable);
        Assert.Equal(2, batch.Counts.Total);
        Assert.Empty(fixture.Store.All());
        File.Move(held, path);
        var retry = await scans.ApplyAsync("inbox", Step(batch, "retryUnavailable"), default);
        Assert.Equal(1, retry.Counts.Imported);
        var finished = await scans.ApplyAsync("inbox", Step(retry, "finish"), default);
        Assert.Empty(finished.Results);
        Assert.Equal(retry.Counts, finished.Counts);
        var rescan = await scans.ApplyAsync("inbox", Step(finished, "start"), default);
        Assert.NotEqual(start.ScanId, rescan.ScanId);
        Assert.Equal(3, rescan.Counts.Remaining);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scans.ApplyAsync("inbox", Step(start), default)
        );
    }

    [Fact]
    public async Task CommitBeforeCheckpointRecoversWithoutSourceAndCompetingRequestsCannotAdvanceTwice()
    {
        var path = Path.Combine(inbox, "invoice.pdf");
        Pdfs.Synthetic(path, ["Synthetic invoice"]);
        async Task<bool> TryApply(string id, FolderScanRequest request)
        {
            try
            {
                await scans.ApplyAsync(id, request, default);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
        async Task Race(FolderScanRequest request)
        {
            var results = await Task.WhenAll(
                Task.Run(() => TryApply("inbox", request)),
                Task.Run(() => TryApply("INBOX", request))
            );
            Assert.Single(results, success => success);
        }
        await Race(Start);
        var started = scans.Status("inbox");
        using (var connection = fixture.Store.Open())
        {
            var ledger = new FolderScanLedger(connection, "inbox");
            var imported = await legacy.ImportFileAsync(
                "inbox",
                new(),
                new FileInfo(path),
                default,
                null,
                (key, candidate) => ledger.Stage(0, key, candidate)
            );
            Assert.Equal("imported", imported.Status);
        }
        File.Move(path, Path.Combine(fixture.Root, "held.pdf"));
        var recovered = Restart().Status("inbox");
        Assert.Equal(1, recovered.Counts.Imported);
        Assert.Equal(
            Assert.Single(fixture.Store.All()).Id,
            Assert.Single(recovered.Results).PacketId
        );
        await Race(Step(started));
        Assert.Equal(started.Generation + 1, scans.Status("inbox").Generation);
        Assert.Single(fixture.Store.All());
    }

    [Fact]
    public async Task DraftRequiresExactRevisionAndDefaultIsResolvedAtAcceptance()
    {
        Pdfs.Synthetic(Path.Combine(inbox, "example.pdf"), ["Synthetic draft"]);
        var catalog = fixture.Store.Workflows;
        var draft = catalog.Clone("workflow", "general-logistics", 1, 1, "Alternate simulation");
        var missing = new ConnectorImportRequest(draft.Id, draft.Version, true);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            scans.ApplyAsync("inbox", Start with { Selection = missing }, default)
        );
        var pinned = missing with { WorkflowRevision = draft.Revision };
        var started = await scans.ApplyAsync("inbox", Start with { Selection = pinned }, default);
        Assert.Equal(pinned, Restart().Status("inbox").Selection);
        draft = catalog.Edit(
            "workflow",
            draft.Id,
            draft.Version,
            draft with
            {
                Name = "Changed simulation",
            }
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scans.ApplyAsync("inbox", Step(started), default)
        );
        Assert.Empty(fixture.Store.All());
        var finished = await scans.ApplyAsync("inbox", Step(started, "finish"), default);
        var useDefault = await scans.ApplyAsync("inbox", Step(finished, "start"), default);
        var published = catalog.Publish("workflow", draft.Id, draft.Version, draft.Revision);
        catalog.SetDefault(new(published.Id, published.Version));
        var result = await scans.ApplyAsync("inbox", Step(useDefault), default);
        Assert.Equal(1, result.Counts.Imported);
        Assert.Equal(published.Id, Assert.Single(fixture.Store.All()).EffectiveWorkflow.Id);
        finished = await scans.ApplyAsync("inbox", Step(result, "finish"), default);
        var explicitVersion = new ConnectorImportRequest("general-logistics", 1);
        var exact = await scans.ApplyAsync(
            "inbox",
            Step(finished, "start", explicitVersion),
            default
        );
        var exactResult = await scans.ApplyAsync("inbox", Step(exact), default);
        Assert.Equal(
            "general-logistics",
            fixture.Store.Get(Assert.Single(exactResult.Results).PacketId!)!.EffectiveWorkflow.Id
        );
    }

    [Fact]
    public async Task OfflineAndReboundRootsExposeOnlyCountsAndCanBeFinishedBeforeFreshStart()
    {
        Pdfs.Synthetic(Path.Combine(inbox, "first.pdf"), ["Synthetic original"]);
        var original = await scans.ApplyAsync("inbox", Start, default);
        var held = Path.Combine(fixture.Root, "held");
        Directory.Move(inbox, held);
        var offline = Restart().Status("inbox");
        Assert.Equal(original.ScanId, offline.ScanId);
        Assert.Equal(original.Counts, offline.Counts);
        Assert.NotNull(offline.BlockedReason);
        Assert.Null(offline.Selection);
        Assert.Empty(offline.Results);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            scans.ApplyAsync("inbox", Step(offline), default)
        );
        var retired = await scans.ApplyAsync("inbox", Step(offline, "finish"), default);
        Assert.False(retired.Active);
        Assert.False(Directory.Exists(inbox));
        Directory.Move(held, inbox);
        var second = await scans.ApplyAsync("inbox", Step(retired, "start"), default);
        var replacement = Directory
            .CreateDirectory(Path.Combine(fixture.Root, "replacement"))
            .FullName;
        Pdfs.Synthetic(Path.Combine(replacement, "second.pdf"), ["Synthetic replacement"]);
        fixture.SetConnector("inbox", "folderIntake", replacement);
        var rebound = scans.Status("INBOX");
        Assert.Equal(second.Counts, rebound.Counts);
        Assert.NotNull(rebound.BlockedReason);
        Assert.Null(rebound.Selection);
        Assert.Empty(rebound.Results);
        foreach (var action in new[] { "next", "retryUnavailable", "start" })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scans.ApplyAsync("inbox", Step(rebound, action), default)
            );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scans.ApplyAsync("inbox", Step(offline, "finish"), default)
        );
        Assert.Empty(fixture.Store.All());
        retired = await scans.ApplyAsync("inbox", Step(rebound, "finish"), default);
        Assert.Null(retired.Selection);
        var fresh = await scans.ApplyAsync("inbox", Step(retired, "start"), default);
        Assert.Null(fresh.BlockedReason);
        Assert.Equal("second.pdf", Assert.Single(fresh.Results).Name);
        Assert.Equal(1, (await scans.ApplyAsync("inbox", Step(fresh), default)).Counts.Imported);
        Assert.Single(Directory.GetFiles(inbox));
        Assert.Single(Directory.GetFiles(replacement));
    }

    [Fact]
    public async Task RejectionsKeepSafeReasonsAndBoundedZipOccurrencesWithoutMemberPaths()
    {
        File.WriteAllBytes(Path.Combine(inbox, "empty.pdf"), []);
        using (
            var zip = System.IO.Compression.ZipFile.Open(
                Path.Combine(inbox, "example.zip"),
                System.IO.Compression.ZipArchiveMode.Create
            )
        )
        {
            zip.CreateEntry("../hidden/first.pdf");
            zip.CreateEntry("hidden/empty.pdf");
            zip.CreateEntry("hidden/nested.zip");
            zip.CreateEntry("hidden/last.pdf");
        }
        var started = await scans.ApplyAsync("inbox", Start, default);
        await scans.ApplyAsync("inbox", Step(started), default);
        var issues = Restart().Status("inbox", errorsOnly: true);
        Assert.Equal(2, issues.Counts.Rejected);
        Assert.Equal("This file is empty.", issues.Results[0].Error);
        var error = Assert.IsType<string>(issues.Results[1].Error);
        Assert.Contains("Entry 1: The ZIP entry has an unsafe path", error);
        Assert.Contains("Entry 2: This ZIP entry is empty.", error);
        Assert.Contains("nested ZIP files are not supported", error);
        Assert.Contains("1 more not shown", error);
        Assert.DoesNotContain("hidden", error);
        Assert.DoesNotContain("Entry 4", error);
        Assert.True(error.Length <= 512);
        Assert.Empty(fixture.Store.All());
    }

    [Fact]
    public async Task OverflowRejectsEntireObservationAndCancellationDoesNotCreateAScan()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scans.ApplyAsync("inbox", Start, new CancellationToken(true))
        );
        Pdfs.Synthetic(Path.Combine(inbox, "first.pdf"), ["Synthetic overflow"]);
        for (var i = 0; i < 10000; i++)
            File.WriteAllBytes(Path.Combine(inbox, $"ignore-{i}.txt"), []);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            scans.ApplyAsync("inbox", Start, default)
        );
        Assert.Null(scans.Status("inbox").ScanId);
        Assert.Empty(fixture.Store.All());
    }
}
