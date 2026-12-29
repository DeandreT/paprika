using System.Security.Cryptography;
using System.Text.Json;

namespace paprika;

// Deliberately independent of Store, hosting, configuration and the live storage clients.
internal sealed partial class StorageCheck
{
    private const int MaxRecords = 200_000;
    private const int MaxJson = 32 * 1024 * 1024;
    private static readonly JsonDocumentOptions StrictJson = new()
    {
        AllowDuplicateProperties = false,
    };
    private readonly List<Finding> findings = [];
    private readonly Dictionary<string, int> counts = new()
    {
        ["packets"] = 0,
        ["verified"] = 0,
        ["embeddedVerified"] = 0,
        ["backupVerified"] = 0,
        ["inventoryMatched"] = 0,
        ["cacheVerified"] = 0,
        ["cacheChanged"] = 0,
        ["missing"] = 0,
        ["changed"] = 0,
        ["extra"] = 0,
        ["unverifiable"] = 0,
        ["inconsistent"] = 0,
        ["errors"] = 0,
    };
    private string phase = "arguments";
    private int total;
    private int exit;
    private string root = "";

    private sealed record Finding(string Code, string Kind, int Reference);

    private int retentionLimit;

    internal static int Run(string[] args, TextWriter output, int retentionLimit = MaxRecords)
    {
        var check = new StorageCheck { retentionLimit = Math.Min(retentionLimit, MaxRecords) };
        try
        {
            check.Execute(args);
        }
        catch (Exception)
        {
            // Paths, exception text, SQLite values and archive names are not safe diagnostics.
            check.Add("errors", check.phase);
        }
        var status = new[] { "clean", "findings", "error", "limited" }[check.exit];
        if (args.Contains("--json"))
            output.WriteLine(
                JsonSerializer.Serialize(
                    new
                    {
                        format = "paprika-storage-check-1",
                        status,
                        check.counts,
                        check.findings,
                        omitted = check.total - check.findings.Count,
                    },
                    Contract.Json
                )
            );
        else
        {
            output.WriteLine($"Storage check: {status}");
            foreach (var item in check.counts)
                output.WriteLine($"{item.Key}: {item.Value}");
            foreach (var f in check.findings)
                output.WriteLine($"{f.Code}: {f.Kind} ({f.Reference})");
            if (check.total > check.findings.Count)
                output.WriteLine($"Omitted: {check.total - check.findings.Count}");
            if (check.phase == "arguments")
                output.WriteLine(
                    "storage-check (--data-directory DIR | --backup-directory DIR) [--blob-inventory FILE] [--json]"
                );
        }
        return check.exit;
    }

    private void Add(string code, string kind, int reference = 0)
    {
        counts[code]++;
        total++;
        if (findings.Count < 100)
            findings.Add(new(code, kind, reference));
        else if (code == "errors")
            findings[^1] = new(code, kind, reference);
        if (code == "errors")
            exit = 2;
        else if (code == "unverifiable")
            exit = exit == 0 ? 3 : exit;
        else if (exit != 2)
            exit = 1;
    }

    private void Execute(string[] args)
    {
        var options = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (option == "--json")
            {
                options.Add(option, "");
                continue;
            }
            Require(option is "--data-directory" or "--backup-directory" or "--blob-inventory");
            var value = args[++i];
            Require(
                !string.IsNullOrWhiteSpace(value)
                    && !value.StartsWith("--", StringComparison.Ordinal)
            );
            options.Add(option, value);
        }
        var backup = options.GetValueOrDefault("--backup-directory");
        var data = options.GetValueOrDefault("--data-directory");
        Require((backup is null) != (data is null));
        phase = "dataTree";
        root = LocalPath(data ?? Path.Combine(backup!, "data"));
        Scan(root, "", backup is not null);
        if (backup is not null)
        {
            phase = "backupManifest";
            VerifyBackup(Path.Combine(backup, "manifest.json"));
        }
        ReadDatabase();
        phase = "blobInventory";
        if (options.TryGetValue("--blob-inventory", out var inventory))
            ReadInventory(inventory);
        else if (remote)
            Add("unverifiable", "blobInventory");
        phase = "artifacts";
        Compare();
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidDataException();
    }

    private static bool Hex(string? value, int size = 64) =>
        value?.Length == size && value.All(char.IsAsciiHexDigit);

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}
