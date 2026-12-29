using System.Text.Json;
using Xunit;

namespace paprika.Tests;

public sealed partial class StorageIntegrityTests
{
    private const string Location = "https://example.invalid/synthetic";
    private const string Point = "2025-05-01T00:00:00Z";
    private string Inventory => Path.Combine(folder, "inventory.json");
    private string Manifest => Path.Combine(folder, "manifest.json");
    private static string BlobKey => $"packets/{PacketId}/originals/native.pdf";

    private static object Blob(string key, string? digest = null) =>
        new
        {
            key,
            length = Pdf.Length,
            sha256 = digest ?? Digest,
        };

    private void BindRemote()
    {
        Sql("UPDATE artifact_location SET location=$location", ("$location", Location));
        File.WriteAllText(Path.Combine(Root, "azure-artifacts.required"), Sentinel);
    }

    private void WriteInventory(
        object[] objects,
        bool complete = true,
        string location = Location,
        string recoveryPoint = Point
    ) =>
        File.WriteAllText(
            Inventory,
            JsonSerializer.Serialize(
                new
                {
                    format = "paprika-blob-inventory-1",
                    location,
                    recoveryPoint,
                    complete,
                    objects,
                }
            )
        );

    private JsonElement WithInventory(int exit) =>
        Run(exit, "--data-directory", Root, "--blob-inventory", Inventory);

    [Fact]
    public void RemoteInventoryDoesNotVerifyBytesOrRequireACacheOrOverrideLegacyLocalOriginals()
    {
        Seed([Source("native", "azureblob"), Source("legacy", null)]);
        BindRemote();
        Original("legacy.pdf");
        var zip = Receipt("packet.zip", Pdf);
        File.Delete(zip);
        var limited = Check(3);
        Assert.Equal(0, Count(limited, "missing"));
        Kind(limited, "blobInventory");
        var bundleKey = $"packets/{PacketId}/exports/2/packet-{Digest}.zip";
        WriteInventory([Blob(BlobKey), Blob(bundleKey)]);
        var clean = WithInventory(0);
        Assert.Equal(2, Count(clean, "inventoryMatched"));
        Assert.Equal(1, Count(clean, "verified"));
        Assert.Equal(0, Count(clean, "embeddedVerified"));
        Original("native.pdf");
        Assert.Equal(1, Count(WithInventory(0), "cacheVerified"));
        File.AppendAllText(Path.Combine(PacketPath, "native.pdf"), Sentinel);
        var cache = WithInventory(1);
        Assert.Equal(1, Count(cache, "cacheChanged"));
        Assert.Equal(0, Count(cache, "changed"));
        WriteInventory([Blob(BlobKey.ToUpperInvariant()), Blob(bundleKey, new string('0', 64))]);
        var mixed = WithInventory(1);
        Assert.Equal(1, Count(mixed, "missing"));
        Assert.Equal(1, Count(mixed, "changed"));
        Assert.Equal(1, Count(mixed, "extra"));
    }

    [Fact]
    public void IncompleteOrUnboundInventoryNeverClaimsMissingObjects()
    {
        Seed([Source("native", "azureblob")]);
        BindRemote();
        WriteInventory([], complete: false);
        Assert.Equal(0, Count(WithInventory(2), "missing"));
        WriteInventory([], location: Location + "-other");
        Kind(WithInventory(2), "blobInventory");
        WriteInventory([], recoveryPoint: "no-date");
        WithInventory(2);
        WriteInventory([Blob(BlobKey), Blob(BlobKey)]);
        WithInventory(2);
        WriteInventory([Blob("../unsafe")]);
        WithInventory(2);
        WriteInventory([Blob(BlobKey, "not-a-digest")]);
        WithInventory(2);
        File.Delete(Path.Combine(Root, "azure-artifacts.required"));
        Kind(Check(2), "storageBinding");
    }

    private void Backup(params string[] extra)
    {
        var files = Directory
            .EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Select(file => new
            {
                path = Path.GetRelativePath(Root, file).Replace('\\', '/'),
                length = new FileInfo(file).Length,
                sha256 = Pdfs.SourceHash(file),
            })
            .Concat(
                extra.Select(path => new
                {
                    path,
                    length = 0L,
                    sha256 = Digest,
                })
            );
        File.WriteAllText(
            Manifest,
            JsonSerializer.Serialize(
                new
                {
                    format = "paperwork-backup-1",
                    createdAt = Point,
                    files,
                }
            )
        );
    }

