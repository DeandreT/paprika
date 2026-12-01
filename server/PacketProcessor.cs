using System.Diagnostics;
using System.Text.Json;

namespace paprika;

public sealed class PacketProcessor(
    Store store,
    Providers providers,
    JobCoordinator jobs,
    PlatformPipeline? platform = null,
    QualityStore? quality = null,
    TesseractPageReader? tesseract = null,
    Func<GoogleDocumentAiClassifier>? createDocumentAi = null
) : IDisposable
{
    // Also protect direct calls; durable queues themselves have concurrency one.
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task Process(string packetId, CancellationToken ct, bool deferAzurePolls = false)
    {
        await gate.WaitAsync(ct);
        try
        {
            var packet = store.Get(packetId);
            if (packet is null || packet.Status is not ("queued" or "processing"))
                return;
            store.RequireProviderReady(packetId);
            await ProcessPending(packet, ct, deferAzurePolls);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ProcessPending(Packet packet, CancellationToken ct, bool deferAzurePolls)
    {
        var watch = Stopwatch.StartNew();
        using var job = jobs.Begin(packet.Id, ct);
        var token = job.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var workflow = packet.EffectiveWorkflow;
            // Check model selections before any reader or classifier, including
            // when a resumed run already has checkpoints from one or both stages.
            providers.CheckWorkflowPins(packet);
            packet.Status = "processing";
            packet.Error = null;
            packet.Processing = new("reading", packet.Processing?.Model);
            store.Save(packet);
            if (workflow.PageReader is { } explicitReader)
                await ReadExplicitAsync(packet, explicitReader, token, deferAzurePolls);
            else if (packet.Mode == "live")
            {
                // Stable IDs and OCR artifacts let a restarted job resume without another OCR submission.
                foreach (var source in packet.Sources)
                {
                    token.ThrowIfCancellationRequested();
                    var texts = await providers.Ocr(packet, source, token, deferAzurePolls);
                    for (int i = 0; i < texts.Count; i++)
                    {
                        var page = packet.Pages.SingleOrDefault(p =>
                            p.SourceId == source.Id && p.PageNumber == i + 1
                        );
                        if (page is null)
                        {
                            page = Worker.MakePage(packet, source, i + 1, texts[i]);
                            packet.Pages.Add(page);
                        }
                        else
                            page.Text = texts[i];
                    }
                    store.Save(packet);
                }
                if (workflow.ProviderProfile != GoogleDocumentAiProfile.Id)
                    await ClassifyPendingAsync(packet, token);
            }
            else if (packet.Mode == "simulation")
                Simulation.Process(packet, store, token);
            bool documentAiSelected = workflow.ProviderProfile == GoogleDocumentAiProfile.Id;
            if (documentAiSelected)
                await ClassifyDocumentAiSourcesAsync(packet, token);
            token.ThrowIfCancellationRequested();
            if (platform is not null)
                await platform.BeforeAssemblyAsync(packet, token);
            if (documentAiSelected)
                WorkflowAssembly.ApplyGoogleDocumentAiCheckpoints(
                    packet,
                    flagOverlayConflict: true
                );
            var checkpointDocuments = packet.Documents;
            packet.Documents = WorkflowAssembly.Assemble(packet);
            if (documentAiSelected)
                WorkflowAssembly.FlagGoogleDocumentAiBoundaryConflicts(packet);
            if (packet.EffectiveWorkflow.Capabilities is not null)
            {
                foreach (var document in packet.Documents)
                {
                    document.Id = Convert
                        .ToHexString(
                            System.Security.Cryptography.SHA256.HashData(
                                System.Text.Encoding.UTF8.GetBytes(
                                    packet.Id
                                        + "\n"
                                        + document.Type
                                        + "\n"
                                        + string.Join("\n", document.PageIds)
                                )
                            )
                        )
                        .ToLowerInvariant()[..32];
                    var checkpoint = checkpointDocuments.SingleOrDefault(d =>
                        d.Id == document.Id
                        && d.Type == document.Type
                        && d.PageIds.SequenceEqual(document.PageIds)
                    );
                    if (checkpoint is not null)
                        document.BusinessReference = checkpoint.BusinessReference;
                }
            }
            packet.IdentifierCandidates = Identifiers
                .Extract(packet.Pages)
                .Concat(
                    packet.SourceIdentifiers.Select(s => new IdentifierCandidate(
                        s.Kind,
                        s.Value,
                        packet
                            .Pages.Where(p => p.SourceId == s.SourceId)
                            .Select(p => p.Id)
                            .ToList(),
                        s.Evidence
                    ))
                )
                .Where(c => packet.EffectiveWorkflow.IdentifierKinds.Contains(c.Kind))
                .GroupBy(c => (c.Kind, c.Value))
                .Select(g =>
                    g.First() with
                    {
                        PageIds = g.SelectMany(c => c.PageIds).Distinct().ToList(),
                    }
                )
                .ToList();
            WorkflowAssembly.RequiredIdentifiers(packet);
            // Persist stable assembly before resumable module/block work.
            store.Save(packet);
            var decision = platform is null
                ? null
                : await platform.AfterAssemblyAsync(packet, token);
            packet.Status = "review";
            packet.Processing = new(
                "complete",
                packet.Processing?.Model,
                watch.ElapsedMilliseconds
            );
            packet.Audit.Add(
                new(DateTimeOffset.UtcNow, "processed; manual review required", packet.Revision)
            );
            var prediction = JsonSerializer.Serialize(packet, Contract.Json);
            if (decision?.AutoApprove == true)
            {
                packet.Status = "approved";
                packet.Audit.Add(
                    new(
                        DateTimeOffset.UtcNow,
                        "approved by validated automation policy",
                        packet.Revision,
                        "automation"
                    )
                );
            }
            store.CompleteProcessing(packet, prediction, quality, decision);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Leave the latest checkpoint pending for the next host, rather than mark failed.
            throw;
        }
        catch (OperationCanceledException)
            when (token.IsCancellationRequested || store.Get(packet.Id)?.Status == "cancelled") { }
        catch (Exception ex)
            when (ex
                    is TesseractException
                        or ClaudeStageException
                        or GeminiStageException
                        or GoogleDocumentAiException
                        or WorkflowBindingException
                        or JevImageStageException
                        or OpenAiReadException
                        or OpenAiDecisionException
                || ex is WorkflowException && packet.EffectiveWorkflow.PageReader is not null
            )
        {
            ct.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested)
                return;
            packet.Status = "failed";
            packet.Error = ex.Message;
            packet.Processing = new("failed", packet.Processing?.Model);
            packet.Audit.Add(
                new(DateTimeOffset.UtcNow, "page reading or classification failed", packet.Revision)
            );
            store.Save(packet);
        }
        finally
        {
            jobs.End(packet.Id);
            await job.CancelAsync();
        }
    }

    private async Task ReadExplicitAsync(
        Packet packet,
        string id,
        CancellationToken ct,
        bool deferAzurePolls
    )
    {
        var workflow = packet.EffectiveWorkflow;
        bool localClassifier = packet.Mode == "simulation" || workflow.ProviderProfile == "local";
        if (packet.Mode != "live" && id != TesseractPageReader.Id)
            throw new WorkflowException(400, "Simulation requires a local page reader.");
        if (id == TesseractPageReader.Id)
        {
            using var reader = await (tesseract ?? new(store.Configuration)).OpenAsync(
                workflow.PageReaderBinding,
                ct
            );
            await Simulation.ReadPagesAsync(
                packet,
                store,
                (source, page, token) => reader.ReadPageAsync(store, packet, source, page, token),
                localClassifier,
                ct
            );
        }
        else if (id == "claude" && providers.CanCombineClaudeStages(workflow))
            await Simulation.ReadPagesAsync(
                packet,
                store,
                null,
                false,
                ct,
                (source, page, previous, token) =>
                    providers.ClaudeReadAndClassifyPage(packet, source, page, previous, token)
            );
        else if (id is "claude" or "gemini")
            await Simulation.ReadPagesAsync(
                packet,
                store,
                (source, page, token) =>
                    id == "claude"
                        ? providers.ClaudeReadPage(
                            packet,
                            source,
                            page,
                            workflow.PageReaderModel!,
                            token
                        )
                        : providers.GeminiReadPage(
                            packet,
                            source,
                            page,
                            workflow.PageReaderModel!,
                            token
                        ),
                localClassifier,
                ct
            );
        else if (id is "azure" or "openai")
        {
            // Verify the retained destination even if all reads were checkpointed before an
            // interrupted classifier stage. A changed service is never used on resume.
            providers.CheckPageReaderDestination(workflow);
            // Those existing adapters return one validated result set per source.
            Source? last = null;
            List<string>? texts = null;
            await Simulation.ReadPagesAsync(
                packet,
                store,
                async (source, page, token) =>
                {
                    if (source != last)
                    {
                        texts = await providers.Ocr(packet, source, token, deferAzurePolls);
                        if (texts.Count != source.PageCount)
                            throw new WorkflowException(
                                503,
                                "The selected page reader did not return the complete source."
                            );
                        last = source;
                    }
                    return texts![page - 1];
                },
                localClassifier,
                ct
            );
        }
        else
            throw new WorkflowException(400, "The packet has an unsupported page reader.");

        if (!localClassifier && workflow.ProviderProfile != GoogleDocumentAiProfile.Id)
            await ClassifyPendingAsync(packet, ct);
    }

    private async Task ClassifyDocumentAiSourcesAsync(Packet packet, CancellationToken ct)
    {
        var workflow = packet.EffectiveWorkflow;
        if (packet.Mode != "live" || workflow.Mode != "live")
            throw new GoogleDocumentAiException("Google Document AI requires a Live workflow.");
        var settings = new Settings(store.Configuration);
        var profile = settings.DocumentAiProfile(workflow.Model)
            ?? throw new GoogleDocumentAiException(
                Settings.PinnedModelUnavailable(GoogleDocumentAiProfile.Id, "classifier")
            );
        var documentAi = createDocumentAi?.Invoke()
            ?? throw new GoogleDocumentAiException("Google Document AI is unavailable.");

        packet.PromptVersion = "google-document-ai-1";
        packet.TaxonomyVersion = $"{workflow.ReleaseId}@{workflow.ReleaseVersion}";
        packet.Processing = new("classifying", workflow.Model);
        foreach (var source in packet.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (source.GoogleDocumentAiGroups is not null)
                continue;
            source.GoogleDocumentAiGroups = (
                await documentAi.ClassifyAsync(store, packet, source, profile, ct)
            ).ToArray();
            // Keep the full normalized partition as one atomic source checkpoint.
            store.Save(packet);
        }
        WorkflowAssembly.ApplyGoogleDocumentAiCheckpoints(packet, flagOverlayConflict: false);
    }

    private async Task ClassifyPendingAsync(Packet packet, CancellationToken ct)
    {
        Page? previous = null;
        foreach (var page in packet.Pages)
        {
            if (page.ReviewReasons.Count == 0)
            {
                ct.ThrowIfCancellationRequested();
                var applied = await providers.ClassifyPage(packet, page, previous, ct);
                store.Save(packet, applied);
            }
            previous = page;
        }
    }

    public void Dispose() => gate.Dispose();
}
