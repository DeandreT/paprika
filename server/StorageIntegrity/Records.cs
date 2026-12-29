using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace paprika;

internal sealed partial class StorageCheck
{
    private sealed record Original(string Leaf, bool Blob, string? Digest, long? Length);

    private sealed record Receipt(string Packet, int Revision, string Leaf, string Digest);

    private readonly Dictionary<string, int> packets = [];
    private readonly Dictionary<(string Packet, string Id), Original> originals = [];
    private readonly Dictionary<string, Receipt> receipts = [];
    private readonly Dictionary<(string Packet, int Revision), int> pdfCounts = [];
    private readonly Dictionary<(string Packet, bool Attachment), HashSet<string>> members = [];
    private readonly HashSet<string> purged = [];
    private string location = "filesystem";
    private bool remote => location != "filesystem";

    private void ReadDatabase()
    {
        phase = "database";
        Require(files.Contains("jobs.sqlite"));
        var path = Path.Combine(root, "jobs.sqlite");
        Require(new FileInfo(path).Length >= 100);
        phase = "pendingJournal";
        foreach (var file in files)
            if (
                file.Equals("jobs.sqlite-wal", StringComparison.OrdinalIgnoreCase)
                || file.Equals("jobs.sqlite-journal", StringComparison.OrdinalIgnoreCase)
            )
                Require(new FileInfo(Path.Combine(root, file)).Length == 0);

        // immutable ignores WAL, hence the prerequisite above. Mode=ReadOnly alone could create SHM.
        phase = "database";
        // Escape literal %, # and ? in folder names; never interpret a filename as URI options.
        var prefix = OperatingSystem.IsWindows() ? "file:///" : "file:";
        var uri =
            prefix
            + string.Join(
                "/",
                path.Split(Path.DirectorySeparatorChar)
                    .Select(
                        (part, index) =>
                            OperatingSystem.IsWindows() && index == 0
                                ? part
                                : Uri.EscapeDataString(part)
                    )
            );
        using var db = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = uri + "?mode=ro&immutable=1",
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString()
        );
        db.Open();
        using var q = db.CreateCommand();
        q.CommandText =
            "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY; PRAGMA query_only=ON;";
        q.ExecuteNonQuery();
        q.CommandText = "PRAGMA quick_check(1)";
        Require(Equals(q.ExecuteScalar(), "ok"));
        q.CommandText =
            "SELECT name FROM sqlite_schema WHERE type='table' AND name IN ('packets','artifact_location','export_receipts','operations_tombstones')";
        var tables = new HashSet<string>();
        using (var reader = q.ExecuteReader())
            while (reader.Read())
                tables.Add(reader.GetString(0));
        Require(tables.Contains("packets"));
        phase = "storageBinding";
        var marker = files.Contains("azure-artifacts.required");
        if (tables.Contains("artifact_location"))
        {
            q.CommandText = "SELECT id,substr(location,1,2049) FROM artifact_location";
            using var reader = q.ExecuteReader();
            Require(reader.Read() && reader.GetInt32(0) == 1);
            location = reader.GetString(1);
            Require(location.Length <= 2048 && !reader.Read());
            if (remote)
            {
                var uriLocation = new Uri(location, UriKind.Absolute);
                Require(
                    uriLocation.UserInfo.Length == 0
                        && uriLocation.Query.Length == 0
                        && uriLocation.Fragment.Length == 0
                        && uriLocation.AbsolutePath.Length > 1
                        && (
                            uriLocation.Scheme == "https"
                            || uriLocation.Scheme == "http"
                                && (uriLocation.IsLoopback || uriLocation.Host == "azurite")
                        )
                );
            }
            Require(remote == marker && tables.Contains("export_receipts"));
        }
        else
        {
            Require(!marker && !tables.Contains("export_receipts"));
            Add("unverifiable", "legacySchema");
        }
        phase = "packetRecord";
        q.CommandText =
            $"SELECT substr(id,1,33), CASE WHEN length(CAST(json AS BLOB)) <= {MaxJson} THEN json END FROM packets ORDER BY rowid";
        using (var reader = q.ExecuteReader())
            while (reader.Read())
            {
                var id = reader.GetString(0);
                Require(Hex(id, 32) && packets.Count < MaxRecords);
                using var doc = JsonDocument.Parse(reader.GetString(1), StrictJson);
                var packet = doc.RootElement;
                Require(Text(packet, "id") == id);
                packets.Add(id, ++counts["packets"]);
                if (packet.TryGetProperty("attachments", out var attachments))
                    ReadOriginals(id, attachments, true);
                ReadOriginals(id, packet.GetProperty("sources"), false);
            }
        if (tables.Contains("operations_tombstones"))
        {
            phase = "retention";
            q.CommandText =
                "SELECT substr(packet_id,1,33),substr(json,1,65536) FROM operations_tombstones";
            using var reader = q.ExecuteReader();
            int retentionRows = 0;
            while (reader.Read())
            {
                Require(++retentionRows <= retentionLimit);
                var id = reader.GetString(0);
                Require(Hex(id, 32));
                using var doc = JsonDocument.Parse(reader.GetString(1), StrictJson);
                Require(Text(doc.RootElement, "packetId") == id);
                var action = Text(doc.RootElement, "action");
                if (action == "permanently deleted; audit tombstone retained")
                {
                    purged.Add(id);
                    if (packets.ContainsKey(id) || packetDirectories.Contains(id))
                        Add("inconsistent", "purgeResidual", packets.GetValueOrDefault(id));
                }
                else if (action == "permanent deletion requested")
                    Add("inconsistent", "purgeInterrupted", packets.GetValueOrDefault(id));
                else if (
                    action != "logical archive; originals and document history retained"
                    || !packets.ContainsKey(id)
                )
                    Add("inconsistent", "archive", packets.GetValueOrDefault(id));
            }
        }
        if (tables.Contains("export_receipts"))
        {
            phase = "exportReceipt";
            q.CommandText =
                "SELECT substr(packet_id,1,33),substr(key,1,513),substr(sha256,1,65) FROM export_receipts";
            using var reader = q.ExecuteReader();
            while (reader.Read())
                ReadReceipt(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }
    }