    [Fact]
    public void CoordinatedBackupRequiresSameRecoveryPoint()
    {
        Seed([Source("native", "azureblob")]);
        BindRemote();
        Backup();
        WriteInventory([Blob(BlobKey)]);
        Run(0, "--backup-directory", folder, "--blob-inventory", Inventory);
        WriteInventory([Blob(BlobKey)], recoveryPoint: "2025-05-02T00:00:00Z");
        Kind(Run(2, "--backup-directory", folder, "--blob-inventory", Inventory), "blobInventory");
    }

    [Fact]
    public void FullBackupManifestIncludesNonPacketFilesAndUnsafeExecutionOutranksFindings()
    {
        Seed([Source("native")]);
        Original("native.pdf");
        var other = Path.Combine(Root, "other");
        File.WriteAllText(other, Sentinel);
        Backup();
        Assert.Equal(3, Count(Run(0, "--backup-directory", folder), "backupVerified"));
        File.WriteAllText(other, new string('x', Sentinel.Length));
        File.Move(Path.Combine(PacketPath, "native.pdf"), Path.Combine(Root, Sentinel));
        var report = Run(1, "--backup-directory", folder);
        Assert.Equal(1, Count(report, "changed"));
        Assert.Equal(2, Count(report, "missing"));
        Assert.Equal(1, Count(report, "extra"));
        File.WriteAllText(Database + "-wal", Sentinel);
        var unsafeReport = Run(2, "--backup-directory", folder);
        Kind(unsafeReport, "pendingJournal");
        Assert.Equal(1, Count(unsafeReport, "changed"));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/rooted")]
    [InlineData("JOBS.sqlite")]
    [InlineData("file:alias")]
    [InlineData("NUL.txt")]
    [InlineData("dir//file")]
    [InlineData("file.")]
    public void ManifestAliasesAreRejected(string path)
    {
        Seed();
        Backup(path);
        Kind(Run(2, "--backup-directory", folder), "backupManifest");
    }

    [Fact]
    public void MissingDatabaseBadArgumentsAndPendingJournalsAreNeverRepaired()
    {
        Kind(Check(2), "database");
        Assert.False(File.Exists(Database));
        Kind(Run(2, "--data-directory", Sentinel, "--backup-directory", folder), "arguments");
        Run(2, "--data-directory", Root, "--unknown", Sentinel);
        Run(2, "--data-directory", Root, "--data-directory", Root);
        Seed();
        File.WriteAllText(Database + "-journal", Sentinel);
        Kind(Check(2), "pendingJournal");
        File.Delete(Database + "-journal");
        File.WriteAllText(Database, Sentinel);
        Kind(Check(2), "database");
    }

    [Fact]
    public void LinksBeneathAndAboveTheRootAreRejected()
    {
        Seed([Source("native")]);
        var alias = Path.Combine(folder, "alias");
        try
        {
            Directory.CreateSymbolicLink(alias, Root);
        }
        catch (Exception ex)
            when (OperatingSystem.IsWindows()
                && (ex is UnauthorizedAccessException || (ex.HResult & 0xffff) == 1314)
            )
        {
            return; // Windows may require Developer Mode for unprivileged link creation.
        }
        try
        {
            using var output = new StringWriter();
            Assert.Equal(2, StorageCheck.Run(["--data-directory", alias, "--json"], output));
            Assert.DoesNotContain(Sentinel, output.ToString());
        }
        finally
        {
            Directory.Delete(alias);
        }
        File.CreateSymbolicLink(Path.Combine(PacketPath, "native.pdf"), Database);
        Kind(Check(2), "dataTree");
    }

    [Fact]
    public void ConflictingReferencesInvalidKeysAndProviderMismatchesFailSafely()
    {
        Seed([Source("native", hash: new string('a', 64))], [Attachment("native", ".pdf")]);
        Original("native.pdf");
        Kind(Check(1), "originalReference");
        Sql(
            "INSERT INTO export_receipts VALUES($id,$key,$hash)",
            ("$id", PacketId),
            ("$key", "../" + Sentinel),
            ("$hash", Digest)
        );
        Kind(Check(2), "exportReceipt");
        BindRemote();
        Kind(Check(2), "packetRecord");
    }
}
