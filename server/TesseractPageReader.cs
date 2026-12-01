using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace paprika;

public sealed record TesseractAvailability(bool Configured, string? Reason);

public sealed record TesseractBinding(
    string Method,
    string Version,
    string Language,
    string ExecutableSha256,
    string LanguageDataSha256
);

internal sealed class TesseractException(string message) : Exception(message);

public sealed class TesseractPageReader(IConfiguration configuration)
{
    public const string Id = "tesseract";
    private const string Prefix = "paprika:Tesseract:";
    private const string Method = "tesseract-raster-v1";
    private const string Language = "eng";
    private const long MaxRuntimeFileBytes = 64 * 1024 * 1024;
    private static readonly Regex VersionPattern = new(
        @"\A[0-9]+(?:\.[0-9]+){1,3}(?:[-+][0-9A-Za-z.-]+)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100)
    );

    private sealed record Runtime(string Executable, string Tessdata, string Version)
    {
        public string EnglishData => Path.Combine(Tessdata, Language + ".traineddata");
    }

    internal Func<Store, Packet, Source, int, SKBitmap> Raster { get; init; } =
        PreprocessingPdfRaster.Load;

    public TesseractAvailability Availability()
    {
        try
        {
            ReadConfiguration();
            return new(true, null);
        }
        catch (TesseractException ex)
        {
            return new(false, ex.Message);
        }
    }

    internal TesseractBinding Binding() => Fingerprint(ReadConfiguration());

