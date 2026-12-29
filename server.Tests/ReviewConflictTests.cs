using System.Net;
using System.Net.Http.Json;
using Xunit;
using static paprika.Tests.ApprovedFieldExportTests;

namespace paprika.Tests;

public sealed class ReviewConflictTests
{
    [Fact]
    public async Task IncompleteSplitRollsBackAndOnlyValidationAllowsDraftRecovery()
    {
        await using var app = new ExportFactory();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-paprika", "1");
        var packet = app.AddPacket(
            Definition(),
            includeExcludedDocument: true,
            invoiceText: "Continuation page without a number"
        );
        packet.Documents =
        [
            new Document { Type = "invoice", PageIds = [packet.Pages[0].Id, packet.Pages[1].Id] },
        ];
        app.Store.Save(packet);
        ExtractionPlatform.RunConfigured(app.Store, packet);
        var original = ExtractionPlatform.Current(app.Store, packet)!;
        Assert.Empty(ExtractionPlatform.Blockers(packet, original));
        var review = $"/api/packets/{packet.Id}/review";
        var extraction = $"/api/extraction/{packet.Id}";
        var split = new ReviewRequest(
            packet.Revision,
            packet
                .Pages.Select(page => new Document { Type = "invoice", PageIds = [page.Id] })
                .ToList(),
            true
        );
        using var rejected = await client.PutAsJsonAsync(review, split);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var conflict = (await rejected.Content.ReadFromJsonAsync<ReviewConflict>())!;
        Assert.Equal("extractionIncomplete", conflict.Reason);
        Assert.Equal(packet.Revision, conflict.Revision);
        Assert.NotEmpty(conflict.Error);
        var unchanged = app.Store.Get(packet.Id)!;
        Assert.Equal(packet.Revision, unchanged.Revision);
        Assert.Equal(packet.Documents[0].PageIds, Assert.Single(unchanged.Documents).PageIds);
        var history = (await client.GetFromJsonAsync<ExtractionHistoryResponse>(extraction))!;
        Assert.Equal(original.Id, Assert.Single(history.Runs).Id);

        using var draft = await client.PutAsJsonAsync(review, split with { Approve = false });
        draft.EnsureSuccessStatusCode();
        var saved = (await draft.Content.ReadFromJsonAsync<PacketResponse>())!;
        Assert.Equal(packet.Revision + 1, saved.Revision);
        Assert.Equal(2, saved.Documents.Count);
        using var stale = await client.PutAsJsonAsync(review, split);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Null((await stale.Content.ReadFromJsonAsync<ReviewConflict>())!.Reason);

        var run = (await client.GetFromJsonAsync<ExtractionHistoryResponse>(extraction))!;
        using var corrected = await client.PostAsJsonAsync(
            $"{extraction}/corrections",
            new ExtractionCorrection(
                saved.Revision,
                run.CurrentConfiguredRunId!,
                saved.Documents[0].Id,
                "invoice",
                "SAMPLE-42",
                "Checked against the source.",
                [],
                "transcription"
            )
        );
        corrected.EnsureSuccessStatusCode();
        var next = (
            await corrected.Content.ReadFromJsonAsync<ExtractionCorrectionResponse>()
        )!.Packet;
        using var approved = await client.PutAsJsonAsync(
            review,
            new ReviewRequest(next.Revision, next.Documents, true)
        );
        approved.EnsureSuccessStatusCode();
        Assert.Equal("approved", app.Store.Get(packet.Id)!.Status);
    }
}
