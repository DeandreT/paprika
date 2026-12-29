namespace paprika;

internal sealed partial class StorageCheck
{
    private void Compare()
    {
        foreach (var ((packet, _), original) in originals)
        {
            var relative = $"{packet}/{original.Leaf}";
            var number = packets[packet];
            if (original.Digest is null)
                Add("unverifiable", "originalDigest", number);
            if (original.Blob)
            {
                CompareBlob(
                    $"packets/{packet}/originals/{original.Leaf}",
                    original.Digest,
                    original.Length,
                    "blobOriginal",
                    number
                );
                if (files.Remove(relative))
                {
                    if (original.Digest is null)
                        Add("unverifiable", "cache", number);
                    else if (Hash(Path.Combine(root, relative)) != original.Digest)
                        Add("cacheChanged", "cache", number);
                    else
                        counts["cacheVerified"]++;
                }
            }
            else
                CompareLocal(relative, original.Digest, original.Length, "original", number);
        }
        foreach (var (key, receipt) in receipts)
        {
            var number = packets.GetValueOrDefault(receipt.Packet);
            var bundle = receipt.Leaf.EndsWith(".zip", StringComparison.Ordinal);
            var physical = key.Insert(key.Length - 4, "-" + receipt.Digest);
            var digest = receipt.Digest.ToLowerInvariant();
            var kind = bundle ? "bundle" : "pdf";
            if (remote)
                CompareBlob(physical, digest, null, kind, number);
            else
            {
                var relative = physical["packets/".Length..];
                if (CompareLocal(relative, digest, null, kind, number) && bundle)
                    CheckBundle(Path.Combine(root, relative), receipt, number);
            }
        }
        // Only packet directories belong to this namespace. Deliveries, outputs, derivatives,
        // inboxes and other platform files are covered solely by the full backup manifest.
        foreach (var relative in files)
        {
            if (relative.IndexOf('/') != 32 || !packetDirectories.Contains(relative[..32]))
                continue;
            var packet = relative[..32];
            var kind =
                purged.Contains(packet) ? "purgeResidual"
                : relative.EndsWith(".tmp", StringComparison.Ordinal)
                || relative[33..].StartsWith(".normalize/", StringComparison.Ordinal)
                    ? "temporary"
                : relative[33..].StartsWith("exports/", StringComparison.Ordinal) ? "export"
                : "packetFile";
            Add("extra", kind, packets.GetValueOrDefault(packet));
        }
        foreach (var packet in packetDirectories)
            if (!packets.ContainsKey(packet) && !purged.Contains(packet))
                Add("extra", "packetDirectory");
        if (blobs is not null)
            foreach (var _ in blobs)
                Add("extra", "blobObject");
    }

    private void CompareBlob(string key, string? digest, long? length, string kind, int number)
    {
        if (blobs is null)
            Add("unverifiable", kind, number);
        else if (!blobs.Remove(key, out var stamp))
            Add("missing", kind, number);
        else if (
            (digest is not null && digest != stamp.Digest)
            || (length is not null && length != stamp.Length)
        )
            Add("changed", kind, number);
        else if (digest is not null)
            counts["inventoryMatched"]++;
    }

    private bool CompareLocal(
        string relative,
        string? digest,
        long? length,
        string kind,
        int number
    )
    {
        var path = Path.Combine(root, relative);
        if (!files.Remove(relative))
            Add("missing", kind, number);
        else if (
            (length is not null && new FileInfo(path).Length != length)
            || (digest is not null && Hash(path) != digest)
        )
            Add("changed", kind, number);
        else if (digest is not null)
        {
            counts["verified"]++;
            return true;
        }
        return false;
    }
}
