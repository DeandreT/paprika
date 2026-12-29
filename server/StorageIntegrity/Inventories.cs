using System.Text.Json;
using System.Text.RegularExpressions;

namespace paprika;

internal sealed partial class StorageCheck
{
    private sealed record Stamp(long Length, string Digest);

    private readonly HashSet<string> files = new(StringComparer.Ordinal);
    private readonly HashSet<string> packetDirectories = [];
    private Dictionary<string, Stamp>? blobs;
    private DateTimeOffset? backupTime;
    private int entries;

    // Inspect ancestors before descendants. A stopped, trusted local tree is required throughout.
    private static string LocalPath(string path)
    {
        Require(
            !path.StartsWith(@"\\", StringComparison.Ordinal)
                && !path.StartsWith("//", StringComparison.Ordinal)
        );
        var full = Path.GetFullPath(path);
        Require(!full.StartsWith(@"\\", StringComparison.Ordinal));
        var current = Path.GetPathRoot(full)!;
        if (OperatingSystem.IsWindows())
            Require(new DriveInfo(current).DriveType != DriveType.Network);
        foreach (
            var part in full[current.Length..]
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
        )
        {
            Require(!part.Contains(':'));
            current = Path.Combine(current, part);
            CheckAttributes(current);
        }
        return full;
    }

    private static bool CheckAttributes(string path)
    {
        var attributes = File.GetAttributes(path);
        Require((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0);
        return attributes.HasFlag(FileAttributes.Directory);
    }

    private void Scan(string dir, string prefix, bool all, int depth = 0)
    {
        Require(depth <= 64);
        foreach (var path in Directory.EnumerateFileSystemEntries(dir))
        {
            var name = Path.GetFileName(path);
            var relative = prefix + name;
            Require(++entries <= MaxRecords && relative.Length <= 1024);
            if (CheckAttributes(path))
            {
                if (depth == 0 && Hex(name, 32))
                    packetDirectories.Add(name);
                if (all || depth > 0 || Hex(name, 32))
                    Scan(path, relative + "/", all, depth + 1);
            }
            else
                files.Add(relative);
        }
    }

    private static JsonDocument ReadJson(string path)
    {
        using var stream = File.OpenRead(LocalPath(path));
        Require(stream.Length is > 0 and <= MaxJson);
        return JsonDocument.Parse(stream, StrictJson);
    }

    private static DateTimeOffset Timestamp(JsonElement value)
    {
        var text = value.GetString()!;
        Require(Regex.IsMatch(text, @"(Z|[+-][0-9]{2}:[0-9]{2})\z"));
        var time = value.GetDateTimeOffset();
        Require(time > DateTimeOffset.MinValue && time <= DateTimeOffset.UtcNow.AddMinutes(5));
        return time;
    }

    private static string Text(JsonElement item, string name) =>
        item.GetProperty(name).GetString()!;

    private static void SafeRelative(string key)
    {
        Require(!string.IsNullOrWhiteSpace(key) && key.Length <= 1024);
        foreach (var segment in key.Split('/'))
        {
            Require(segment.Length > 0 && !segment.EndsWith('.') && !segment.EndsWith(' '));
            Require(!segment.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c)));
            Require(
                !Regex.IsMatch(
                    segment,
                    @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                )
            );
        }
    }

    private static Dictionary<string, Stamp> Index(JsonElement array, string field, bool local)
    {
        Require(array.GetArrayLength() <= MaxRecords);
        var result = new Dictionary<string, Stamp>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array.EnumerateArray())
        {
            var key = Text(item, field);
            SafeRelative(key);
            Require(!local || names.Add(key));
            var length = item.GetProperty("length").GetInt64();
            var digest = Text(item, "sha256");
            Require(length >= 0 && Hex(digest));
            result.Add(key, new(length, digest.ToLowerInvariant()));
        }
        return result;
    }

    private void VerifyBackup(string path)
    {
        using var manifest = ReadJson(path);
        var json = manifest.RootElement;
        Require(Text(json, "format") == "paperwork-backup-1");
        backupTime = Timestamp(json.GetProperty("createdAt"));
        var index = Index(json.GetProperty("files"), "path", true);
        Require(index.ContainsKey("jobs.sqlite"));
        var number = 0;
        foreach (var (key, stamp) in index)
        {
            number++;
            var file = Path.Combine(root, key);
            if (!files.Contains(key))
                Add("missing", "backupFile", number);
            else if (new FileInfo(file).Length != stamp.Length || Hash(file) != stamp.Digest)
                Add("changed", "backupFile", number);
            else
                counts["backupVerified"]++;
        }
        foreach (var key in files)
            if (!index.ContainsKey(key))
                Add("extra", "backupFile");
    }

    private void ReadInventory(string path)
    {
        using var inventory = ReadJson(path);
        var json = inventory.RootElement;
        Require(remote && Text(json, "format") == "paprika-blob-inventory-1");
        Require(Text(json, "location") == location && json.GetProperty("complete").GetBoolean());
        var time = Timestamp(json.GetProperty("recoveryPoint"));
        Require(backupTime is null || backupTime == time);
        blobs = Index(json.GetProperty("objects"), "key", false);
    }
}
