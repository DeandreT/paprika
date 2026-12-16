using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static paprika.Tests.LocalPaperworkTests;

namespace paprika.Tests;

public sealed partial class GraphMailboxJourneyTests
{
    private const string Connector = "/api/connectors/mail";

    [Fact]
    public async Task MailPaperworkRequiresReviewAndOnlyTheApprovedRevisionReachesTheSimulator()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var fixture = new MailboxFixture();
        fixture.Page(Start, Delta, Shipping, Billing);
        await using var app = new MailApp(fixture);
        using var client = app.Open();
        var settings = await Get<ConfigResponse>(client, "/api/config", ct);
        Assert.Equal("simulation", settings.Mode);
        Assert.False(settings.OcrConfigured);
        Assert.False(settings.ClassifierConfigured);
        await PublishWorkflow(client, ct);

        var sync = await Sync(client, "current", ct);
        Assert.Equal(2, sync.Receipts.Length);
        Assert.Equal(2, sync.Receipts.Select(r => r.MessageKey).Distinct().Count());
        Assert.Equal(2, (await Get<PacketResponse[]>(client, "/api/packets", ct)).Length);
        var shipping = ReceiptFor(sync, Shipping, "private-a", "private-b", "private-logo");
        var billing = ReceiptFor(sync, Billing, "private-invoice");
        Assert.Null(Assert.Single(shipping.Attachments, a => a.Status == "inline").AttachmentId);
        var packet = await CheckPacket(
            client,
            shipping,
            ct,
            ("proof.pdf", fixture.Pod),
            ("lading.pdf", fixture.Bol)
        );
        var invoice = await CheckPacket(client, billing, ct, ("billing.pdf", fixture.Invoice));
        Assert.Equal(3, fixture.Downloads.Count);
        await CheckInvoice(client, invoice, ct);
        await ReviewAndDeliver(client, packet, ct);
        Assert.Empty(
            await Get<DeliveryResponse[]>(client, $"/api/packets/{invoice.Id}/deliveries", ct)
        );
    }

    [Fact]
    public async Task UnmatchedPrintedShipmentStaysInHumanReviewWithoutDelivery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        using var fixture = new MailboxFixture(invoiceShipment: "000047");
        fixture.Page(Start, Delta, Billing);
        await using var app = new MailApp(fixture);
        using var client = app.Open();
        await PublishWorkflow(client, ct);
        var sync = await Sync(client, "current", ct);
        var receipt = ReceiptFor(sync, Billing, "private-invoice");
        var packet = await CheckPacket(client, receipt, ct, ("billing.pdf", fixture.Invoice));
        var invoice = Assert.Single(packet.Documents);
        Assert.Equal("invoice", invoice.Type);
        Assert.Empty(invoice.BusinessReference);
        Assert.Contains(packet.IdentifierCandidates, c =>
            c.Kind == "shipment" && c.Value == "000047"
        );
        var review = await Get<ReferenceReview>(
            client,
            $"/api/references/packets/{packet.Id}/review?revision={packet.Revision}",
            ct
        );
        var missing = Assert.Single(review.Results);
        Assert.Equal(invoice.Id, missing.DocumentId);
        Assert.Equal("000047", missing.Reference);
        Assert.Equal("notFound", missing.Status);
        Assert.Empty(missing.Matches);
        Assert.False(review.AllVerified);
        Assert.False(review.CanRelease);
        Assert.Equal("approval", review.ReleaseBlocker);
        await AssertWithheld(client, packet, ct);
        using var export = await client.GetAsync($"/api/packets/{packet.Id}/export", ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, export.StatusCode);
    }

    [Fact]
    public async Task PartialPageResumesAfterRestartAndReplayIsDistinctFromForwardedContent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var fixture = new MailboxFixture { DenyInvoice = true };
        fixture.Page(Start, Next, Filters, Oversized);
        fixture.Page(Next, Delta, Shipping, Billing);
        fixture.Page(Delta, Later, Shipping, Billing);
        fixture.Page(Later, ForwardDelta, Forward);

        GraphReceipt first;
        string source;
        await using (var app = new MailApp(fixture))
        {
            using var client = app.Open();
            await PublishWorkflow(client, ct);
            var filtered = await Sync(client, "more", ct);
            source = filtered.SourceKey;
            Assert.Equal(2, filtered.Receipts.Length);
            var ignored = ReceiptFor(filtered, Filters, "private-item", "private-text");
            Assert.Equal("ignored", ignored.Status);
            Assert.Equal(
                ["nonDocument", "unsupported"],
                ignored.Attachments.Select(a => a.Status).Order()
            );
            var rejected = ReceiptFor(filtered, Oversized, "private-broken", "private-large");
            Assert.Equal("rejected", rejected.Status);
            Assert.Equal(["rejected", "tooLarge"], rejected.Attachments.Select(a => a.Status));
            Assert.All(filtered.Receipts, r => Assert.Null(r.PacketId));
            Assert.Equal(
                $"messages/{Oversized}/attachments/private-broken/$value",
                Assert.Single(fixture.Downloads)
            );
            fixture.Downloads.Clear();
            Assert.Empty(await Get<PacketResponse[]>(client, "/api/packets", ct));
            CheckCursor(app, source, Next);

            var interrupted = await Sync(client, "blocked", ct);
            Assert.Equal(1, interrupted.PendingMessages);
            Assert.Equal(3, interrupted.Receipts.Length);
            first = Assert.Single(interrupted.Receipts, r => r.Status == "imported");
            Assert.Equal(
                first.PacketId,
                Assert.Single(await Get<PacketResponse[]>(client, "/api/packets", ct)).Id
            );
            await CheckPacket(
                client,
                first,
                ct,
                ("proof.pdf", fixture.Pod),
                ("lading.pdf", fixture.Bol)
            );
            await Sync(client, "blocked", ct);
            Assert.Equal(new[] { Start, Next }, fixture.Cursors);
            Assert.Equal(3, fixture.Downloads.Count);
            CheckCursor(app, source, Next);
        }

        // New host and services, same disposable on-disk store. Only the unfinished
        // message needs a file read; no re-enumeration of the already staged page.
        fixture.DenyInvoice = false;
        await using var restarted = new MailApp(fixture);
        using var resumed = restarted.Open();
        var saved = await Get<GraphMailboxStatus>(resumed, $"{Connector}/status", ct);
        Assert.Equal(source, saved.SourceKey);
        Assert.Equal("blocked", saved.State);
        Assert.Equal(1, saved.PendingMessages);
        CheckCursor(restarted, source, Next);
        Assert.Equal("AccessDenied", saved.Failure);
        Assert.Equal(ReferencePolicies.Hash(new { source, id = Billing }), saved.PendingMessageKey);
        var complete = await Read<GraphMailboxStatus>(
            await resumed.PostAsync($"{Connector}/retry", null, ct),
            ct
        );
        Assert.Equal("current", complete.State);
        Assert.Null(complete.PendingMessageKey);
        Assert.Equal(0, complete.PendingMessages);
        Assert.Equal(4, complete.Receipts.Length);
        Assert.Equal(new[] { Start, Next }, fixture.Cursors);
        Assert.Equal(4, fixture.Downloads.Count);
        Assert.Equal(fixture.Downloads[2], fixture.Downloads[3]);
        CheckCursor(restarted, source, Delta);
        var original = Assert.Single(complete.Receipts, r => r.MessageKey == first.MessageKey);
        Assert.Equal(first.Sequence, original.Sequence);
        Assert.Equal(first.PacketId, original.PacketId);
        Assert.Equal(first.Attachments, original.Attachments);
        var billing = Assert.Single(complete.Receipts, r =>
            r.PacketId != null && r.PacketId != first.PacketId
        );
        await CheckPacket(resumed, billing, ct, ("billing.pdf", fixture.Invoice));

        var replay = await Sync(resumed, "current", ct);
        Assert.Equal(
            complete.Receipts.Select(r => (r.Sequence, r.MessageKey, r.PacketId)),
            replay.Receipts.Select(r => (r.Sequence, r.MessageKey, r.PacketId))
        );
        Assert.Equal(2, (await Get<PacketResponse[]>(resumed, "/api/packets", ct)).Length);
        CheckCursor(restarted, source, Later);
        var latest = await Sync(resumed, "current", ct);
        CheckCursor(restarted, source, ForwardDelta);
        Assert.Equal(new[] { Start, Next, Delta, Later }, fixture.Cursors);
        Assert.Equal(5, fixture.Downloads.Count);
        Assert.Equal(5, latest.Receipts.Length);
        var copy = ReceiptFor(latest, Forward, "private-new");
        Assert.True(copy.Sequence > replay.Receipts[0].Sequence);
        Assert.NotEqual(billing.MessageKey, copy.MessageKey);
        Assert.NotEqual(billing.PacketId, copy.PacketId);
        var attachment = Assert.Single(copy.Attachments);
        Assert.Equal(billing.PacketId, attachment.DuplicateOfPacketId);
        Assert.NotEqual(Assert.Single(billing.Attachments).AttachmentKey, attachment.AttachmentKey);
        var forwarded = await CheckPacket(resumed, copy, ct, ("forwarded.pdf", fixture.Invoice));
        Assert.Contains(forwarded.Audit, row =>
            row.Action.Contains("forwarded", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(3, (await Get<PacketResponse[]>(resumed, "/api/packets", ct)).Length);
        await AssertWithheld(resumed, forwarded, ct);
    }

    private static GraphReceipt ReceiptFor(
        GraphMailboxStatus status,
        string id,
        params string[] attachmentIds
    )
    {
        var messageKey = ReferencePolicies.Hash(new { source = status.SourceKey, id });
        var receipt = Assert.Single(status.Receipts, row => row.MessageKey == messageKey);
        Assert.Equal(
            attachmentIds.Select(key => ReferencePolicies.Hash(new { messageKey, Id = key })),
            receipt.Attachments.Select(a => a.AttachmentKey)
        );
        return receipt;
    }

    private static void CheckCursor(MailApp app, string source, string query)
    {
        var ledger = app.Services.GetRequiredService<GraphMailboxLedger>();
        var progress = ledger.Load(source);
        Assert.NotNull(progress.Cursor);
        Assert.DoesNotContain(query, progress.Cursor);
        var protector = app
            .Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("paprika.Mailbox.v1", source);
        Assert.Equal(query, new Uri(protector.Unprotect(progress.Cursor)).Query);
    }

    private static async Task<GraphMailboxStatus> Sync(
        HttpClient client,
        string state,
        CancellationToken ct
    )
    {
        var result = await Read<GraphMailboxStatus>(
            await client.PostAsync($"{Connector}/sync", null, ct),
            ct
        );
        Assert.Equal(state, result.State);
        Assert.False(string.IsNullOrWhiteSpace(result.SourceKey));
        Assert.All(result.Receipts, r => Assert.Equal(result.SourceKey, r.SourceKey));
        return result;
    }

    private static async Task<PacketResponse> CheckPacket(
        HttpClient client,
        GraphReceipt receipt,
        CancellationToken ct,
        params (string Name, byte[] Bytes)[] files
    )
    {
        Assert.Equal("imported", receipt.Status);
        Assert.NotNull(receipt.PacketId);
        var path = $"/api/packets/{receipt.PacketId}";
        var packet = await Until(
            () => Get<PacketResponse>(client, path, ct),
            p => p.Status is not ("queued" or "processing"),
            ct
        );
        Assert.True(packet.Status == "review", packet.Error);
        Assert.False(packet.TestRun);
        Assert.Equal(MailWorkflow, packet.Workflow.Id);
        Assert.Equal(1, packet.Workflow.Version);
        Assert.Equal("simulation", packet.Mode);
        var source = await Get<GraphReceipt>(client, $"{path}/mailbox-source", ct);
        Assert.Equal(receipt.SourceKey, source.SourceKey);
        Assert.Equal(receipt.MessageKey, source.MessageKey);
        Assert.Equal(packet.Id, source.PacketId);
        Assert.Equal(receipt.Attachments, source.Attachments);
        Assert.Equal(
            source.Attachments.Length,
            source.Attachments.Select(a => a.AttachmentKey).Distinct().Count()
        );
        var imported = source.Attachments.Where(a => a.Status == "imported").ToArray();
        Assert.Equal(files.Length, imported.Length);
        Assert.Equal(files.Length, packet.Attachments.Length);
        Assert.Equal(files.Length, packet.ReviewSources.Length);
        for (var i = 0; i < files.Length; i++)
        {
            var attachment = packet.Attachments[i];
            Assert.Equal(imported[i].AttachmentId, attachment.Id);
            Assert.Equal(i + 1, attachment.Occurrence);
            Assert.Equal(files[i].Name, attachment.Name);
            Assert.Equal(Sha(files[i].Bytes), attachment.Sha256);
            Assert.Equal(files[i].Bytes, await Download(client, attachment.DownloadUrl, ct));
            var reviewSource = packet.ReviewSources[i];
            Assert.Equal(attachment.Id, reviewSource.Origin!.AttachmentId);
            Assert.Equal(attachment.Sha256, reviewSource.Origin.AttachmentSha256);
            Assert.Contains(packet.Pages, page => page.SourceId == reviewSource.Id);
        }
        return packet;
    }
}
