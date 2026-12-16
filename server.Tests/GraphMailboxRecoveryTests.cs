using System.Text.Json;
using Xunit;

namespace paprika.Tests;

public sealed partial class GraphMailboxCoreTests
{
    private Task<GraphMailboxStatus> Decide(GraphSyncAction action, string? id) =>
        sync.RunAsync("mail", action, "operator", default, id);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedAttachmentListingRetainsObservedIdentityAcrossRestart(
        bool cancelled
    )
    {
        const string attachment = "observed-before-failure";
        mail.Parts = [Part(attachment)];
        mail.ListingError = cancelled
            ? new OperationCanceledException()
            : new GraphMailboxException(GraphFailure.Transient);
        if (cancelled)
            await Assert.ThrowsAsync<OperationCanceledException>(() => Run());
        else
            clock.Now = (await Run()).NotBefore!.Value;
        var pending = sync.Status("mail");
        Assert.Equal(1, pending.PendingMessages);
        Assert.NotNull(pending.PendingEventId);
        Assert.Empty(mail.Downloads);
        Restart();
        mail.Parts = [];
        mail.ListingError = null;
        var missing = await Run();
        Assert.Equal("NotFound", missing.Failure);
        Assert.Equal(pending.PendingEventId, missing.PendingEventId);
        Assert.Empty(missing.Receipts);
        var progress = ledger.Load(missing.SourceKey);
        Assert.Null(progress.Cursor);
        var visible = JsonSerializer.Serialize(progress) + JsonSerializer.Serialize(missing);
        Assert.DoesNotContain(attachment, visible);
        Assert.DoesNotContain(Hidden, visible);
        var locator = ledger.PendingLocator(missing.SourceKey, missing.PendingEventId!)!;
        Assert.Equal(Hidden, locator.MessageId);
        Assert.Equal(
            attachment,
            locator.AttachmentIds[Assert.Single(locator.MissingAttachmentKeys)]
        );
        Assert.Single(mail.Cursors);
        var done = await Decide(
            GraphSyncAction.AcknowledgeMissing,
            missing.MissingAcknowledgementId
        );
        Assert.Equal("current", done.State);
        Assert.Null(ledger.PendingLocator(missing.SourceKey, missing.PendingEventId!));
        Restart();
        var saved = ledger.ReceiptLocator(done.SourceKey, Assert.Single(done.Receipts).Sequence)!;
        Assert.Equal(attachment, saved.AttachmentIds[Assert.Single(saved.MissingAttachmentKeys)]);
    }

    [Fact]
    public async Task CompleteReplacementAtListingLimitPreservesMissingEvidenceUntilAcknowledged()
    {
        mail.Parts = [Part("A")];
        mail.ListingError = new GraphMailboxException(GraphFailure.Transient);
        var interrupted = await Run();
        clock.Now = interrupted.NotBefore!.Value;
        mail.ListingError = null;
        mail.Parts = Enumerable.Range(0, 500).Select(i => Part($"replacement-{i}")).ToArray();
        var missing = await Run();
        Assert.Equal("NotFound", missing.Failure);
        Assert.Equal("blocked", missing.State);
        Assert.Equal(1, missing.PendingMessages);
        Assert.NotNull(missing.MissingAcknowledgementId);
        Assert.Empty(missing.Receipts);
        Assert.Empty(store.All());
        Assert.Empty(mail.Downloads);
        Assert.Null(ledger.Load(missing.SourceKey).Cursor);
        var locator = ledger.PendingLocator(missing.SourceKey, missing.PendingEventId!)!;
        Assert.Equal(501, locator.AttachmentIds.Count);
        Assert.False(locator.EvidenceTruncated);
        Assert.Equal("A", locator.AttachmentIds[Assert.Single(locator.MissingAttachmentKeys)]);
        Assert.Contains("replacement-499", locator.AttachmentIds.Values);
        Restart();
        Assert.Equal(missing.MissingAcknowledgementId, (await Run()).MissingAcknowledgementId);
        var recovered = await Decide(
            GraphSyncAction.AcknowledgeMissing,
            missing.MissingAcknowledgementId
        );
        Assert.Equal("current", recovered.State);
        Assert.Equal("missingAcknowledged", Assert.Single(recovered.Receipts).Status);
        Assert.Single(mail.Cursors);
        Assert.Empty(store.All());
        // A later change can deliver the recovered document, but replay must not admit it twice.
        mail.Parts = [Part("replacement-499")];
        await Run();
        await Run();
        Assert.Single(mail.Downloads);
        Assert.Single(store.All());
    }

