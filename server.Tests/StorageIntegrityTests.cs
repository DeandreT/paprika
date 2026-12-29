using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace paprika.Tests;

public sealed partial class StorageIntegrityTests : IDisposable
{
    private const string PacketId = "0123456789abcdef0123456789abcdef";
    private const string Sentinel = "synthetic-private-marker";
    private readonly string folder = Path.Combine(
        Path.GetTempPath(),
        $"{Sentinel} # %20 {Guid.NewGuid():N}"
    );
    private string Root => Path.Combine(folder, "data");
    private string Database => Path.Combine(Root, "jobs.sqlite");
    private string PacketPath => Path.Combine(Root, PacketId);
    private static readonly byte[] Pdf = "%PDF-1.4 synthetic"u8.ToArray();
    private static string Digest => ArtifactStorage.Hash(Pdf);
    private static readonly string[] Status = ["clean", "findings", "error", "limited"];

    public StorageIntegrityTests() => Directory.CreateDirectory(Root);

    private void Sql(string sql, params (string Name, object Value)[] values)
    {
        using var db = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()
        );
        db.Open();
        using var q = db.CreateCommand();
        q.CommandText = sql;
        foreach (var (name, value) in values)
            q.Parameters.AddWithValue(name, value);
        q.ExecuteNonQuery();
    }

    private void Seed(object[]? sources = null, object[]? attachments = null)
    {
        Directory.CreateDirectory(PacketPath);
        var packet = JsonSerializer.Serialize(
            new
            {
                id = PacketId,
                revision = 4,
                name = Sentinel,
                sources = sources ?? [],
                attachments = attachments ?? [],
            }
        );
        Sql(
            """
            PRAGMA journal_mode=WAL;
            CREATE TABLE packets(id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE operations_tombstones(packet_id TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE artifact_location(id INTEGER PRIMARY KEY,location TEXT NOT NULL);
            CREATE TABLE export_receipts(packet_id TEXT NOT NULL,key TEXT NOT NULL,sha256 TEXT NOT NULL, PRIMARY KEY(packet_id,key));
            INSERT INTO artifact_location VALUES(1,'filesystem');
            INSERT INTO packets VALUES($id,$json);
            """,
            ("$id", PacketId),
            ("$json", packet)
        );
    }

    private static object Source(
        string id,
        string? provider = "filesystem",
        string? hash = "default"
    ) =>
        new
        {
            id,
            extension = ".pdf",
            artifactProvider = provider,
            sha256 = hash == "default" ? Digest : hash,
        };

    private static object Attachment(string id, string extension) =>
        new
        {
            id,
            extension,
            sizeBytes = Pdf.Length,
            sha256 = Digest,
            artifactProvider = "filesystem",
        };

    private void Original(string file) => File.WriteAllBytes(Path.Combine(PacketPath, file), Pdf);

    private string[] Snapshot() =>
        Directory
            .EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Order()
            .Select(path =>
                $"{path}:{File.GetLastWriteTimeUtc(path).Ticks}:{Pdfs.SourceHash(path)}"
            )
            .ToArray();

    private JsonElement Run(int exit, params string[] args)
    {
        var before = Snapshot();
        using var output = new StringWriter();
        int result = StorageCheck.Run([.. args, "--json"], output);
        Assert.Equal(before, Snapshot());
        var text = output.ToString();
        foreach (var secret in new[] { Sentinel, folder, PacketId, Digest, "example.invalid" })
            Assert.DoesNotContain(secret, text);
        using var doc = JsonDocument.Parse(text);
        var report = doc.RootElement;
        Assert.Equal("paprika-storage-check-1", report.GetProperty("format").GetString());
        Assert.True(result == exit, text);
        Assert.Equal(Status[exit], report.GetProperty("status").GetString());
        return report.Clone();
    }

    private JsonElement Check(int exit) => Run(exit, "--data-directory", Root);

    private static int Count(JsonElement report, string key) =>
        report.GetProperty("counts").GetProperty(key).GetInt32();

    private static void Kind(JsonElement report, string key) =>
        Assert.Contains(report.GetProperty("findings").EnumerateArray(), item =>
            item.GetProperty("kind").GetString() == key
        );

    [Fact]
    public void RealStoreAndApprovedDemoExportAreCleanAfterShutdown()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["paprika:DataDirectory"] = Root }
            )
            .Build();
        var store = new Store(config);
        var demo = Worker.Demo(store);
        demo.Status = "approved";
        demo.Documents.Add(new() { Type = "bol", PageIds = [demo.Pages[0].Id] });
        store.Save(demo);
        store.WithApprovedRevision(demo.Id, (db, tx, packet) =>
            Pdfs.ApprovedExport(db, tx, packet, store)
        );
        using var connection = new SqliteConnection(store.ConnectionString);
        SqliteConnection.ClearPool(connection);
        var report = Check(0);
        Assert.Equal(3, Count(report, "verified"));
        Assert.Equal(1, Count(report, "embeddedVerified"));
        Assert.False(File.Exists(Database + "-shm"));
        Assert.False(File.Exists(Database + "-wal"));
    }

    [Fact]
    public void ReadOnlyWalModeDatabaseAndOriginalNeedNoWritableSidecars()
    {
        Seed([Source("native")]);
        Original("native.pdf");
        var files = new[] { Database, Path.Combine(PacketPath, "native.pdf") };
        try
        {
            foreach (var path in files)
                File.SetAttributes(path, FileAttributes.ReadOnly);
            Assert.Equal(1, Count(Check(0), "verified"));
            Assert.False(File.Exists(Database + "-wal"));
            Assert.False(File.Exists(Database + "-shm"));
        }
        finally
        {
            foreach (var path in files)
                File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void ArchivedNativeSharedBytesConvertedAndZipMembersAreCountedOncePerPhysicalPath()
    {
        Seed(
            [Source("native"), Source("rendered"), Source("member")],
            [
                Attachment("native", ".pdf"),
                Attachment("office", ".xlsx"),
                Attachment("archive", ".zip"),
            ]
        );
        foreach (
            var file in new[]
            {
                "native.pdf",
                "office.xlsx",
                "archive.zip",
                "member.pdf",
                "rendered.pdf",
            }
        )
            Original(file);
        Tombstone("logical archive; originals and document history retained");
        Directory.CreateDirectory(Path.Combine(Root, "deliveries"));
        File.WriteAllBytes(Path.Combine(Root, "deliveries", "retained.zip"), Pdf);
        Assert.Equal(5, Count(Check(0), "verified"));
        File.Delete(Path.Combine(PacketPath, "office.xlsx"));
        File.WriteAllText(Path.Combine(PacketPath, "member.pdf"), Sentinel);
        Original("uncommitted.pdf.tmp");
        var report = Check(1);
        Assert.Equal(1, Count(report, "missing"));
        Assert.Equal(1, Count(report, "changed"));
        Assert.Equal(1, Count(report, "extra"));
        Kind(report, "temporary");
    }

    [Fact]
    public void LegacyHashCoverageDoesNotHideMissingOrExtraBytesAndOutputIsBounded()
    {
        Seed([Source("legacy", null, null)]);
        Sql("DROP TABLE artifact_location; DROP TABLE export_receipts;");
        Original("legacy.pdf");
        Assert.Equal(2, Count(Check(3), "unverifiable"));
        File.Delete(Path.Combine(PacketPath, "legacy.pdf"));
        for (int i = 0; i < 110; i++)
            Original($"{Sentinel}{i}.pdf");
        var report = Check(1);
        Assert.Equal(1, Count(report, "missing"));
        Assert.Equal(110, Count(report, "extra"));
        Assert.Equal(100, report.GetProperty("findings").GetArrayLength());
        Assert.Equal(13, report.GetProperty("omitted").GetInt32());
    }

    private void Tombstone(string action, string packetId = PacketId) =>
        Sql(
            "INSERT OR REPLACE INTO operations_tombstones VALUES($id,$json)",
            ("$id", packetId),
            ("$json", JsonSerializer.Serialize(new { packetId, action }))
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetentionLimitCountsEveryActionRegardlessOfArchiveOrder(bool archiveFirst)
    {
        const string archive = "logical archive; originals and document history retained";
        const string complete = "permanently deleted; audit tombstone retained";
        var deleted = new string('a', 32);
        Seed();
        if (archiveFirst)
            Tombstone(archive);
        else
            Tombstone(complete, deleted);
        Tombstone("permanent deletion requested", new string('b', 32));
        Kind(CheckBoundary(1), "purgeInterrupted");

        if (archiveFirst)
            Tombstone(complete, deleted);
        else
            Tombstone(archive);
        var report = CheckBoundary(2);
        Assert.Equal("error", report.GetProperty("status").GetString());
        Kind(report, "retention");

        JsonElement CheckBoundary(int expectedExit)
        {
            using var output = new StringWriter();
            var exit = StorageCheck.Run(
                ["--data-directory", Root, "--json"],
                output,
                retentionLimit: 2
            );
            Assert.Equal(expectedExit, exit);
            using var doc = JsonDocument.Parse(output.ToString());
            return doc.RootElement.Clone();
        }
    }

    [Fact]
    public void InterruptedPurgeStillRequiresOriginalsButCompletedPurgeOnlyChecksForResidue()
    {
        Seed([Source("native")]);
        Tombstone("permanent deletion requested");
        var interrupted = Check(1);
        Kind(interrupted, "purgeInterrupted");
        Assert.Equal(1, Count(interrupted, "missing"));
        Tombstone("permanently deleted; audit tombstone retained");
        Sql("DELETE FROM packets");
        Directory.Delete(PacketPath);
        Check(0);
        Directory.CreateDirectory(PacketPath);
        Original("residual.pdf");
        Kind(Check(1), "purgeResidual");
    }

    private string Receipt(string leaf, byte[] bytes, int revision = 2)
    {
        var digest = ArtifactStorage.Hash(bytes);
        var key = $"packets/{PacketId}/exports/{revision}/{leaf}";
        Sql(
            "INSERT INTO export_receipts VALUES($id,$key,$hash)",
            ("$id", PacketId),
            ("$key", key),
            ("$hash", digest)
        );
        var target = Path.Combine(
            PacketPath,
            "exports",
            revision.ToString(),
            leaf.Insert(leaf.Length - 4, "-" + digest)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, bytes);
        return target;
    }

    private static byte[] Bundle(
        string variant = "plain",
        string file = "001-bol.pdf",
        int revision = 2,
        byte[]? pdf = null,
        object? historicalManifest = null
    )
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            if (variant != "plain")
                zip.CreateEntry("platform.json");
            if (variant == "fields")
                zip.CreateEntry("fields.json");
            using (var entry = zip.CreateEntry(file).Open())
                entry.Write(pdf ?? Pdf);
            using var manifest = zip.CreateEntry("manifest.json").Open();
            JsonSerializer.Serialize(
                manifest,
                historicalManifest
                    ?? new
                    {
                        id = PacketId,
                        revision,
                        sources = Array.Empty<object>(),
                        attachments = Array.Empty<object>(),
                        documents = new[] { new { file, type = "bol" } },
                    }
            );
        }
        return buffer.ToArray();
    }

    private static byte[] HistoricalBundle(byte[] pdf) =>
        Bundle(
            pdf: pdf,
            historicalManifest: new
            {
                id = PacketId,
                revision = 2,
                sources = new[]
                {
                    new
                    {
                        id = "native",
                        name = Sentinel,
                        pageCount = 1,
                        sha256 = Digest,
                    },
                },
                documents = new[] { new { file = "001-bol.pdf", type = "bol" } },
            }
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreAttachmentBundleStillChecksEmbeddedPdfAfterPacketResave(bool resaved)
    {
        Seed([Source("native")]);
        if (!resaved)
            Sql("UPDATE packets SET json=json_remove(json,'$.attachments')");
        Original("native.pdf");
        Receipt("document-001.pdf", Pdf);
        var original = Receipt("packet.zip", HistoricalBundle(Pdf));
        Assert.Equal(1, Count(Check(0), "embeddedVerified"));

        File.Delete(original);
        Sql(
            "DELETE FROM export_receipts WHERE key=$key",
            ("$key", $"packets/{PacketId}/exports/2/packet.zip")
        );
        Receipt("packet.zip", HistoricalBundle("%PDF-1.4 altered"u8.ToArray()));
        var changed = Check(1);
        Assert.Equal(3, Count(changed, "verified"));
        Assert.Equal(0, Count(changed, "embeddedVerified"));
        Assert.Equal(
            "embeddedPdf",
            Assert
                .Single(changed.GetProperty("findings").EnumerateArray())
                .GetProperty("kind")
                .GetString()
        );
    }

    [Fact]
    public void PreAttachmentBundleCannotOmitAnExpectedAttachment()
    {
        Seed([Source("native")], [Attachment("native", ".pdf")]);
        Original("native.pdf");
        Receipt("document-001.pdf", Pdf);
        Receipt("packet.zip", HistoricalBundle(Pdf));
        Kind(Check(1), "bundleManifest");
    }

    [Fact]
    public void AllHistoricalReceiptsIncludingEvidenceAndFieldsVariantsAreChecked()
    {
        Seed();
        var old = Receipt("document-001.pdf", Pdf, 1);
        Receipt("document-001.pdf", Pdf);
        Receipt("packet.zip", Bundle());
        Receipt($"packet-{Digest}.zip", Bundle("platform"));
        var fields = Receipt($"packet-fields-v1-{Digest}.zip", Bundle("fields"));
        var report = Check(0);
        Assert.Equal(5, Count(report, "verified"));
        Assert.Equal(3, Count(report, "embeddedVerified"));
        File.Delete(old);
        File.AppendAllText(fields, Sentinel);
        var changed = Check(1);
        Assert.Equal(1, Count(changed, "missing"));
        Assert.Equal(1, Count(changed, "changed"));
    }

    [Fact]
    public void OversizedBundleDirectoryStopsBeforeEntryProcessing()
    {
        Seed();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            for (int i = 0; i < 4097; i++)
                zip.CreateEntry($"{i}.pdf");
        Receipt("packet.zip", buffer.ToArray());
        Kind(Check(2), "bundleRead");
    }

    [Theory]
    [InlineData("different", "embeddedPdf")]
    [InlineData("receipt", "embeddedReceipt")]
    [InlineData("traversal", "bundleManifest")]
    [InlineData("revision", "bundleManifest")]
    [InlineData("broken", "bundleManifest")]
    public void MatchingOuterHashDoesNotMaskBrokenContents(string defect, string kind)
    {
        Seed();
        if (defect != "receipt")
            Receipt("document-001.pdf", Pdf);
        Receipt(
            "packet.zip",
            defect switch
            {
                "different" => Bundle(pdf: [1]),
                "traversal" => Bundle(file: "../" + Sentinel),
                "revision" => Bundle(revision: 1),
                "broken" => Pdf,
                _ => Bundle(),
            }
        );
        Kind(Check(1), kind);
    }

    public void Dispose() => Directory.Delete(folder, true);
}
