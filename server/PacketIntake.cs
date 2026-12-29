using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PdfSharp.Pdf.IO;

namespace paprika;

public sealed class IntakeFileOutcome(int occurrence, string name)
{
    public int Occurrence { get; } = occurrence;
    public string Name { get; } = name;
    public string Status { get; internal set; } = "notChecked";
    public string? Reason { get; internal set; }
    public List<IntakeFileOutcome> Entries { get; } = [];

    internal void Validated()
    {
        Status = "validatedNotAccepted";
        Reason = "Validated, but no files in this submission were accepted.";
    }

    internal void Failed(PacketIntakeException error)
    {
        Status = error.StatusCode == 503 ? "unavailable" : "rejected";
        Reason = error.Message;
    }
}

public sealed record IntakeError(
    string Error,
    string Retry,
    IReadOnlyList<IntakeFileOutcome> Files,
    bool? Accepted = false
);

internal sealed record IntakeFile(
    string Name,
    long Length,
    Func<Stream> Open,
    bool ExpectedField = true
);

internal sealed record IntakeResult(
    Packet? Packet,
    int Code,
    IntakeError? Error,
    bool Replayed = false
);

public sealed partial class PacketIntake(
    Store store,
    IPacketOfficeRenderer office,
    ILogger<PacketIntake> logger
)
{
    internal const int MaximumFiles = 50;
    internal const long MaximumRawBytes = 25L * 1024 * 1024;
    internal const long MaximumRequestBytes = 26L * 1024 * 1024;
    internal const int MaximumArchiveEntries = 250;
    internal const long MaximumExpandedBytes = 100L * 1024 * 1024;
    internal const int MaximumPages = 250;
    private const long MaximumSourceBytes = 64L * 1024 * 1024;
    private const string ProcessingDeadlineMessage =
        "Intake exceeded the two-minute processing limit.";
    private static readonly TimeSpan IntakeTime = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim[] intakeKeys = Enumerable
        .Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    internal static bool IsPreviewable(string extension) =>
        extension is ".pdf" or ".png" or ".jpg" or ".jpeg";

    internal static bool IsSupported(string extension) =>
        IsPreviewable(extension) || extension is ".zip" or ".docx" or ".xlsx";

    internal static string FileName(string name) => Path.GetFileName(name.Replace('\\', '/'));

    internal async Task<IntakeResult> SubmitAsync(
        Packet packet,
        IReadOnlyList<IntakeFile> files,
        string? key,
        WorkflowSelection selection,
        CancellationToken requestAborted,
        Func<PacketAttachment, string>? folderKey = null,
        long rawLimit = MaximumRawBytes
    )
    {
        var outcomes = files
            .Select((file, index) => new IntakeFileOutcome(index + 1, file.Name))
            .ToArray();
        IntakeResult Reject(int code, string error, bool? accepted = false) =>
            new(
                null,
                code,
                new(
                    error,
                    code switch
                    {
                        503 => "Retry the same files with the same key when intake is available.",
                        409 when error == Store.IntakeKeyConflict =>
                            "Use a new key for a different submission.",
                        _ =>
                            "Correct the reported problems and resubmit the entire packet. No key was used by this failed intake.",
                    },
                    outcomes,
                    accepted
                )
            );

        if (files.Count == 0)
            return Reject(400, "Upload at least one file using the files field.");
        if (files.Count > MaximumFiles)
            return Reject(
                413,
                $"The request exceeds the {MaximumFiles}-file limit. No files were checked."
            );
        var rawLimitMessage =
            $"The request exceeds the {rawLimit / (1024 * 1024)} MiB raw-file limit.";
        if (files.Sum(file => file.Length) > rawLimit)
            return Reject(413, $"{rawLimitMessage} No files were checked.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(IntakeTime);
        var ct = deadline.Token;
        var directory = Path.Combine(store.Root, packet.Id);
        var scratch = Path.Combine(directory, ".normalize");
        var budget = new IntakeBudget();
        var staged =
            new List<(PacketAttachment Attachment, string Path, IntakeFileOutcome Outcome)>();
        IntakeFileOutcome? current = null;
        SemaphoreSlim? keyLock = null;
        var holdKey = false;
        var keepFiles = false;
        var acceptStarted = false;
        var code = 0;
        try
        {
            Directory.CreateDirectory(directory);
            long copied = 0;
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                current = outcomes[index];
                ct.ThrowIfCancellationRequested();
                if (
                    !file.ExpectedField
                    || string.IsNullOrWhiteSpace(file.Name)
                    || file.Name.Any(char.IsControl)
                    || file.Length <= 0
                )
                {
                    current.Failed(
                        new(
                            !file.ExpectedField ? "Upload this file using the files field."
                            : file.Length <= 0 ? "This file is empty."
                            : "This file needs a valid name."
                        )
                    );
                    code = 400;
                    continue;
                }
                var attachment = new PacketAttachment
                {
                    Name = file.Name,
                    Extension = Path.GetExtension(file.Name).ToLowerInvariant(),
                    Occurrence = index + 1,
                };
                var path = IsSupported(attachment.Extension)
                    ? store.AttachmentPath(packet, attachment)
                    : Path.Combine(directory, $"{attachment.Id}.upload");
                await using var input = file.Open();
                await using var output = new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                );
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int count;
                while ((count = await input.ReadAsync(buffer, ct)) != 0)
                {
                    copied += count;
                    if (copied > rawLimit)
                        throw new PacketIntakeException(rawLimitMessage, 413);
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    attachment.SizeBytes += count;
                }
                if (attachment.SizeBytes != file.Length)
                {
                    current.Failed(new("The supplied file length did not match the bytes read."));
                    code = 400;
                    continue;
                }
                attachment.Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                packet.Attachments.Add(attachment);
                staged.Add((attachment, path, current));
            }

            current = null;
            if (staged.Count == files.Count)
            {
                if (folderKey is not null)
                    key = folderKey(packet.Attachments.Single());
                var lockKey = packet.ProcessorSubmission?.Binding ?? key;
                if (lockKey is not null)
                {
                    keyLock = intakeKeys[
                        (int)((uint)StringComparer.Ordinal.GetHashCode(lockKey) % intakeKeys.Length)
                    ];
                    await keyLock.WaitAsync(ct);
                    holdKey = true;
                }
                if (store.FindIntakeReplay(packet, key, selection) is { } early)
                    return early.Packet is { } original
                        ? new(original, early.Code, null, Replayed: true)
                        : Reject(early.Code, early.Error!);
            }

            foreach (var (attachment, path, outcome) in staged)
            {
                current = outcome;
                ct.ThrowIfCancellationRequested();
                var interrupted = false;
                var origin = new SourceOrigin(
                    attachment.Id,
                    attachment.Occurrence,
                    attachment.Name,
                    attachment.Sha256!
                );
                try
                {
                    if (attachment.Extension == ".zip")
                    {
                        var (entryError, archiveInterrupted) = await NormalizeArchive(
                            packet,
                            path,
                            scratch,
                            origin,
                            outcome,
                            budget,
                            ct,
                            requestAborted
                        );
                        interrupted = archiveInterrupted;
                        if (entryError != 0)
                        {
                            outcome.Failed(
                                new(
                                    interrupted
                                        ? ProcessingDeadlineMessage
                                        : "One or more ZIP entries could not be accepted.",
                                    entryError
                                )
                            );
                            code = FailureCode(code, entryError);
                        }
                        else
                            outcome.Validated();
                    }
                    else
                    {
                        await NormalizeFile(
                            packet,
                            path,
                            scratch,
                            attachment.Name,
                            attachment.Extension,
                            attachment.Sha256!,
                            origin,
                            attachment,
                            budget,
                            ct
                        );
                        outcome.Validated();
                    }
                }
                catch (PacketIntakeException error)
                {
                    outcome.Failed(error);
                    code = FailureCode(code, error.StatusCode);
                }
                if (interrupted || budget.Exhausted)
                    break;
            }

            if (outcomes.Any(outcome => outcome.Status != "validatedNotAccepted"))
                return Reject(code, "The packet was not accepted. See the outcome for each file.");

            current = null;
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(scratch))
                Directory.Delete(scratch, recursive: true);
            acceptStarted = true;
            keepFiles = true; // Retain potentially committed files until the result is known.
            var accepted = store.Accept(packet, key, selection);
            keepFiles = accepted.Packet?.Id == packet.Id;
            return accepted.Packet is { } saved
                ? new(saved, accepted.Code, null, Replayed: !keepFiles)
                : Reject(accepted.Code, accepted.Error!);
        }
        catch (PacketIntakeException error)
        {
            current?.Failed(error);
            return Reject(error.StatusCode, error.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            current?.Failed(new(ProcessingDeadlineMessage, 503));
            var resultCode = FailureCode(code, 503);
            return Reject(
                resultCode,
                resultCode == 503
                    ? ProcessingDeadlineMessage
                    : "The packet was not accepted. See the outcome for each file."
            );
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or SqliteException
                        or WorkflowException
            )
        {
            if (acceptStarted)
            {
                // A lost commit acknowledgement must not delete durable originals. If the
                // database cannot confirm either outcome, retain the files for recovery.
                keepFiles = true;
                try
                {
                    var saved = store.Get(packet.Id);
                    keepFiles = saved is not null;
                    if (saved is not null)
                        return new(saved, 200, null);
                }
                catch (SqliteException)
                {
                    // Leave the caller free to reconcile this attempt with the same key.
                }
            }
            const string unavailable =
                "Local intake or artifact storage is temporarily unavailable.";
            current?.Failed(new(unavailable, 503));
            return Reject(503, unavailable, acceptStarted && keepFiles ? null : false);
        }
        finally
        {
            if (holdKey)
                keyLock!.Release();
            if (!keepFiles && Directory.Exists(directory))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(
                        "Could not remove the intake staging directory {PacketId}.",
                        packet.Id
                    );
                }
            }
        }
    }

    private static int FailureCode(int existing, int current) =>
        existing == 413 || current == 413 ? 413
        : existing == 400 || current == 400 ? 400
        : current;

    private async Task NormalizeFile(
        Packet packet,
        string path,
        string scratch,
        string name,
        string extension,
        string hash,
        SourceOrigin origin,
        PacketAttachment? attachment,
        IntakeBudget budget,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        if (IsPreviewable(extension))
        {
            var source = new Source
            {
                Name = name,
                Extension = extension,
                PageCount = ValidateSource(path, extension),
                Sha256 = hash,
                Origin = origin,
            };
            budget.ChargePages(source.PageCount);
            if (attachment is null)
                File.Move(path, store.SourcePath(packet, source));
            else
                source.Id = attachment.Id; // A submitted native file is already a preview source.
            packet.Sources.Add(source);
            return;
        }
        if (extension is not (".docx" or ".xlsx"))
            throw new PacketIntakeException(
                "Use PDF, PNG, JPEG, DOCX or XLSX files, or a ZIP of those files."
            );

        var workspace = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var outputs = await office.RenderAsync(
            new(path, extension, workspace, budget.RemainingExpansion, budget.RemainingPages)
            {
                ChargeExpansion = budget.ChargeExpansion,
            },
            ct
        );
        if (outputs.Count == 0)
            throw new PacketIntakeException("The Office document did not produce any pages.");
        var lastSheet = 0;
        foreach (var output in outputs)
        {
            ct.ThrowIfCancellationRequested();
            var pdf = CheckOfficeOutput(workspace, output.PdfPath);
            if (
                string.IsNullOrWhiteSpace(output.Renderer)
                || (
                    extension == ".docx"
                    && (
                        outputs.Count != 1
                        || output.WorksheetOrdinal is not null
                        || output.WorksheetName is not null
                    )
                )
                || (
                    extension == ".xlsx"
                    && (
                        output.WorksheetOrdinal is not int ordinal
                        || ordinal <= lastSheet
                        || string.IsNullOrWhiteSpace(output.WorksheetName)
                    )
                )
            )
                throw new PacketIntakeException(
                    "The local renderer returned invalid worksheet lineage.",
                    503
                );
            lastSheet = output.WorksheetOrdinal ?? lastSheet;
            CheckSourceSize(pdf.Length);
            int pages = ValidateSource(pdf.FullName, ".pdf");
            budget.ChargePages(pages);
            var source = new Source
            {
                Name = name,
                Extension = ".pdf",
                PageCount = pages,
                Sha256 = Pdfs.SourceHash(pdf.FullName),
                Origin = origin with
                {
                    WorksheetOrdinal = output.WorksheetOrdinal,
                    WorksheetName = output.WorksheetName,
                    Renderer = output.Renderer,
                },
            };
            File.Move(pdf.FullName, store.SourcePath(packet, source));
            packet.Sources.Add(source);
        }
    }

    private static FileInfo CheckOfficeOutput(string workspace, string path)
    {
        var pdf = new FileInfo(path);
        var relative = Path.GetRelativePath(workspace, pdf.FullName);
        if (
            !Path.IsPathFullyQualified(path)
            || Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !pdf.Exists
            || !pdf.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || (pdf.Attributes & FileAttributes.ReparsePoint) != 0
        )
            throw new PacketIntakeException("The local renderer did not return a usable PDF.", 503);
        for (
            var parent = pdf.Directory;
            parent is not null && parent.FullName != workspace;
            parent = parent.Parent
        )
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new PacketIntakeException(
                    "The local renderer returned an unexpected filesystem link.",
                    503
                );
        return pdf;
    }

    private static void CheckSourceSize(long bytes)
    {
        if (bytes > MaximumSourceBytes)
            throw new PacketIntakeException(
                "A reviewable file exceeds the 64 MiB source limit.",
                413
            );
    }

    private static int ValidateSource(string path, string extension)
    {
        try
        {
            return Pdfs.Validate(path, extension);
        }
        catch (Exception error)
            when (error
                    is InvalidDataException
                        or PdfReaderException
                        or ArgumentException
                        or InvalidOperationException
                        or FormatException
                        or OverflowException
                        or EndOfStreamException
                        or NotSupportedException
            )
        {
            throw new PacketIntakeException(
                extension == ".pdf"
                    ? "The PDF is damaged or not a valid PDF."
                    : "The image is damaged, invalid, or exceeds the supported dimensions."
            );
        }
    }

    private sealed class IntakeBudget
    {
        internal bool Exhausted { get; private set; }
        internal long RemainingExpansion { get; private set; } = MaximumExpandedBytes;
        internal int RemainingPages { get; private set; } = MaximumPages;
        internal int RemainingEntries { get; private set; } = MaximumArchiveEntries;

        internal void ChargeExpansion(long bytes)
        {
            if (bytes < 0 || bytes > RemainingExpansion)
                throw Limit(
                    $"The packet exceeds the {MaximumExpandedBytes / (1024 * 1024)} MiB expanded-byte limit."
                );
            RemainingExpansion -= bytes;
        }

        internal void ChargePages(int pages)
        {
            if (pages > RemainingPages)
                throw Limit($"The packet exceeds the {MaximumPages}-page limit.");
            RemainingPages -= pages;
        }

        internal void ChargeEntries(int entries)
        {
            if (entries > RemainingEntries)
                throw Limit($"The packet exceeds the {MaximumArchiveEntries}-entry ZIP limit.");
            RemainingEntries -= entries;
        }

        private PacketIntakeException Limit(string message)
        {
            Exhausted = true;
            return new(message, 413);
        }
    }
}