    [Fact]
    public async Task SaturatedHistoryRemainsBoundedAndRecoverableWhileCurrentOverflowIsDistinct()
    {
        mail.ListingError = new GraphMailboxException(GraphFailure.Transient);
        var interrupted = await Run();
        var progress = ledger.Load(interrupted.SourceKey);
        var locator = ledger.PendingLocator(interrupted.SourceKey, interrupted.PendingEventId!)!;
        // Seed an already full history without replaying a thousand durable writes here.
        for (var i = 1; i < 1000; i++)
            locator.AttachmentIds.Add($"key-{i}", $"prior-{i}");
        ledger.SaveLocator(interrupted.SourceKey, progress, locator);
        clock.Now = interrupted.NotBefore!.Value;
        mail.ListingError = null;
        mail.Parts = [Part("new")];
        var blocked = await Run();
        Assert.Equal("NotFound", blocked.Failure);
        Restart();
        mail.Parts = [Part("newer")];
        var repeated = await Run(GraphSyncAction.Retry);
        Assert.Equal("NotFound", repeated.Failure);
        Assert.NotEqual(blocked.MissingAcknowledgementId, repeated.MissingAcknowledgementId);
        var evidence = ledger.PendingLocator(repeated.SourceKey, repeated.PendingEventId!)!;
        Assert.True(evidence.EvidenceTruncated);
        Assert.Equal(1000, evidence.AttachmentIds.Count);
        var done = await Decide(
            GraphSyncAction.AcknowledgeMissing,
            repeated.MissingAcknowledgementId
        );
        Assert.Equal("current", done.State);
        Assert.Empty(mail.Downloads);
        mail.Messages = [new("over-limit", false)];
        mail.Parts = [Part("part-0")];
        mail.ListingError = new GraphMailboxException(GraphFailure.Transient);
        var partial = await Run();
        var current = ledger.PendingLocator(partial.SourceKey, partial.PendingEventId!)!;
        // Simulate a retry with 500 identities already observed in this event. This avoids
        // another 500 writes while still enumerating all 501 current items.
        var messageKey = partial.PendingMessageKey!;
        for (var i = 1; i < 500; i++)
        {
            var id = $"part-{i}";
            current.AttachmentIds.Add(ReferencePolicies.Hash(new { messageKey, id }), id);
        }
        ledger.SaveLocator(partial.SourceKey, ledger.Load(partial.SourceKey), current);
        clock.Now = partial.NotBefore!.Value;
        mail.ListingError = null;
        mail.Parts = Enumerable.Range(0, 501).Select(i => Part($"part-{i}")).ToArray();
        var overflow = await Run();
        Assert.Equal("attachmentOverflow", overflow.Receipts[0].Status);
        Assert.Equal("current", overflow.State);
        Assert.Empty(mail.Downloads);
    }

    [Fact]
    public async Task StreamedOverflowAndProbesConsumeTheAggregateByteLimit()
    {
        config[Prefix + "MaxAttachments"] = "4";
        config[Prefix + "MaxMessageBytes"] = "12";
        config[Prefix + "MaxAttachmentBytes"] = "7";
        mail.Parts = Enumerable.Range(0, 30).Select(i => Part($"part-{i:D2}")).ToArray();
        mail.Oversized = mail.Parts.Select(p => p.Id).ToHashSet();
        var receipt = Assert.Single((await Run()).Receipts);
        Assert.Equal(new[] { 7, 4 }, mail.Limits);
        Assert.Equal("tooLarge", receipt.Attachments[0].Status);
        Assert.All(receipt.Attachments.Skip(1), a => Assert.Equal("limit", a.Status));
        Assert.Empty(store.All());
    }

    [Fact]
    public async Task HeaderOnlyRefusalsCostRequestsButLeaveSpaceForValidFiles()
    {
        config[Prefix + "MaxAttachments"] = "3";
        config[Prefix + "MaxMessageBytes"] = mail.Document.Length.ToString();
        config[Prefix + "MaxAttachmentBytes"] = mail.Document.Length.ToString();
        mail.Parts = [Part("a"), Part("b"), Part("c"), Part("d"), Part("e")];
        mail.HeaderOnly = ["a", "b", "d", "e"];
        var receipt = Assert.Single((await Run()).Receipts);
        Assert.Equal(new[] { "a", "b", "c" }, mail.Downloads);
        Assert.Equal(Enumerable.Repeat(mail.Document.Length, 3), mail.Limits);
        Assert.Equal(
            new[] { "tooLarge", "tooLarge", "imported", "limit", "limit" },
            receipt.Attachments.Select(a => a.Status)
        );
        Assert.Single(Assert.Single(store.All()).Attachments);
    }

