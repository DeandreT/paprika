namespace paprika;

public sealed class ConnectorIntake(ConnectorCatalog catalog, PacketIntake intake)
{
    public async Task<ConnectorImportResult[]> ImportAsync(
        string id,
        ConnectorImportRequest request,
        CancellationToken ct,
        string? actor = null
    )
    {
        var root = catalog.Root(id, "folderIntake");
        var results = new List<ConnectorImportResult>();
        foreach (var path in Directory.EnumerateFiles(root).Take(101))
        {
            if (results.Count == 100)
                break;
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            var extension = info.Extension.ToLowerInvariant();
            if (!PacketIntake.IsSupported(extension))
                continue;
            try
            {
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    results.Add(
                        new(info.Name, "rejected", null, "Folder intake cannot read links.")
                    );
                    continue;
                }
                var packet = new Packet { Name = info.Name };
                packet.Audit.Add(
                    new(DateTimeOffset.UtcNow, "configured folder import", packet.Revision, actor)
                );
                var accepted = await intake.SubmitAsync(
                    packet,
                    [
                        new(info.Name, info.Length, () =>
                            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                        ),
                    ],
                    null,
                    new(
                        request.WorkflowId,
                        request.WorkflowVersion,
                        request.TestRun,
                        request.WorkflowRevision
                    ),
                    ct,
                    attachment =>
                        "connector:"
                        + ReferencePolicies.Hash(
                            new
                            {
                                id,
                                attachment.Name,
                                attachment.Sha256,
                                request,
                            }
                        ),
                    rawLimit: 20L * 1024 * 1024
                );
                results.Add(
                    new(
                        info.Name,
                        accepted.Packet is null
                            ? accepted.Code == 503
                                ? "unavailable"
                                : "rejected"
                            : accepted.Replayed
                                ? "duplicate"
                                : "imported",
                        accepted.Packet?.Id,
                        accepted.Error?.Error,
                        accepted.Error?.Files.SingleOrDefault()
                    )
                );
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                results.Add(
                    new(info.Name, "unavailable", null, "The folder file could not be read.")
                );
            }
        }
        return results.ToArray();
    }
}