    internal async Task<PageSession> OpenAsync(TesseractBinding? expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var runtime = ReadConfiguration();
        if (expected is null || Fingerprint(runtime) != expected)
            throw new TesseractException(
                "The packet's pinned Tesseract runtime or English data changed. Restore the original files and configuration before retrying."
            );

        var session = new PageSession(runtime.Executable, runtime.Tessdata, Raster);
        try
        {
            var version = await session.RunAsync(["--version"], TimeSpan.FromSeconds(5), ct);
            using var lines = new StringReader(version);
            if (
                lines.ReadLine()?.Trim() is not string banner
                || banner != "tesseract " + runtime.Version
                    && banner != "tesseract v" + runtime.Version
            )
                throw new TesseractException(
                    "Tesseract reported a different version. Check paprika:Tesseract:Version and the local executable."
                );
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private Runtime ReadConfiguration()
    {
        string? executable = configuration[Prefix + "ExecutablePath"];
        string? tessdata = configuration[Prefix + "TessdataDirectory"];
        string? version = configuration[Prefix + "Version"];
        string executableName = OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract";
        if (
            !LocalAbsolute(executable)
            || !executableName.Equals(
                Path.GetFileName(executable),
                StringComparison.OrdinalIgnoreCase
            )
            || !File.Exists(executable)
        )
            throw new TesseractException(
                "Tesseract is unavailable. Set paprika:Tesseract:ExecutablePath to a trusted, absolute local Tesseract executable."
            );
        if (!LocalAbsolute(tessdata))
            throw new TesseractException(
                "Tesseract needs local English data. Set paprika:Tesseract:TessdataDirectory to the directory containing eng.traineddata."
            );
        if (version is null || version.Length > 64 || !VersionPattern.IsMatch(version))
            throw new TesseractException(
                "Set paprika:Tesseract:Version to the exact installed Tesseract version, without the leading v."
            );
        var runtime = new Runtime(executable!, tessdata!, version);
        if (!File.Exists(runtime.EnglishData))
            throw new TesseractException(
                "Tesseract English data (eng.traineddata) is missing. Install or restore it in paprika:Tesseract:TessdataDirectory."
            );
        return runtime;
    }

    private static bool LocalAbsolute(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && Path.IsPathFullyQualified(path)
        && (!OperatingSystem.IsWindows() || !path.StartsWith(@"\\", StringComparison.Ordinal));

    private static TesseractBinding Fingerprint(Runtime runtime)
    {
        static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > MaxRuntimeFileBytes)
                throw new IOException();
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        try
        {
            return new(
                Method,
                runtime.Version,
                Language,
                Hash(runtime.Executable),
                Hash(runtime.EnglishData)
            );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TesseractException(
                "The configured Tesseract executable or English data could not be read. Check the local files and permissions."
            );
        }
    }

    internal sealed class PageSession : IDisposable
    {
        private const int MaxTextCharacters = 256 * 1024;
        private const int MaxDiagnosticCharacters = 16 * 1024;
        private readonly string workspace;
        private readonly string executable;
        private readonly string tessdata;
        private readonly Func<Store, Packet, Source, int, SKBitmap> raster;

        internal PageSession(
            string executable,
            string tessdata,
            Func<Store, Packet, Source, int, SKBitmap> raster
        )
        {
            this.executable = executable;
            this.tessdata = tessdata;
            this.raster = raster;
            try
            {
                workspace = Directory.CreateTempSubdirectory("paprika-ocr-").FullName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new TesseractException(
                    "Tesseract could not create local scratch storage. Check the API user's temporary folder."
                );
            }
        }

        internal async Task<string> ReadPageAsync(
            Store store,
            Packet packet,
            Source source,
            int number,
            CancellationToken ct
        )
        {
            ct.ThrowIfCancellationRequested();
            var input = Path.Combine(workspace, "page.png");
            try
            {
                using var bitmap = raster(store, packet, source, number);
                using var opaque = new SKBitmap(
                    bitmap.Width,
                    bitmap.Height,
                    SKColorType.Rgba8888,
                    SKAlphaType.Opaque
                );
                using (var canvas = new SKCanvas(opaque))
                {
                    canvas.Clear(SKColors.White);
                    canvas.DrawBitmap(bitmap, 0, 0);
                }
                using var encoded = opaque.Encode(SKEncodedImageFormat.Png, 100)
                    ?? throw new InvalidDataException();
                ct.ThrowIfCancellationRequested();
                using var file = File.Create(input);
                encoded.SaveTo(file);
            }
            catch (Exception ex)
                when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                throw new TesseractException(
                    $"Tesseract could not prepare source {packet.Sources.IndexOf(source) + 1}, page {number}. Check that the source is readable, within raster limits and that the API's PDFium/Skia native libraries are available."
                );
            }

            var text = await RunAsync(
                [
                    input,
                    "stdout",
                    "--tessdata-dir",
                    tessdata,
                    "-l",
                    Language,
                    "--oem",
                    "1",
                    "--psm",
                    "3",
                    "--dpi",
                    "200",
                ],
                TimeSpan.FromSeconds(30),
                ct
            );
            return text.Trim();
        }

        internal async Task<string> RunAsync(
            string[] arguments,
            TimeSpan timeout,
            CancellationToken ct
        )
        {
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = workspace,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            // Give the trusted local executable only what it needs, never provider credentials.
            start.Environment.Clear();
            if (OperatingSystem.IsWindows())
                start.Environment["SystemRoot"] = Environment.GetFolderPath(
                    Environment.SpecialFolder.Windows
                );
            start.Environment["HOME"] = workspace;
            start.Environment["TEMP"] = workspace;
            start.Environment["TMP"] = workspace;
            start.Environment["TMPDIR"] = workspace;
            start.Environment["OMP_THREAD_LIMIT"] = "1";
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            ct.ThrowIfCancellationRequested();
            using var process = new Process { StartInfo = start };
            try
            {
                if (!process.Start())
                    throw new InvalidOperationException();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                throw new TesseractException(
                    "Tesseract could not start. Check the executable, permissions and its native runtime dependencies."
                );
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            process.StandardInput.Close();
            var stdout = ReadBoundedAsync(
                process.StandardOutput,
                MaxTextCharacters,
                deadline.Token
            );
            var stderr = ReadBoundedAsync(
                process.StandardError,
                MaxDiagnosticCharacters,
                deadline.Token
            );
            var exited = process.WaitForExitAsync(deadline.Token);
            try
            {
                // Propagate a pipe failure before waiting for a child blocked on a full pipe.
                var pending = new List<Task> { stdout, stderr, exited };
                while (pending.Count > 0)
                {
                    var next = await Task.WhenAny(pending);
                    await next;
                    pending.Remove(next);
                }
                if (process.ExitCode != 0)
                    throw new TesseractException(
                        "Tesseract failed to read the page. Check that the pinned executable and eng.traineddata are compatible and readable."
                    );
                return await stdout;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TesseractException(
                    "Tesseract timed out. Retry or submit a smaller or simpler scan."
                );
            }
            catch (IOException)
            {
                throw new TesseractException(
                    "Tesseract output could not be read or exceeded the size limit. Try a smaller or simpler scan."
                );
            }
            finally
            {
                await deadline.CancelAsync();
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    try
                    {
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException)
                    {
                        throw new TesseractException(
                            "Tesseract did not stop. Check the API host's local OCR process before retrying."
                        );
                    }
                }
                // Observe any pipe errors caused by the abandoned command.
                try
                {
                    await Task.WhenAll(exited, stdout, stderr);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            }
        }

        private static async Task<string> ReadBoundedAsync(
            StreamReader reader,
            int max,
            CancellationToken ct
        )
        {
            var buffer = new char[4096];
            var text = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (count > max - text.Length)
                    throw new IOException();
                text.Append(buffer, 0, count);
            }
            return text.ToString();
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(workspace, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
