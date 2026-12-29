using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace paprika;

internal sealed partial class StorageCheck
{
    // Paprika emits seekable, comment-free bundles. Limit the central directory before
    // ZipArchive materializes it, and enforce the expansion budget while reading entries.
    private static void CheckDirectory(FileStream stream)
    {
        Span<byte> end = stackalloc byte[22];
        Require(stream.Length >= end.Length);
        stream.Position = stream.Length - end.Length;
        stream.ReadExactly(end);
        Require(
            BinaryPrimitives.ReadUInt32LittleEndian(end) == 0x06054b50
                && end[20] == 0
                && end[21] == 0
        );
        var size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (size > 1024 * 1024 || BinaryPrimitives.ReadUInt16LittleEndian(end[10..]) > 4096)
            throw new IOException();
        Require((long)offset + size == stream.Length - end.Length);
        stream.Position = 0;
    }

    private void CheckBundle(string path, Receipt receipt, int number)
    {
        phase = "bundleRead";
        try
        {
            using var stream = File.OpenRead(path);
            CheckDirectory(stream);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var entries = new Dictionary<string, ZipArchiveEntry>();
            long remaining = 1024L * 1024 * 1024;
            foreach (var entry in archive.Entries)
            {
                SafeRelative(entry.FullName);
                Require(!entry.FullName.Contains('/') && entries.TryAdd(entry.FullName, entry));
                if (entry.Length < 0 || entry.Length > remaining || entries.Count > 4096)
                    throw new IOException();
                remaining -= entry.Length;
            }
            if (receipt.Leaf != "packet.zip")
                Require(entries.Remove("platform.json"));
            if (receipt.Leaf.StartsWith("packet-fields-", StringComparison.Ordinal))
                Require(entries.Remove("fields.json"));
            Require(entries.Remove("manifest.json", out var manifest));
            if (manifest!.Length > MaxJson)
                throw new IOException();
            var bytes = new byte[(int)manifest.Length];
            using (var source = manifest.Open())
            {
                source.ReadExactly(bytes);
                Require(source.ReadByte() == -1);
            }
            using var doc = JsonDocument.Parse(bytes, StrictJson);
            var json = doc.RootElement;
            Require(
                Text(json, "id") == receipt.Packet
                    && json.GetProperty("revision").GetInt32() == receipt.Revision
            );
            CheckMembers(json.GetProperty("sources"), receipt.Packet, false);
            // Bundles approved before mixed-file intake have no attachments property.
            if (json.TryGetProperty("attachments", out var attachments))
                CheckMembers(attachments, receipt.Packet, true);
            else
                Require(members.GetValueOrDefault((receipt.Packet, true)) is null or { Count: 0 });
            var ordinal = 0;
            foreach (var mapping in json.GetProperty("documents").EnumerateArray())
            {
                var index = (++ordinal).ToString(
                    "000",
                    System.Globalization.CultureInfo.InvariantCulture
                );
                var name = Text(mapping, "file");
                Require(name == $"{index}-{Text(mapping, "type")}.pdf");
                Require(entries.Remove(name, out var pdf));
                var key = FormattableString.Invariant(
                    $"packets/{receipt.Packet}/exports/{receipt.Revision}/document-{index}.pdf"
                );
                if (!receipts.TryGetValue(key, out var expected))
                    Add("inconsistent", "embeddedReceipt", number);
                else if (
                    !EntryHash(pdf!).Equals(expected.Digest, StringComparison.OrdinalIgnoreCase)
                )
                    Add("changed", "embeddedPdf", number);
                else
                    counts["embeddedVerified"]++;
            }
            Require(
                entries.Count == 0
                    && ordinal == pdfCounts.GetValueOrDefault((receipt.Packet, receipt.Revision))
            );
        }
        catch (Exception ex)
            when (ex
                    is InvalidDataException
                        or JsonException
                        or KeyNotFoundException
                        or InvalidOperationException
                        or FormatException
                        or EndOfStreamException
                        or ArgumentException
            )
        {
            Add("inconsistent", "bundleManifest", number);
        }
        phase = "artifacts";
    }

    private void CheckMembers(JsonElement list, string packet, bool attachment)
    {
        var expected = members.GetValueOrDefault((packet, attachment));
        Require(list.GetArrayLength() == (expected?.Count ?? 0));
        var seen = new HashSet<string>();
        foreach (var entry in list.EnumerateArray())
        {
            var id = Text(entry, "id");
            Require(seen.Add(id) && expected!.Contains(id));
            var original = originals[(packet, id)];
            if (original.Digest is not null)
                Require(
                    string.Equals(
                        Text(entry, "sha256"),
                        original.Digest,
                        StringComparison.OrdinalIgnoreCase
                    )
                );
            if (attachment)
                Require(id + Text(entry, "extension") == original.Leaf);
        }
    }

    private static string EntryHash(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        long left = entry.Length;
        while (left > 0)
        {
            int read = stream.Read(buffer[..(int)Math.Min(left, buffer.Length)]);
            Require(read > 0);
            hash.AppendData(buffer[..read]);
            left -= read;
        }
        Require(stream.ReadByte() == -1);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
