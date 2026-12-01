using System.Buffers.Binary;
using System.IO.Compression;

namespace paprika;

public sealed partial class PacketIntake
{
    private static readonly uint[] ZipCrcTable = BuildZipCrcTable();

    private async Task<(int Code, bool Interrupted)> NormalizeArchive(
        Packet packet,
        string path,
        string scratch,
        SourceOrigin origin,
        IntakeFileOutcome outcome,
        IntakeBudget budget,
        CancellationToken ct,
        CancellationToken requestAborted
    )
    {
        using var input = File.OpenRead(path);
        try
        {
            int expected = CheckZipDirectory(input, budget, ct);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            var entries = archive.Entries;
            if (entries.Count != expected)
                throw new InvalidDataException();
            outcome.Entries.AddRange(
                entries.Select((entry, index) => new IntakeFileOutcome(index + 1, entry.FullName))
            );
            int code = 0;
            var files = 0;
            Directory.CreateDirectory(scratch);
            for (var index = 0; index < entries.Count; index++)
            {
                if (ct.IsCancellationRequested)
                {
                    requestAborted.ThrowIfCancellationRequested();
                    return (FailureCode(code, 503), true);
                }
                var entry = entries[index];
                var entryOutcome = outcome.Entries[index];
                try
                {
                    var directory = CheckEntry(entry);
                    if (directory)
                    {
                        entryOutcome.Status = "directory";
                        continue;
                    }
                    files++;
                    var extension = Path.GetExtension(entry.FullName).ToLowerInvariant();
                    if (extension == ".zip" || !IsSupported(extension))
                        throw new PacketIntakeException(
                            "ZIP entries must be PDF, PNG, JPEG, DOCX or XLSX; nested ZIP files are not supported."
                        );
                    if (entry.Length == 0)
                        throw new PacketIntakeException("This ZIP entry is empty.");
                    // Enforce both declared and actual expanded bytes. Never use entry names
                    // as paths, even after validation: repeated paths are separate occurrences.
                    if (entry.Length > budget.RemainingExpansion)
                        budget.ChargeExpansion(entry.Length);
                    if (IsPreviewable(extension))
                        CheckSourceSize(entry.Length);
                    var memberPath = Path.Combine(scratch, $"{Guid.NewGuid():N}{extension}");
                    await ExpandEntry(entry, memberPath, budget, ct);
                    var hash = Pdfs.SourceHash(memberPath);
                    await NormalizeFile(
                        packet,
                        memberPath,
                        scratch,
                        entry.Name,
                        extension,
                        hash,
                        origin with
                        {
                            ArchiveMember = new(index + 1, entry.FullName, hash),
                        },
                        null,
                        budget,
                        ct
                    );
                    entryOutcome.Validated();
                }
                catch (PacketIntakeException error)
                {
                    entryOutcome.Failed(error);
                    code = FailureCode(code, error.StatusCode);
                }
                catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
                {
                    entryOutcome.Failed(new(ProcessingDeadlineMessage, 503));
                    return (FailureCode(code, 503), true);
                }
                catch (Exception error)
                    when (error
                            is InvalidDataException
                                or EndOfStreamException
                                or NotSupportedException
                    )
                {
                    entryOutcome.Failed(
                        new("The ZIP entry is damaged or uses unsupported compression.")
                    );
                    code = FailureCode(code, 400);
                }
                if (budget.Exhausted)
                    break;
            }
            if (code == 0 && files == 0)
                throw new PacketIntakeException("The ZIP archive contains no files.");
            return (code, false);
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            throw new PacketIntakeException(
                "The ZIP archive is damaged or has an incomplete directory."
            );
        }
    }

    // The framework materializes the entire central directory on Entries. Check it with
    // bounded memory first so a small archive cannot allocate unbounded entry objects.
    private static int CheckZipDirectory(
        FileStream input,
        IntakeBudget budget,
        CancellationToken ct
    )
    {
        const uint endSignature = 0x06054b50;
        const uint entrySignature = 0x02014b50;
        const int endSize = 22;
        var tailLength = (int)Math.Min(input.Length, ushort.MaxValue + endSize);
        var tail = new byte[tailLength];
        input.Position = input.Length - tailLength;
        input.ReadExactly(tail);
        for (var cursor = tailLength - endSize; cursor >= 0; cursor--)
        {
            var end = tail.AsSpan(cursor);
            if (
                BinaryPrimitives.ReadUInt32LittleEndian(end) != endSignature
                || BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length - endSize
            )
                continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
            var bytes = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
            var start = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
            if (
                BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0
                || BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != count
                || count == ushort.MaxValue
                || start == uint.MaxValue
                || bytes == uint.MaxValue
            )
                throw new PacketIntakeException(
                    "ZIP64, encrypted directories and split ZIP archives are not supported."
                );
            long endPosition = input.Length - tailLength + cursor;
            if ((long)start + bytes != endPosition)
                throw new InvalidDataException();
            budget.ChargeEntries(count);
            input.Position = start;
            Span<byte> header = stackalloc byte[46];
            int read = 0;
            while (input.Position < endPosition)
            {
                ct.ThrowIfCancellationRequested();
                if (++read > count || endPosition - input.Position < header.Length)
                    throw new InvalidDataException();
                input.ReadExactly(header);
                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != entrySignature)
                    throw new InvalidDataException();
                input.Position +=
                    BinaryPrimitives.ReadUInt16LittleEndian(header[28..])
                    + BinaryPrimitives.ReadUInt16LittleEndian(header[30..])
                    + BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
            }
            if (input.Position != endPosition || read != count)
                throw new InvalidDataException();
            input.Position = 0;
            return count;
        }
        throw new InvalidDataException();
    }

    private static bool CheckEntry(ZipArchiveEntry entry)
    {
        var fullName = entry.FullName;
        var directory = fullName.EndsWith('/');
        var entryPath = directory ? fullName[..^1] : fullName;
        var fileType = (entry.ExternalAttributes >> 16) & 0xf000;
        if (
            fileType != 0 && fileType != (directory ? 0x4000 : 0x8000)
            || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
            || entryPath.Length is 0 or > 512
            || entryPath.Any(c => c is '\\' or ':' || char.IsControl(c))
            || entryPath.Split('/').Any(part => part is "" or "." or "..")
        )
            throw new PacketIntakeException(
                "The ZIP entry has an unsafe path, link, or file type."
            );
        if (entry.IsEncrypted)
            throw new PacketIntakeException("The ZIP entry is encrypted.");
        if (directory && entry.Length != 0)
            throw new PacketIntakeException("A ZIP directory entry cannot contain file data.");
        return directory;
    }

    private static async Task ExpandEntry(
        ZipArchiveEntry entry,
        string path,
        IntakeBudget budget,
        CancellationToken ct
    )
    {
        await using var input = entry.Open();
        await using var output = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None
        );
        var buffer = new byte[81920];
        long total = 0;
        uint crc = uint.MaxValue;
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) != 0)
        {
            budget.ChargeExpansion(count);
            total += count;
            if (total > entry.Length)
                throw new InvalidDataException();
            for (var i = 0; i < count; i++)
                crc = ZipCrcTable[(crc ^ buffer[i]) & 0xff] ^ (crc >> 8);
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        if (total != entry.Length || ~crc != entry.Crc32)
            throw new InvalidDataException();
    }

    private static uint[] BuildZipCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint crc = index;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xedb88320 ^ (crc >> 1) : crc >> 1;
            table[index] = crc;
        }
        return table;
    }
}
