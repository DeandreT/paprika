namespace paprika;

internal sealed class GraphMailboxIntake(
    Store store,
    PacketIntake intake,
    GraphMailboxLedger ledger
)
{
    private const int ListingLimit = 500;

    // Reserve room for a full replacement listing. A longer history still needs an explicit
    // decision, never an unbounded manifest or an unrecoverable provider-response error.
    private const int EvidenceLimit = 2 * ListingLimit;

    internal async Task ImportAsync(
        GraphMailboxOptions options,
        IGraphMailboxTransport transport,
        GraphMessage message,
        GraphCheckpoint progress,
        string actor,
        CancellationToken ct
    )
    {
        // Commit acknowledgement lost between Store.Accept and saving the page position.
        var eventKey = progress.EventKey;
        if (ledger.Completed(eventKey))
            return;
        var source = options.SourceKey;
        var messageKey = MessageKey(source, message.Id);
        var previous = ledger.ForMessage(source, messageKey);
        var locator = ledger.ObserveMessage(source, progress, message.Id);
        var items = new List<GraphItemReceipt>();
        GraphReceipt Receipt(string status) =>
            new(source, messageKey, status, null, items.ToArray(), store.Clock.GetUtcNow());
        if (message.Removed)
        {
            if (!previous.Any(r => r.Status == "removed"))
                ledger.Record(progress, Receipt("removed"));
            return;
        }

        // A later delta event can add attachments to a previously seen message. Suppress only
        // known source occurrences, never another message with the same document bytes.
        var seen = previous
            .SelectMany(r => r.Attachments)
            .Select(a => a.AttachmentKey)
            .ToHashSet(StringComparer.Ordinal);
        var attachments = new SortedDictionary<string, GraphAttachment>(StringComparer.Ordinal);
        string Key(string id) => ReferencePolicies.Hash(new { messageKey, id });
        var unresolved = locator.AttachmentIds.Keys.ToHashSet(StringComparer.Ordinal);
        await foreach (var part in transport.ReadAttachmentsAsync(message.Id, ct))
        {
            if (attachments.TryGetValue(part.Id, out var original) && part != original)
                throw new GraphMailboxException(GraphFailure.InvalidResponse);
            attachments[part.Id] = part;
            var key = Key(part.Id);
            unresolved.Remove(key);
            if (attachments.Count > ListingLimit)
            {
                if (!previous.Any(r => r.Status == "attachmentOverflow"))
                {
                    locator.EvidenceTruncated = true;
                    ledger.SaveLocator(source, progress, locator);
                    ledger.Record(progress, Receipt("attachmentOverflow"));
                }
                return;
            }
            if (seen.Contains(key) || locator.AttachmentIds.ContainsKey(key))
                continue;
            // Persist observations before requesting another item/page. At saturation retain
            // the earliest IDs and a durable warning, then finish reconciling the current list.
            if (locator.AttachmentIds.Count < EvidenceLimit)
                locator.AttachmentIds.Add(key, part.Id);
            else if (!locator.EvidenceTruncated)
                locator.EvidenceTruncated = true;
            else
                continue;
            ledger.SaveLocator(source, progress, locator);
        }
        // A saturated history necessarily has more identities than a supported listing can
        // contain. The operator must inspect the protected locator and acknowledge the loss.
        if (unresolved.Count != 0 || locator.EvidenceTruncated)
        {
            locator.MissingAttachmentKeys = unresolved.ToArray();
            ledger.SaveLocator(source, progress, locator);
            throw new GraphMailboxException(GraphFailure.NotFound);
        }
        var pending = attachments
            .Values.Select(part => (Part: part, Key: Key(part.Id)))
            .Where(item => !seen.Contains(item.Key));
        var files = new List<IntakeFile>();
        var attempts = 0;
        var remaining = options.MaxMessageBytes;
        foreach (var (part, key) in pending)
        {
            var name = PacketIntake.FileName(part.Name);
            var extension = Path.GetExtension(name).ToLowerInvariant();
            var limit = Math.Min(remaining, options.MaxAttachmentBytes);
            string? skip =
                part.IsInline ? "inline"
                : part.Kind is GraphAttachmentKind.Item or GraphAttachmentKind.Reference
                    ? "nonDocument"
                : part.Kind != GraphAttachmentKind.File || !PacketIntake.IsSupported(extension)
                    ? "unsupported"
                : name.Any(char.IsControl) || name.Length > 255 ? "rejected"
                : part.Size > options.MaxAttachmentBytes ? "tooLarge"
                : attempts >= options.MaxAttachments || limit == 0 || part.Size > remaining
                    ? "limit"
                : null;
            if (skip is not null)
            {
                items.Add(new(key, skip));
                continue;
            }
            byte[] bytes;
            try
            {
                attempts++;
                bytes = await transport.ReadFileAsync(message.Id, part.Id, limit, ct);
            }
            catch (GraphMailboxException ex) when (ex.Failure == GraphFailure.NotFound)
            {
                locator.MissingAttachmentKeys = [key];
                ledger.SaveLocator(source, progress, locator);
                throw;
            }
            catch (GraphMailboxException ex) when (ex.Failure == GraphFailure.TooLarge)
            {
                // Charge the over-limit probe too. A header-only refusal still costs a request.
                remaining = Math.Max(0, remaining - ex.BytesRead);
                items.Add(new(key, limit == options.MaxAttachmentBytes ? "tooLarge" : "limit"));
                continue;
            }
            if (bytes.Length > limit || (bytes.Length == 0 && part.Size > 0))
                throw new GraphMailboxException(GraphFailure.InvalidResponse);
            if (bytes.Length == 0)
            {
                items.Add(new(key, "rejected"));
                continue;
            }
            remaining -= bytes.Length;
            files.Add(new(name, bytes.Length, () => new MemoryStream(bytes, writable: false)));
            items.Add(new(key, "imported"));
        }

        while (files.Count > 0)
        {
            var packet = new Packet
            {
                Name = $"Mailbox documents {messageKey[..12]}",
                MailboxReviewRequired = true,
                MailboxSubmission = new(eventKey, Receipt("imported"), progress.PendingLocator!),
            };
            packet.Audit.Add(
                new(store.Clock.GetUtcNow(), "mailbox import; review required", 1, actor)
            );
            var accepted = items.Where(i => i.Status == "imported").ToArray();
            // Longer than public upload keys; preserve the connector retention barrier.
            var intakeKey =
                "connector:mailbox:"
                + messageKey
                + ReferencePolicies.Hash(accepted.Select(i => i.AttachmentKey));
            var result = await intake.SubmitAsync(
                packet,
                files,
                intakeKey,
                options.Workflow,
                ct,
                rawLimit: options.MaxMessageBytes
            );
            if (result.Packet is not null)
                return;
            if (
                result.Code == 503
                || result.Error?.Files.Any(f => f.Status == "unavailable") == true
            )
                throw new GraphMailboxException(GraphFailure.Transient);

            // Intake is all-or-nothing. Drop only explicitly invalid files and retry the
            // remaining ordered set. An unclassified/workflow error never consumes the page.
            var rejected = result.Error?.Files.Where(f => f.Status == "rejected").ToArray();
            if (rejected is not { Length: > 0 })
                throw new GraphMailboxException(GraphFailure.Configuration);
            foreach (var failure in rejected.OrderByDescending(f => f.Occurrence))
            {
                var index = failure.Occurrence - 1;
                files.RemoveAt(index);
                var item = accepted[index];
                items[items.IndexOf(item)] = item with { Status = "rejected" };
            }
        }
        if (items.Count > 0 || previous.All(r => r.Status == "removed"))
            ledger.Record(
                progress,
                Receipt(items.Any(i => i.Status == "rejected") ? "rejected" : "ignored")
            );
    }

    internal static string MessageKey(string source, string id) =>
        ReferencePolicies.Hash(new { source, id });
}
