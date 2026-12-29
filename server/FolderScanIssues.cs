namespace paprika;

internal static class FolderScanIssues
{
    // Persist only known diagnostics. Renderer messages can contain worksheet names and
    // member names can be arbitrary paths. Occurrence numbers identify even repeated names.
    private static string Safe(string? reason) =>
        reason switch
        {
            "This file is empty."
            or "This file needs a valid name."
            or "The supplied file length did not match the bytes read."
            or "The PDF is damaged or not a valid PDF."
            or "The image is damaged, invalid, or exceeds the supported dimensions."
            or "The Office document did not produce any pages."
            or "The Office input is not an OOXML ZIP package."
            or "The Office package does not match its file extension."
            or "The Office package is malformed or uses unsupported XML."
            or "A reviewable file exceeds the 64 MiB source limit."
            or "The packet exceeds the 100 MiB expanded-byte limit."
            or "The packet exceeds the 250-page limit."
            or "The packet exceeds the 250-entry ZIP limit."
            or "The ZIP archive contains no files."
            or "The ZIP archive is damaged or has an incomplete directory."
            or "ZIP64, encrypted directories and split ZIP archives are not supported."
            or "The ZIP entry has an unsafe path, link, or file type."
            or "The ZIP entry is encrypted."
            or "A ZIP directory entry cannot contain file data."
            or "The ZIP entry is damaged or uses unsupported compression."
            or "This ZIP entry is empty."
            or "ZIP entries must be PDF, PNG, JPEG, DOCX or XLSX; nested ZIP files are not supported."
            or "Folder intake cannot read links." => reason,
            "The request exceeds the 20 MiB raw-file limit. No files were checked."
            or "The request exceeds the 20 MiB raw-file limit." =>
                "Reduce this file to 20 MiB or less.",
            _ => "Check the document format, file limits and workflow selection.",
        };

    public static string Rejection(ConnectorImportResult result)
    {
        const int limit = 3;
        var failed = result
            .File?.Entries.Where(e => e.Status is "rejected" or "unavailable")
            .ToArray()
            ?? [];
        if (failed.Length == 0)
            return Safe(result.File?.Reason ?? result.Error);
        var lines = new List<string>
        {
            $"ZIP entries with issues: {failed.Length}. Correct the archive and rescan.",
        };
        foreach (var entry in failed.Take(limit))
        {
            var reason = entry.Status == "unavailable" ? "Intake unavailable." : Safe(entry.Reason);
            lines.Add($"Entry {entry.Occurrence}: {reason}");
        }
        if (failed.Length > limit)
            lines.Add($"{failed.Length - limit} more not shown.");
        return string.Join('\n', lines);
    }
}