    private void ReadOriginals(string packet, JsonElement array, bool attachment)
    {
        var ids = new HashSet<string>();
        members.Add((packet, attachment), ids);
        foreach (var item in array.EnumerateArray())
        {
            var id = Text(item, "id");
            var ext = Text(item, "extension");
            Require(
                id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            );
            Require(attachment ? PacketIntake.IsSupported(ext) : PacketIntake.IsPreviewable(ext));
            SafeRelative(id + ext);
            Require(ids.Add(id));
            var provider = item.TryGetProperty("artifactProvider", out var p)
                ? p.GetString()
                : null;
            Require(provider is null || provider == (remote ? "azureblob" : "filesystem"));
            var hash = item.TryGetProperty("sha256", out var h)
                ? h.GetString()?.ToLowerInvariant()
                : null;
            Require(hash is null || Hex(hash));
            if (hash is null && provider is not null)
                Add("inconsistent", "missingDigest", packets[packet]);
            long? length =
                attachment && item.TryGetProperty("sizeBytes", out var size)
                    ? size.GetInt64()
                    : null;
            Require(length is null or >= 0);
            var original = new Original(id + ext, provider == "azureblob", hash, length);
            if (originals.TryGetValue((packet, id), out var previous))
            {
                if ((original with { Length = previous.Length }) != previous || attachment)
                    Add("inconsistent", "originalReference", packets[packet]);
                continue;
            }
            Require(originals.Count < MaxRecords);
            originals.Add((packet, id), original);
        }
    }

    private void ReadReceipt(string packet, string key, string digest)
    {
        Require(Hex(packet, 32) && Hex(digest) && key.Length <= 512 && receipts.Count < MaxRecords);
        var parts = key.Split('/');
        Require(
            parts.Length == 5
                && parts[0] == "packets"
                && parts[1] == packet
                && parts[2] == "exports"
        );
        var revision = int.Parse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture);
        Require(revision > 0 && parts[3] == revision.ToString(CultureInfo.InvariantCulture));
        var leaf = parts[4];
        Require(
            Regex.IsMatch(
                leaf,
                @"\A(?:document-(?:[0-9]{3}|[1-9][0-9]{3,8})\.pdf|packet(?:-(?:fields-v[1-9][0-9]*-)?[a-f0-9]{64})?\.zip)\z"
            )
                && leaf != "document-000.pdf"
        );
        if (!packets.ContainsKey(packet) || purged.Contains(packet))
            Add("inconsistent", "orphanReceipt");
        receipts.Add(key, new(packet, revision, leaf, digest));
        if (leaf.EndsWith(".pdf", StringComparison.Ordinal))
            pdfCounts[(packet, revision)] = pdfCounts.GetValueOrDefault((packet, revision)) + 1;
    }
}
