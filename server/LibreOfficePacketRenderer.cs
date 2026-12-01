using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace paprika;

public sealed class LibreOfficePacketRenderer(IConfiguration configuration) : IPacketOfficeRenderer
{
    private const string ConfigurationPrefix = "PacketIntake:LibreOffice:";
    private const int MaximumDiagnosticCharacters = 16 * 1024;
    private const int WorkspaceOverheadBytes = 16 * 1024 * 1024;

    // Keep at most two workbook copies besides the validated source in scratch at a time.
    private const int WorksheetBatchSize = 2;
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProcessCheckInterval = TimeSpan.FromMilliseconds(100);
    private static readonly SemaphoreSlim RendererSlot = new(1, 1);
    private static readonly Regex PinnedVersion = new(
        @"\A[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking
    );
    private const string PdfOptions = """
        "SelectPdfVersion":{"type":"long","value":"0"},"ExportFormFields":{"type":"boolean","value":"false"},"ExportBookmarks":{"type":"boolean","value":"false"},"ExportNotes":{"type":"boolean","value":"false"},"IsSkipEmptyPages":{"type":"boolean","value":"false"},"SinglePageSheets":{"type":"boolean","value":"false"}
        """;
    private const string ProfileSettings = """
        <?xml version="1.0" encoding="UTF-8"?>
        <oor:items xmlns:oor="http://openoffice.org/2001/registry">
          <item oor:path="/org.openoffice.Office.Common/Security/Scripting">
            <prop oor:name="MacroSecurityLevel" oor:op="fuse"><value>3</value></prop>
            <prop oor:name="DisableMacrosExecution" oor:op="fuse"><value>true</value></prop>
          </item>
          <item oor:path="/org.openoffice.Office.Calc/Content/Update">
            <prop oor:name="Link" oor:op="fuse"><value>1</value></prop>
          </item>
          <item oor:path="/org.openoffice.Office.Calc/Print/Page">
            <prop oor:name="EmptyPages" oor:op="fuse"><value>true</value></prop>
          </item>
          <item oor:path="/org.openoffice.Office.Writer/Content/Update">
            <prop oor:name="Link" oor:op="fuse"><value>0</value></prop>
          </item>
          <item oor:path="/org.openoffice.Office.Jobs/Jobs/org.openoffice.Office.Jobs:Job['UpdateCheck']/Arguments">
            <prop oor:name="AutoCheckEnabled" oor:op="fuse"><value>false</value></prop>
          </item>
          <item oor:path="/org.openoffice.Setup/L10N">
            <prop oor:name="ooLocale" oor:op="fuse"><value>en-US</value></prop>
            <prop oor:name="ooSetupSystemLocale" oor:op="fuse"><value>en-US</value></prop>
          </item>
        </oor:items>
        """;