    [Fact]
    public async Task RecoveryRequiredSurvivesRestartAndOnlyCurrentHoldCanBeReleasedAfterDeadline()
    {
        mail.DeltaError = new(GraphFailure.Throttled, new(null, true));
        var first = await Run();
        Assert.Equal("blocked", first.State);
        Assert.True(first.RecoveryRequired);
        Assert.NotNull(first.RecoveryId);
        Assert.Equal(clock.Now.AddSeconds(60), first.NotBefore);
        Restart();
        async Task Refused(string? id) =>
            Assert.Equal(
                409,
                (
                    await Assert.ThrowsAsync<WorkflowException>(() =>
                        Decide(GraphSyncAction.RecoverWait, id)
                    )
                ).Code
            );
        await Refused(first.RecoveryId);
        clock.Now = first.NotBefore!.Value.AddMinutes(1);
        Assert.Equal(first.RecoveryId, (await Run()).RecoveryId);
        Assert.Equal(first.RecoveryId, (await Run(GraphSyncAction.Retry)).RecoveryId);
        await Refused("wrong");
        Assert.Single(mail.Cursors);
        var released = await Decide(GraphSyncAction.RecoverWait, first.RecoveryId);
        Assert.False(released.RecoveryRequired);
        Assert.Null(released.RecoveryId);
        Assert.Single(mail.Cursors);
        Restart();
        await Refused(first.RecoveryId);
        var next = await Run(GraphSyncAction.Retry);
        Assert.NotEqual(first.RecoveryId, next.RecoveryId);
        clock.Now = next.NotBefore!.Value;
        await Refused(first.RecoveryId);
        await Decide(GraphSyncAction.RecoverWait, next.RecoveryId);
        Assert.Equal(2, mail.Cursors.Count);
        mail.DeltaError = null;
        Assert.Equal("current", (await Run(GraphSyncAction.Retry)).State);
    }

    [Fact]
    public async Task MissingAcknowledgementIsForOneObservationNotTheMessage()
    {
        mail.DownloadError = new(GraphFailure.NotFound);
        var initial = await Run();
        mail.Parts = [Part("b")];
        var changed = await Run(GraphSyncAction.Retry);
        Assert.Equal(initial.PendingEventId, changed.PendingEventId);
        Assert.NotNull(changed.MissingAcknowledgementId);
        Assert.NotEqual(initial.MissingAcknowledgementId, changed.MissingAcknowledgementId);
        Restart();
        async Task Stale(string? value)
        {
            var before = JsonSerializer.Serialize(sync.Status("mail"));
            var error = await Assert.ThrowsAsync<WorkflowException>(() =>
                Decide(GraphSyncAction.AcknowledgeMissing, value)
            );
            Assert.Equal(409, error.Code);
            Assert.Equal(before, JsonSerializer.Serialize(sync.Status("mail")));
        }
        await Stale(initial.MissingAcknowledgementId);
        await Stale(changed.PendingMessageKey);
        await Decide(GraphSyncAction.AcknowledgeMissing, changed.MissingAcknowledgementId);
        await Stale(changed.MissingAcknowledgementId);
        var later = await Run();
        Assert.Equal(initial.PendingMessageKey, later.PendingMessageKey);
        Assert.NotEqual(initial.PendingEventId, later.PendingEventId);
        await Stale(changed.MissingAcknowledgementId);
        Assert.Single(later.Receipts);
        Assert.Equal(1, later.PendingMessages);
    }

    [Fact]
    public async Task ProtectedLocatorsDistinguishCopiesAndRejectedMailWithoutGraphAccess()
    {
        mail.Messages = [new("original-id", false), new("copy-id", false)];
        mail.Parts = [Part("source-attachment")];
        var result = await Run();
        var copy = result.Receipts[0];
        var original = result.Receipts[1];
        Assert.Equal(original.PacketId, Assert.Single(copy.Attachments).DuplicateOfPacketId);
        mail.Messages = [new("rejected-id", false)];
        mail.Invalid = "broken-attachment";
        mail.Parts = [Part(mail.Invalid)];
        var rejected = (await Run()).Receipts[0];
        Assert.Equal("rejected", rejected.Status);
        Assert.Null(rejected.PacketId);
        Restart();
        var calls = (mail.Cursors.Count, mail.Lists, mail.Downloads.Count);
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT group_concat(json || locator) FROM mailbox_receipts";
        var persisted = (string)command.ExecuteScalar()!;
        foreach (
            var (receipt, message, attachment) in new[]
            {
                (original, "original-id", "source-attachment"),
                (copy, "copy-id", "source-attachment"),
                (rejected, "rejected-id", "broken-attachment"),
            }
        )
        {
            var locator = ledger.ReceiptLocator(receipt.SourceKey, receipt.Sequence)!;
            Assert.Equal(message, locator.MessageId);
            Assert.Equal(
                attachment,
                locator.AttachmentIds[Assert.Single(receipt.Attachments).AttachmentKey]
            );
            Assert.DoesNotContain(message, persisted);
            Assert.DoesNotContain(attachment, persisted);
            Assert.Null(ledger.ReceiptLocator("other-source", receipt.Sequence));
        }
        Assert.Equal(calls, (mail.Cursors.Count, mail.Lists, mail.Downloads.Count));
    }

