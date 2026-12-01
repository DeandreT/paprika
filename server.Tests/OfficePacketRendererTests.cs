using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace paprika.Tests;

public sealed class OfficePacketRendererTests
{
    public sealed class LocalLibreOfficeFactAttribute : FactAttribute
    {
        public LocalLibreOfficeFactAttribute()
        {
            if (
                Environment.GetEnvironmentVariable("PAPRIKA_TEST_LIBREOFFICE_PATH") is null
                && Environment.GetEnvironmentVariable("PAPRIKA_TEST_LIBREOFFICE_VERSION") is null
            )
                Skip =
                    "Set the local LibreOffice executable and version to run the real converter tests.";
        }
    }

    [LocalLibreOfficeFact]
    public async Task HttpOfficeIntakeKeepsOriginalsAndExportsReviewedPagesWithLineage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var cancellationToken = timeout.Token;
        using var docx = new Fixture(".docx");
        using var xlsx = new Fixture(".xlsx");
        docx.WriteDocx();
        xlsx.WriteXlsx();
        var wordBytes = await File.ReadAllBytesAsync(docx.Input.Path, cancellationToken);
        var workbook = await File.ReadAllBytesAsync(xlsx.Input.Path, cancellationToken);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var path in new[] { "north/manifest.xlsx", "south/manifest.xlsx" })
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(workbook);
            }
        var zipBytes = buffer.ToArray();

        var data = Directory.CreateTempSubdirectory("paprika-office-http-");
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(
                builder =>
                    builder.ConfigureAppConfiguration(
                        (_, config) =>
                            config
                                .AddInMemoryCollection(OfficeSettings())
                                .AddInMemoryCollection(
                                    new Dictionary<string, string?>
                                    {
                                        ["paprika:DataDirectory"] = data.FullName,
                                        ["paprika:Storage:Provider"] = "filesystem",
                                        ["paprika:Mode"] = "simulation",
                                        ["paprika:Operations:Mode"] = "local",
                                    }
                                )
                    )
            );
            using var client = factory.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(4);
            client.DefaultRequestHeaders.Add("X-paprika", "1");
            using var form = new MultipartFormDataContent
            {
                { new ByteArrayContent(wordBytes), "files", "forms.docx" },
                { new ByteArrayContent(zipBytes), "files", "manifests.zip" },
            };
            using var upload = await client.PostAsync("/api/packets", form, cancellationToken);
            Assert.True(
                upload.IsSuccessStatusCode,
                await upload.Content.ReadAsStringAsync(cancellationToken)
            );
            var packet = (
                await upload.Content.ReadFromJsonAsync<PacketResponse>(cancellationToken)
            )!;
            var packetUrl = $"/api/packets/{packet.Id}";
            while (packet.Status is "queued" or "processing")
            {
                await Task.Delay(50, cancellationToken);
                packet = (
                    await client.GetFromJsonAsync<PacketResponse>(packetUrl, cancellationToken)
                )!;
            }
            Assert.True(packet.Status == "review", packet.Error);
            Assert.Equal(
                ["forms.docx", "manifests.zip"],
                packet.Attachments.Select(attachment => attachment.Name)
            );
            Assert.Equal([1, 2], packet.Attachments.Select(attachment => attachment.Occurrence));
            Assert.Equal(
                wordBytes,
                await client.GetByteArrayAsync(packet.Attachments[0].DownloadUrl, cancellationToken)
            );
            Assert.Equal(
                zipBytes,
                await client.GetByteArrayAsync(packet.Attachments[1].DownloadUrl, cancellationToken)
            );
            Assert.Equal(
                [Hash(wordBytes), Hash(zipBytes)],
                packet.Attachments.Select(attachment => attachment.Sha256)
            );
            Assert.Equal(5, packet.ReviewSources.Length);
            Assert.Equal(5, packet.ReviewSources.Select(source => source.Id).Distinct().Count());
            Assert.All(packet.ReviewSources, source => Assert.Equal(".pdf", source.Extension));

            var origins = packet
                .Pages.Select(page => Assert.IsType<PageOrigin>(page.Origin))
                .ToArray();
            Assert.Equal(8, origins.Length);
            Assert.Equal(
                new int?[] { 1, 2, 1, 2, 1, 1, 2, 1 },
                origins.Select(origin => origin.RenderedPageNumber)
            );
            Assert.Equal(
                new int?[] { null, null, 1, 1, 3, 1, 1, 3 },
                origins.Select(origin => origin.Source.WorksheetOrdinal)
            );
            Assert.Equal(
                new string?[]
                {
                    null,
                    null,
                    "Zebra Report",
                    "Zebra Report",
                    "Apple Report",
                    "Zebra Report",
                    "Zebra Report",
                    "Apple Report",
                },
                origins.Select(origin => origin.Source.WorksheetName)
            );
            Assert.Equal(
                new string?[]
                {
                    null,
                    null,
                    "north/manifest.xlsx",
                    "north/manifest.xlsx",
                    "north/manifest.xlsx",
                    "south/manifest.xlsx",
                    "south/manifest.xlsx",
                    "south/manifest.xlsx",
                },
                origins.Select(origin => origin.Source.ArchiveMember?.Path)
            );
            Assert.Equal(
                new int?[] { null, null, 1, 1, 1, 2, 2, 2 },
                origins.Select(origin => origin.Source.ArchiveMember?.Occurrence)
            );
            Assert.All(origins.Take(2), origin =>
                Assert.Equal(packet.Attachments[0].Id, origin.Source.AttachmentId)
            );
            Assert.All(origins.Skip(2), origin =>
            {
                Assert.Equal(packet.Attachments[1].Id, origin.Source.AttachmentId);
                Assert.Equal(Hash(workbook), origin.Source.ArchiveMember!.Sha256);
            });
            Assert.All(origins, origin => Assert.Null(origin.OriginalPageNumber));

            var document = new Document
            {
                Id = "office-reviewed",
                Type = "bol",
                PageIds = packet.Pages.Select(page => page.Id).ToList(),
            };
            using var approve = await client.PutAsJsonAsync(
                $"{packetUrl}/review",
                new ReviewRequest(packet.Revision, [document], true),
                cancellationToken
            );
            Assert.True(
                approve.IsSuccessStatusCode,
                await approve.Content.ReadAsStringAsync(cancellationToken)
            );
            Assert.Equal(
                "approved",
                (await approve.Content.ReadFromJsonAsync<PacketResponse>(cancellationToken))!.Status
            );
            using var exported = new ZipArchive(
                new MemoryStream(
                    await client.GetByteArrayAsync($"{packetUrl}/export", cancellationToken)
                )
            );
            using var manifestStream = exported.GetEntry("manifest.json")!.Open();
            using var manifest = await JsonDocument.ParseAsync(
                manifestStream,
                cancellationToken: cancellationToken
            );
            var mapping = Assert.Single(
                manifest.RootElement.GetProperty("documents").EnumerateArray()
            );
            Assert.Equal("001-bol.pdf", mapping.GetProperty("file").GetString());
            Assert.Equal(
                origins,
                mapping
                    .GetProperty("pages")
                    .EnumerateArray()
                    .Select(page =>
                        page.GetProperty("origin").Deserialize<PageOrigin>(Contract.Json)
                    )
                    .ToArray()
            );
            Assert.Equal(
                packet.Attachments.Select(attachment => attachment.Sha256),
                manifest
                    .RootElement.GetProperty("attachments")
                    .EnumerateArray()
                    .Select(attachment => attachment.GetProperty("sha256").GetString())
            );
            using var pdfStream = exported.GetEntry("001-bol.pdf")!.Open();
            using var pdfBytes = new MemoryStream();
            await pdfStream.CopyToAsync(pdfBytes, cancellationToken);
            using var pdf = PdfDocument.Open(pdfBytes.ToArray());
            Assert.Equal(8, pdf.NumberOfPages);
            var markers = new[]
            {
                "Inbound physical first page",
                "Outbound physical second page",
                "Inbound first printed page",
                "Inbound second printed page",
                "Outbound only printed page",
                "Inbound first printed page",
                "Inbound second printed page",
                "Outbound only printed page",
            };
            for (var page = 1; page <= markers.Length; page++)
                Assert.Contains(markers[page - 1], ReadPage(pdf, page));
            Assert.DoesNotContain(
                "Hidden reference marker",
                string.Join(" ", Enumerable.Range(1, 8).Select(page => ReadPage(pdf, page)))
            );
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            data.Delete(recursive: true);
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [LocalLibreOfficeFact]
    public async Task DocxRendersPhysicalPagesInDocumentOrder()
    {
        using var fixture = new Fixture(".docx");
        fixture.WriteDocx();
        var original = await File.ReadAllBytesAsync(fixture.Input.Path);
        var results = await LocalRenderer().RenderAsync(fixture.Input, CancellationToken.None);
        var output = Assert.Single(results);
        Assert.Null(output.WorksheetOrdinal);
        Assert.Null(output.WorksheetName);
        Assert.StartsWith("LibreOffice ", output.Renderer);
        Assert.Equal(fixture.Input.ScratchDirectory, Path.GetDirectoryName(output.PdfPath));
        using var pdf = PdfDocument.Open(output.PdfPath);
        Assert.Equal(2, pdf.NumberOfPages);
        Assert.Contains("Inbound physical first page", ReadPage(pdf, 1));
        Assert.DoesNotContain("Outbound physical second page", ReadPage(pdf, 1));
        Assert.Contains("Outbound physical second page", ReadPage(pdf, 2));
        Assert.Equal(original, await File.ReadAllBytesAsync(fixture.Input.Path));
    }

    [LocalLibreOfficeFact]
    public async Task WorkbookRendersNonAlphabeticalTabsWithTheirPagesPrintAreasAndCrossSheetValues()
    {
        using var fixture = new Fixture(".xlsx");
        fixture.WriteXlsx();
        var original = await File.ReadAllBytesAsync(fixture.Input.Path);
        long expanded = 0;
        var results = await LocalRenderer()
            .RenderAsync(
                fixture.Input with
                {
                    ChargeExpansion = count => expanded += count,
                },
                CancellationToken.None
            );
        Assert.Equal(new int?[] { 1, 3 }, results.Select(result => result.WorksheetOrdinal));
        Assert.Equal(
            new[] { "Zebra Report", "Apple Report" },
            results.Select(result => result.WorksheetName)
        );
        Assert.All(results, result =>
        {
            Assert.Equal(fixture.Input.ScratchDirectory, Path.GetDirectoryName(result.PdfPath));
            Assert.StartsWith("LibreOffice ", result.Renderer);
        });

        using var inbound = PdfDocument.Open(results[0].PdfPath);
        using var outbound = PdfDocument.Open(results[1].PdfPath);
        Assert.Equal(2, inbound.NumberOfPages);
        Assert.Equal(1, outbound.NumberOfPages);
        Assert.Contains("Inbound first printed page", ReadPage(inbound, 1));
        Assert.Contains("Inbound second printed page", ReadPage(inbound, 2));
        Assert.Contains("Outbound only printed page", ReadPage(outbound, 1));
        Assert.Matches(@"\b41\b", ReadPage(inbound, 1));
        Assert.Matches(@"\b55\b", ReadPage(outbound, 1));
        Assert.True(inbound.GetPage(1).Height > inbound.GetPage(1).Width);
        Assert.True(outbound.GetPage(1).Width > outbound.GetPage(1).Height);
        var inboundText = ReadPage(inbound, 1) + ReadPage(inbound, 2);
        Assert.DoesNotContain("Outside Print Area", inboundText);
        Assert.DoesNotContain("Hidden reference marker", inboundText + ReadPage(outbound, 1));
        Assert.DoesNotContain("Outbound only printed page", inboundText);
        Assert.DoesNotContain("Inbound first printed page", ReadPage(outbound, 1));
        Assert.Equal(original, await File.ReadAllBytesAsync(fixture.Input.Path));
        using var archive = ZipFile.OpenRead(fixture.Input.Path);
        Assert.Equal(
            archive.Entries.Sum(entry => entry.Length)
                + results.Sum(result => new FileInfo(result.PdfPath).Length),
            expanded
        );
    }

    [LocalLibreOfficeFact]
    public async Task SheetWithDataOutsideItsPrintAreaFailsWithoutPublishingPartialOutputs()
    {
        using var fixture = new Fixture(".xlsx");
        fixture.WriteXlsx(outputless: true);
        using var archive = ZipFile.OpenRead(fixture.Input.Path);
        var sourceBytes = archive.Entries.Sum(entry => entry.Length);
        long charged = 0;
        var error = await Assert.ThrowsAsync<PacketIntakeException>(() =>
            LocalRenderer()
                .RenderAsync(
                    fixture.Input with
                    {
                        ChargeExpansion = count => charged += count,
                    },
                    CancellationToken.None
                )
        );
        Assert.Equal(400, error.StatusCode);
        Assert.Contains("Apple Report", error.Message);
        Assert.True(
            charged > sourceBytes + 1024,
            "The first sheet output must be charged before the later sheet failure."
        );
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Input.ScratchDirectory));
    }

    [LocalLibreOfficeFact]
    public async Task WorksheetOutputAndSourcePartsConsumeTheSameByteAllowance()
    {
        using var fixture = new Fixture(".xlsx");
        fixture.WriteXlsx();
        using var archive = ZipFile.OpenRead(fixture.Input.Path);
        var limit = archive.Entries.Sum(entry => entry.Length) + 1024;
        long charged = 0;
        var error = await Assert.ThrowsAsync<PacketIntakeException>(() =>
            LocalRenderer()
                .RenderAsync(
                    fixture.Input with
                    {
                        MaximumExpandedBytes = limit,
                        ChargeExpansion = count => charged += count,
                    },
                    CancellationToken.None
                )
        );
        Assert.Equal(413, error.StatusCode);
        Assert.True(charged > limit);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Input.ScratchDirectory));
    }

    [LocalLibreOfficeFact]
    public async Task ActualPdfPageCountCanExceedRemainingAllowance()
    {
        using var fixture = new Fixture(".docx");
        fixture.WriteDocx();
        var error = await Assert.ThrowsAsync<PacketIntakeException>(() =>
            LocalRenderer()
                .RenderAsync(fixture.Input with { MaximumPages = 1 }, CancellationToken.None)
        );
        Assert.Equal(413, error.StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Input.ScratchDirectory));
    }

    [Fact]
    public async Task ValidPackageWithNoConfiguredRendererIsRetryableAndDoesNotChangeOriginal()
    {
        using var fixture = new Fixture(".docx");
        fixture.WriteDocx();
        var expected = await File.ReadAllBytesAsync(fixture.Input.Path);
        var error = await Assert.ThrowsAsync<PacketIntakeException>(() =>
            NoRenderer().RenderAsync(fixture.Input, CancellationToken.None)
        );
        Assert.Equal(503, error.StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Input.ScratchDirectory));
        Assert.Equal(expected, await File.ReadAllBytesAsync(fixture.Input.Path));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("empty")]
    [InlineData("external-formula")]
    public async Task UnsupportedWorkbookMetadataOrActiveContentFailsWithoutStartingRenderer(
        string invalid
    )
    {
        using var fixture = new Fixture(".xlsx");
        fixture.WriteXlsx(
            secondName: invalid == "duplicate" ? "zebra report" : "Apple Report",
            empty: invalid == "empty",
            formula: invalid == "external-formula"
                ? """WEBSERVICE("https://example.invalid/never-fetch")"""
                : "'Reference Rates'!A1*2+3"
        );
        var error = await Assert.ThrowsAsync<PacketIntakeException>(() =>
            NoRenderer().RenderAsync(fixture.Input, CancellationToken.None)
        );
        Assert.Equal(400, error.StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Input.ScratchDirectory));
    }

    [Theory]
    [InlineData("wrong-extension")]
    [InlineData("not-an-archive")]
    [InlineData("external-relationship")]
    [InlineData("word-field")]
    public async Task InvalidOrUnsupportedWordInputFailsBeforeConverterAvailability(string invalid)
    {
        using var fixture = new Fixture(".docx");
        if (invalid == "not-an-archive")
            await File.WriteAllTextAsync(fixture.Input.Path, "This is not an Office package.");
        else
            fixture.WriteDocx(
                external: invalid == "external-relationship",
                field: invalid == "word-field"
            );

        var input =
            invalid == "wrong-extension"
                ? fixture.Input with
                {
                    Extension = ".xlsx",
                }
                : fixture.Input;
        var error = await Assert.ThrowsAsync<PacketIntakeException>(() =>
            NoRenderer().RenderAsync(input, CancellationToken.None)
        );
        Assert.Equal(400, error.StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Input.ScratchDirectory));
    }

    [Fact]
    public async Task ExpansionBudgetAndCancellationAreEnforcedBeforeLaunchingRenderer()
    {
        using var fixture = new Fixture(".xlsx");
        fixture.WriteXlsx();
        var error = await Assert.ThrowsAsync<PacketIntakeException>(() =>
            NoRenderer()
                .RenderAsync(
                    fixture.Input with
                    {
                        MaximumExpandedBytes = 10,
                    },
                    CancellationToken.None
                )
        );
        Assert.Equal(413, error.StatusCode);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NoRenderer().RenderAsync(fixture.Input, cancelled.Token)
        );
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Input.ScratchDirectory));
    }

    private static string ReadPage(PdfDocument document, int page) =>
        Regex
            .Replace(ContentOrderTextExtractor.GetText(document.GetPage(page)), @"\s+", " ")
            .Trim();

    private static LibreOfficePacketRenderer NoRenderer() =>
        new(new ConfigurationBuilder().Build());

    private static LibreOfficePacketRenderer LocalRenderer() =>
        new(new ConfigurationBuilder().AddInMemoryCollection(OfficeSettings()).Build());

    private static Dictionary<string, string?> OfficeSettings() =>
        new()
        {
            ["PacketIntake:LibreOffice:ExecutablePath"] = Environment.GetEnvironmentVariable(
                "PAPRIKA_TEST_LIBREOFFICE_PATH"
            ),
            ["PacketIntake:LibreOffice:Version"] = Environment.GetEnvironmentVariable(
                "PAPRIKA_TEST_LIBREOFFICE_VERSION"
            ),
        };

    private sealed class Fixture : IDisposable
    {
        private const string Relationships =
            "http://schemas.openxmlformats.org/package/2006/relationships";
        private const string OfficeRelationships =
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string ContentTypes =
            "http://schemas.openxmlformats.org/package/2006/content-types";
        private const string Excel = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory(
            "paprika-office-test-"
        );

        internal Fixture(string extension)
        {
            Input = new OfficeRenderInput(
                Path.Combine(root.FullName, "fixture" + extension),
                extension,
                root.CreateSubdirectory("scratch").FullName,
                4 * 1024 * 1024,
                12
            );
        }

        internal OfficeRenderInput Input { get; }

        internal void WriteDocx(bool external = false, bool field = false)
        {
            const string document = "word/document.xml";
            var instruction = field ? """<w:fldSimple w:instr="PAGE" />""" : "";
            var entries = new Dictionary<string, string>
            {
                ["[Content_Types].xml"] = Manifest(
                    $"""
                    <Override PartName="/{document}" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                    """
                ),
                ["_rels/.rels"] = RootRelationships(document),
                [document] = $"""
                    <w:document xmlns:w="{Word}">
                      <w:body>
                        <w:p><w:r><w:t>Inbound physical first page</w:t></w:r></w:p>
                        <w:p><w:r><w:br w:type="page"/></w:r><w:r><w:t>Outbound physical second page</w:t></w:r>{instruction}</w:p>
                        <w:sectPr><w:pgSz w:w="12240" w:h="15840"/><w:pgMar w:top="720" w:right="720" w:bottom="720" w:left="720" w:header="360" w:footer="360" w:gutter="0"/></w:sectPr>
                      </w:body>
                    </w:document>
                    """,
            };
            if (external)
                entries["word/_rels/document.xml.rels"] = $"""
                    <Relationships xmlns="{Relationships}">
                      <Relationship Id="liveLink" Type="{OfficeRelationships}/hyperlink" TargetMode="External" Target="https://example.invalid/never-fetch"/>
                    </Relationships>
                    """;
            Write(entries);
        }

        internal void WriteXlsx(
            string secondName = "Apple Report",
            bool empty = false,
            bool outputless = false,
            string formula = "'Reference Rates'!A1*2+3"
        )
        {
            const string workbook = "xl/workbook.xml";
            const string type = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
            var range = outputless ? "$A$3:$B$4" : "$A$1:$B$2";
            Write(
                new Dictionary<string, string>
                {
                    ["[Content_Types].xml"] = Manifest(
                        $"""
                        <Override PartName="/{workbook}" ContentType="{type}sheet.main+xml"/>
                        <Override PartName="/xl/worksheets/sheet1.xml" ContentType="{type}worksheet+xml"/>
                        <Override PartName="/xl/worksheets/sheet2.xml" ContentType="{type}worksheet+xml"/>
                        <Override PartName="/xl/worksheets/sheet3.xml" ContentType="{type}worksheet+xml"/>
                        """
                    ),
                    ["_rels/.rels"] = RootRelationships(workbook),
                    [workbook] = $"""
                    <workbook xmlns="{Excel}" xmlns:r="{OfficeRelationships}">
                      <bookViews><workbookView activeTab="0"/></bookViews>
                      <sheets>
                        <sheet name="Zebra Report" sheetId="4" r:id="rId1"/>
                        <sheet name="Reference Rates" sheetId="8" state="veryHidden" r:id="rId2"/>
                        <sheet name="{secondName}" sheetId="10" r:id="rId3"/>
                      </sheets>
                      <definedNames>
                        <definedName name="_xlnm.Print_Area" localSheetId="0">'Zebra Report'!$A$1:$C$36</definedName>
                        <definedName name="_xlnm.Print_Area" localSheetId="1">'Reference Rates'!$A$1:$B$1</definedName>
                        <definedName name="_xlnm.Print_Area" localSheetId="2">'{secondName}'!{range}</definedName>
                      </definedNames>
                      <calcPr calcId="191029" fullCalcOnLoad="1"/>
                    </workbook>
                    """,
                    ["xl/_rels/workbook.xml.rels"] = $"""
                    <Relationships xmlns="{Relationships}">
                      <Relationship Id="rId1" Type="{OfficeRelationships}/worksheet" Target="worksheets/sheet1.xml"/>
                      <Relationship Id="rId2" Type="{OfficeRelationships}/worksheet" Target="worksheets/sheet2.xml"/>
                      <Relationship Id="rId3" Type="{OfficeRelationships}/worksheet" Target="worksheets/sheet3.xml"/>
                    </Relationships>
                    """,
                    ["xl/worksheets/sheet1.xml"] = Worksheet(
                        $"""
                        <row r="1"><c r="A1" t="inlineStr"><is><t>Inbound first printed page</t></is></c><c r="D1" t="inlineStr"><is><t>Outside Print Area</t></is></c></row>
                        <row r="2"><c r="A2"><f>{formula}</f><v>0</v></c></row>
                        <row r="36"><c r="A36" t="inlineStr"><is><t>Inbound second printed page</t></is></c></row>
                        """,
                        "portrait",
                        """<rowBreaks count="1" manualBreakCount="1"><brk id="35" min="0" max="16383" man="1"/></rowBreaks>"""
                    ),
                    ["xl/worksheets/sheet2.xml"] = Worksheet(
                        """<row r="1"><c r="A1"><v>19</v></c><c r="B1" t="inlineStr"><is><t>Hidden reference marker</t></is></c></row>""",
                        "portrait"
                    ),
                    ["xl/worksheets/sheet3.xml"] = Worksheet(
                        empty
                            ? ""
                            : """
                            <row r="1"><c r="A1" t="inlineStr"><is><t>Outbound only printed page</t></is></c></row>
                            <row r="2"><c r="A2"><f>'Zebra Report'!A2+14</f><v>0</v></c></row>
                            """,
                        "landscape"
                    ),
                }
            );
        }

        private static string Worksheet(string rows, string orientation, string breaks = "") =>
            $"""
                <worksheet xmlns="{Excel}">
                  <sheetPr><pageSetUpPr fitToPage="0"/></sheetPr>
                  <sheetFormatPr defaultRowHeight="15"/>
                  <cols><col min="1" max="1" width="42" customWidth="1"/></cols>
                  <sheetData>{rows}</sheetData>
                  <pageMargins left="0.25" right="0.25" top="0.25" bottom="0.25" header="0.1" footer="0.1"/>
                  <pageSetup paperSize="1" orientation="{orientation}" scale="100"/>
                  {breaks}
                </worksheet>
                """;

        private static string Manifest(string overrides) =>
            $"""
                <Types xmlns="{ContentTypes}">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  {overrides}
                </Types>
                """;

        private static string RootRelationships(string part) =>
            $"""
                <Relationships xmlns="{Relationships}">
                  <Relationship Id="officeDocument" Type="{OfficeRelationships}/officeDocument" Target="{part}"/>
                </Relationships>
                """;

        private void Write(IReadOnlyDictionary<string, string> entries)
        {
            using var archive = ZipFile.Open(Input.Path, ZipArchiveMode.Create);
            foreach (var (name, xml) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(xml);
            }
        }

        public void Dispose() => root.Delete(recursive: true);
    }
}