    public async Task<IReadOnlyList<OfficeRenderOutput>> RenderAsync(
        OfficeRenderInput input,
        CancellationToken cancellationToken
    )
    {
        var extension = input.Extension.ToLowerInvariant();
        if (extension is not (".docx" or ".xlsx"))
            throw new PacketIntakeException("Only DOCX and XLSX Office packages are supported.");
        if (input.MaximumExpandedBytes < 1 || input.MaximumPages < 1)
            throw Limit("The Office input exceeds the remaining packet allowance.");

        await RendererSlot.WaitAsync(cancellationToken);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Deadline);
            return await RenderWithinDeadlineAsync(
                input with
                {
                    Extension = extension,
                },
                deadline.Token
            );
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unavailable(
                "The local Office renderer did not finish within the conversion time limit."
            );
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw Unavailable(
                "The local Office renderer or its temporary workspace is unavailable."
            );
        }
        finally
        {
            RendererSlot.Release();
        }
    }

    private async Task<IReadOnlyList<OfficeRenderOutput>> RenderWithinDeadlineAsync(
        OfficeRenderInput input,
        CancellationToken cancellationToken
    )
    {
        var scratch = Path.GetFullPath(input.ScratchDirectory);
        // LibreOffice uses nested Win32 profile paths. Attachment scratch can be arbitrarily deep.
        var workspace = Directory.CreateTempSubdirectory("pa-");
        try
        {
            long remainingBytes = input.MaximumExpandedBytes;
            void Charge(long count)
            {
                input.ChargeExpansion?.Invoke(count);
                if (count > remainingBytes)
                    throw Limit(
                        "Office package parts and renditions exceed the remaining byte allowance."
                    );
                remainingBytes -= count;
            }

            var stagedPath = Path.Combine(workspace.FullName, "validated" + input.Extension);
            var package = await OfficePackage.PrepareAsync(
                input with
                {
                    ChargeExpansion = Charge,
                },
                stagedPath,
                cancellationToken
            );
            var sheets = package.Worksheets.Where(sheet => !sheet.Hidden).ToArray();
            if (sheets.Length > input.MaximumPages)
                throw Limit(
                    "The workbook has more visible worksheets than the remaining page allowance."
                );

            var (executable, version) = GetConfiguration();
            var workspaceLimit =
                input.MaximumExpandedBytes > (long.MaxValue - WorkspaceOverheadBytes) / 3
                    ? long.MaxValue
                    : input.MaximumExpandedBytes * 3 + WorkspaceOverheadBytes;
            await CheckVersionAsync(
                executable,
                version,
                workspace.FullName,
                workspaceLimit,
                cancellationToken
            );

            var renderer = $"LibreOffice {version}; paprika-office-pdf-v1";
            var results = new List<OfficeRenderOutput>();
            int remainingPages = input.MaximumPages;

            async Task RenderBatchAsync(IReadOnlyList<OfficePackage.Worksheet?> batch)
            {
                if (remainingPages < batch.Count || remainingBytes < 1)
                    throw Limit("Office renditions exceed the remaining page or byte allowance.");
                var firstSheet = batch[0];
                await WithProfileAsync(
                    Path.Combine(
                        workspace.FullName,
                        firstSheet is null ? "d" : $"s{firstSheet.Ordinal:D2}"
                    ),
                    async profile =>
                    {
                        var views = new List<RenderView>(batch.Count);
                        foreach (var sheet in batch)
                        {
                            var inputPath = package.Path;
                            if (sheet is not null)
                            {
                                inputPath = Path.Combine(
                                    profile.Root,
                                    $"worksheet-{sheet.Ordinal:D2}.xlsx"
                                );
                                await package.WriteWorksheetViewAsync(
                                    inputPath,
                                    sheet,
                                    cancellationToken
                                );
                            }
                            views.Add(
                                new RenderView(
                                    sheet,
                                    inputPath,
                                    Path.Combine(
                                        profile.Output,
                                        Path.GetFileNameWithoutExtension(inputPath) + ".pdf"
                                    )
                                )
                            );
                        }

                        var filter = firstSheet is null ? "writer_pdf_Export" : "calc_pdf_Export";
                        // Keep one extra page to distinguish a complete rendition from a limit hit.
                        var options =
                            "{"
                            + PdfOptions
                            + ","
                            + $$"""
                                "PageRange":{"type":"string","value":"1-{{(long)remainingPages
                                    + 1}}"}
                                """
                            + "}";
                        var status = await RunProcessAsync(
                            executable,
                            profile,
                            [
                                "--convert-to",
                                $"pdf:{filter}:{options}",
                                "--outdir",
                                profile.Output,
                                .. views.Select(view => view.InputPath),
                            ],
                            workspaceLimit,
                            cancellationToken,
                            () =>
                            {
                                foreach (var view in views)
                                    view.ObserveOutput(Charge);
                            }
                        );
                        foreach (var view in views)
                        {
                            var sheet = view.Worksheet;
                            var label = sheet is null
                                ? "The DOCX document"
                                : $"Worksheet '{sheet.Name}'";
                            if (!File.Exists(view.PdfPath))
                            {
                                if (
                                    status.StandardError.Contains(
                                        "source file could not be loaded",
                                        StringComparison.OrdinalIgnoreCase
                                    )
                                    || sheet is not null
                                        && status.StandardError.Contains(
                                            "no pages",
                                            StringComparison.OrdinalIgnoreCase
                                        )
                                )
                                    throw new PacketIntakeException(
                                        $"{label} could not be rendered to printable pages."
                                    );
                                throw Unavailable(
                                    "The local LibreOffice converter did not create a PDF."
                                );
                            }
                            var count = ValidatePages(
                                view.PdfPath,
                                label,
                                sheet is not null,
                                remainingPages,
                                cancellationToken
                            );
                            var destination = Path.Combine(
                                workspace.FullName,
                                sheet is null
                                    ? "office-document.pdf"
                                    : $"office-sheet-{sheet.Ordinal:D3}.pdf"
                            );
                            await MoveOutputAsync(view.PdfPath, destination, cancellationToken);
                            remainingPages -= count;
                            results.Add(
                                new OfficeRenderOutput(
                                    destination,
                                    sheet?.Ordinal,
                                    sheet?.Name,
                                    renderer
                                )
                            );
                        }
                        if (status.ExitCode != 0)
                            throw Unavailable(
                                "The local LibreOffice converter stopped before finishing."
                            );
                        return true;
                    },
                    cancellationToken
                );
            }

            if (input.Extension == ".docx")
                await RenderBatchAsync([null]);
            else
                foreach (var batch in sheets.Chunk(WorksheetBatchSize))
                    await RenderBatchAsync(batch);

            var published = new List<OfficeRenderOutput>(results.Count);
            try
            {
                foreach (var result in results)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var destination = Path.Combine(scratch, Path.GetFileName(result.PdfPath));
                    await MoveOutputAsync(result.PdfPath, destination, cancellationToken);
                    published.Add(result with { PdfPath = destination });
                }
                return published;
            }
            catch
            {
                foreach (var result in published)
                    File.Delete(result.PdfPath);
                throw;
            }
        }
        finally
        {
            TryDelete(workspace.FullName);
        }
    }

    private static async Task CheckVersionAsync(
        string executable,
        string version,
        string workspace,
        long workspaceLimit,
        CancellationToken cancellationToken
    )
    {
        if (OperatingSystem.IsWindows())
        {
            // The console launcher starts soffice.bin. Check both on every request without
            // spending a headless process and fresh profile on a Windows version probe.
            var engine = Path.Combine(Path.GetDirectoryName(executable)!, "soffice.bin");
            foreach (var file in new[] { executable, engine })
            {
                var metadata = FileVersionInfo.GetVersionInfo(file);
                if (metadata.ProductName != "LibreOffice" || metadata.ProductVersion != version)
                    throw Unavailable(
                        "The local LibreOffice executable does not report the configured version."
                    );
            }
            return;
        }

        var result = await WithProfileAsync(
            Path.Combine(workspace, "v"),
            profile =>
                RunProcessAsync(
                    executable,
                    profile,
                    ["--version"],
                    workspaceLimit,
                    cancellationToken
                ),
            cancellationToken
        );
        var prefix = $"LibreOffice {version}";
        if (
            result.ExitCode != 0
            || !result
                .StandardOutput.Split('\n')
                .Any(line =>
                    line.Trim().Equals(prefix, StringComparison.Ordinal)
                    || line.TrimStart().StartsWith(prefix + " ", StringComparison.Ordinal)
                )
        )
            throw Unavailable(
                "The local LibreOffice executable does not report the configured version."
            );
    }

    private (string Executable, string Version) GetConfiguration()
    {
        var path = configuration[ConfigurationPrefix + "ExecutablePath"];
        var version = configuration[ConfigurationPrefix + "Version"];
        var executableName = OperatingSystem.IsWindows() ? "soffice.com" : "soffice";
        if (
            string.IsNullOrWhiteSpace(path)
            || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal)
            || !Path.GetFileName(path).Equals(executableName, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path)
            || version is null
            || !PinnedVersion.IsMatch(version)
        )
            throw Unavailable(
                "Office conversion requires a configured local LibreOffice executable and exact version."
            );
        return (path, version);
    }

    private static async Task<T> WithProfileAsync<T>(
        string root,
        Func<Profile, Task<T>> action,
        CancellationToken cancellationToken
    )
    {
        var user = Path.Combine(root, "u", "user");
        var profile = new Profile(
            root,
            Path.Combine(root, "u"),
            Path.Combine(root, "p"),
            Path.Combine(root, "t")
        );
        Directory.CreateDirectory(user);
        Directory.CreateDirectory(profile.Output);
        Directory.CreateDirectory(profile.Temp);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(user, "registrymodifications.xcu"),
                ProfileSettings,
                cancellationToken
            );
            return await action(profile);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string executable,
        Profile profile,
        IReadOnlyList<string> arguments,
        long workspaceLimit,
        CancellationToken cancellationToken,
        Action? observeOutput = null
    )
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = profile.Root,
        };
        ConfigureEnvironment(start, profile, executable);
        start.ArgumentList.Add(
            "-env:UserInstallation=" + new Uri(profile.UserDirectory).AbsoluteUri
        );
        foreach (var option in new[] { "--headless", "--nologo", "--nodefault", "--norestore" })
            start.ArgumentList.Add(option);
        foreach (var option in arguments)
            start.ArgumentList.Add(option);

        cancellationToken.ThrowIfCancellationRequested();
        CheckWorkspace(Path.GetDirectoryName(profile.Root)!, workspaceLimit);
        using var process = Process.Start(start)
            ?? throw Unavailable("The local LibreOffice process could not be started.");
        using var stopOutput = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            process.StandardInput.Close();
            var exited = process.WaitForExitAsync(cancellationToken);
            var stdout = ReadDiagnosticsAsync(process.StandardOutput, stopOutput.Token);
            var stderr = ReadDiagnosticsAsync(process.StandardError, stopOutput.Token);
            var completed = Task.WhenAll(exited, stdout, stderr);
            while (!completed.IsCompleted)
            {
                if (stdout.IsFaulted)
                    await stdout;
                if (stderr.IsFaulted)
                    await stderr;
                var interval = Task.Delay(ProcessCheckInterval, cancellationToken);
                await Task.WhenAny(completed, interval);
                observeOutput?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                CheckWorkspace(Path.GetDirectoryName(profile.Root)!, workspaceLimit);
            }
            await completed;
            CheckWorkspace(Path.GetDirectoryName(profile.Root)!, workspaceLimit);
            return new ProcessResult(process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            stopOutput.Cancel();
            try
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    try
                    {
                        await process
                            .WaitForExitAsync()
                            .WaitAsync(TimeSpan.FromSeconds(5))
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        throw Unavailable("The local LibreOffice converter could not be stopped.");
                    }
                }
            }
            finally
            {
                observeOutput?.Invoke();
            }
        }
    }

    private static void ConfigureEnvironment(
        ProcessStartInfo start,
        Profile profile,
        string executable
    )
    {
        // Do not expose application/provider configuration or the user's Office profile to this process.
        start.Environment.Clear();
        var executableDirectory = Path.GetDirectoryName(executable)!;
        if (OperatingSystem.IsWindows())
        {
            foreach (var name in new[] { "SystemRoot", "SystemDrive", "WINDIR", "COMSPEC" })
                if (Environment.GetEnvironmentVariable(name) is { } value)
                    start.Environment[name] = value;
            start.Environment["PATH"] =
                executableDirectory + Path.PathSeparator + Environment.SystemDirectory;
            start.Environment["USERPROFILE"] = profile.Root;
            start.Environment["APPDATA"] = profile.UserDirectory;
            start.Environment["LOCALAPPDATA"] = profile.UserDirectory;
        }
        else
        {
            start.Environment["PATH"] = executableDirectory + ":/usr/bin:/bin";
            start.Environment["LANG"] = "C.UTF-8";
            start.Environment["LC_ALL"] = "C.UTF-8";
            start.Environment["SAL_USE_VCLPLUGIN"] = "svp";
        }
        start.Environment["HOME"] = profile.Root;
        start.Environment["TMPDIR"] = profile.Temp;
        start.Environment["TMP"] = profile.Temp;
        start.Environment["TEMP"] = profile.Temp;
    }

    private static async Task<string> ReadDiagnosticsAsync(
        StreamReader reader,
        CancellationToken cancellationToken
    )
    {
        var text = new StringBuilder();
        var buffer = new char[2048];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0)
                return text.ToString();
            if (count > MaximumDiagnosticCharacters - text.Length)
                throw Unavailable(
                    "The local LibreOffice converter exceeded its diagnostic output limit."
                );
            text.Append(buffer, 0, count);
        }
    }

    private static void CheckWorkspace(string root, long maximumBytes)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var remaining = maximumBytes;
        var entries = 0;
        while (pending.TryPop(out var directory))
        {
            try
            {
                foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    if (++entries > 4096)
                        throw Limit("The Office renderer exceeded its temporary file count limit.");
                    var attributes = item.Attributes;
                    if (attributes == (FileAttributes)(-1))
                        continue;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw Unavailable(
                            "The local Office renderer created an unsafe temporary path."
                        );
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(item.FullName);
                        continue;
                    }
                    try
                    {
                        var size = ((FileInfo)item).Length;
                        if (size > remaining)
                            throw Limit("The Office renderer exceeded its temporary byte limit.");
                        remaining -= size;
                    }
                    catch (FileNotFoundException) { }
                }
            }
            catch (Exception ex)
                when (directory != root
                    && (
                        ex is DirectoryNotFoundException
                        || OperatingSystem.IsWindows()
                            && ex is UnauthorizedAccessException
                            && !Directory.Exists(directory)
                    )
                )
            {
                // Windows can report access denied for a directory that is pending deletion.
            }
        }
    }

    private static async Task MoveOutputAsync(
        string source,
        string destination,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(source, destination);
                return;
            }
            catch (IOException ex)
                when (OperatingSystem.IsWindows()
                    && attempt < 4
                    && ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
                )
            {
                // A local scanner or the converter can hold a short-lived Windows file lock.
                await Task.Delay(50 * (attempt + 1), cancellationToken);
            }
        }
    }

    private static int ValidatePages(
        string path,
        string label,
        bool requireWorksheetContent,
        int remainingPages,
        CancellationToken cancellationToken
    )
    {
        try
        {
            using var pdf = PdfDocument.Open(path);
            if (pdf.NumberOfPages < 1)
                throw new PacketIntakeException($"{label} has no printable pages.");
            if (pdf.NumberOfPages > remainingPages)
                throw Limit("Office renditions exceed the remaining page allowance.");
            if (
                requireWorksheetContent
                && !pdf.GetPages()
                    .Any(page =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return page.Letters.Any(letter => !string.IsNullOrWhiteSpace(letter.Value));
                    })
            )
                throw new PacketIntakeException($"{label} has no printable cell content.");
            return pdf.NumberOfPages;
        }
        catch (Exception ex) when (ex is not (PacketIntakeException or OperationCanceledException))
        {
            throw Unavailable("The local LibreOffice converter produced an unreadable PDF.");
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static PacketIntakeException Limit(string message) => new(message, 413);

    private static PacketIntakeException Unavailable(string message) => new(message, 503);

    private sealed record Profile(string Root, string UserDirectory, string Output, string Temp);

    private sealed record RenderView(
        OfficePackage.Worksheet? Worksheet,
        string InputPath,
        string PdfPath
    )
    {
        private long observed;

        internal void ObserveOutput(Action<long> charge)
        {
            var file = new FileInfo(PdfPath);
            try
            {
                var attributes = file.Attributes;
                if (attributes == (FileAttributes)(-1))
                    return;
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw Unavailable(
                        "The local LibreOffice converter did not create a regular PDF."
                    );
                var length = file.Length;
                if (length <= observed)
                    return;
                var growth = length - observed;
                observed = length;
                charge(growth);
            }
            catch (FileNotFoundException) { }
        }
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