    [Fact]
    public async Task ReprocessedCopiesKeepOriginalReceiptAndReviewWarningsButNotUnauthorizedLinks()
    {
        mail.Messages = [new("original", false), new("forward", false)];
        mail.Parts = [Part("a"), Part("b") with { Size = PacketIntake.MaximumRawBytes + 1 }];
        var receipts = (await Run()).Receipts;
        var forwarded = receipts[0];
        var parent = store.Get(forwarded.PacketId!)!;
        var clone = store.Workflows.Clone(
            "workflow",
            "general-logistics",
            1,
            1,
            "Alternate review"
        );
        var published = store.Workflows.Publish(
            "workflow",
            clone.Id,
            clone.Version,
            clone.Revision
        );
        Packet Reprocess(Packet source, WorkflowSelection? selection)
        {
            source.Status = "review";
            store.Save(source);
            var result = store.Reprocess(
                source.Id,
                source.Revision,
                new Settings(config),
                selection
            );
            Assert.Equal(200, result.Code);
            return store.Get(result.Packet!.Id)!;
        }
        var child = Reprocess(parent, new(published.Id, published.Version));
        var latest = Reprocess(child, null);
        Assert.Equal(2, sync.Status("mail").Receipts.Length);
        var operations = new OperationsPlatformStore(store, config);
        var reviewer = new OperationsIdentity("reviewer", ["reviewer"], [published.Id]);
        var admin = new OperationsIdentity("admin", ["administrator"], []);
        var quality = new QualityStore(store, new TrainingStore(store));
        foreach (var run in new[] { child, latest })
        {
            Assert.Equal(published.Id, run.EffectiveWorkflow.Id);
            Assert.True(run.MailboxReviewRequired);
            Assert.Contains(run.Audit, a => a.Action.Contains("forwarded"));
            Assert.Contains(run.Audit, a => a.Action.Contains("excluded"));
            var receipt = ledger.ForPacket(run.Id)!;
            Assert.Equal(forwarded.Sequence, receipt.Sequence);
            Assert.Equal(forwarded.Attachments, receipt.Attachments);
            Assert.Equal(run.Attachments.Single().Id, receipt.Attachments[0].AttachmentId);
            var visible = GraphMailboxEndpoints.VisibleSource(receipt, reviewer, store, operations);
            Assert.Null(visible.PacketId);
            Assert.Null(visible.Attachments[0].DuplicateOfPacketId);
            Assert.Equal(
                forwarded.PacketId,
                GraphMailboxEndpoints.VisibleSource(receipt, admin, store, operations).PacketId
            );
            run.Workflow = run.EffectiveWorkflow with { Capabilities = new(Quality: new()) };
            var decision = quality.Route(run);
            Assert.False(decision.AutoApprove);
            Assert.Contains(decision.Items, i => i.Reason.Contains("Mailbox"));
        }
        // Normal retention blocks archiving a packet with descendants. Model an existing
        // tombstone explicitly to exercise the source authorization boundary regardless.
        Sql(
            "INSERT INTO operations_tombstones SELECT packet_id,'{}' FROM mailbox_receipts WHERE packet_id IS NOT NULL"
        );
        var redacted = GraphMailboxEndpoints.VisibleSource(
            ledger.ForPacket(latest.Id)!,
            admin,
            store,
            operations
        );
        Assert.Null(redacted.PacketId);
        Assert.Null(redacted.Attachments[0].DuplicateOfPacketId);
        Assert.Equal(forwarded.MessageKey, redacted.MessageKey);
        Assert.Null(ledger.ReceiptLocator(forwarded.SourceKey, forwarded.Sequence));
        Assert.All(sync.Status("mail").Receipts, r => Assert.Null(r.PacketId));
    }
}
