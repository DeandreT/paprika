using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace paprika;

// Rebuild the validated container before handing it to another ZIP/XML parser.
internal sealed class OfficePackage
{
    private const string TypesPath = "[Content_Types].xml";
    private const string RootRelationships = "_rels/.rels";
    private const string RelationshipType =
        "application/vnd.openxmlformats-package.relationships+xml";
    private const string OpenXml = "application/vnd.openxmlformats-officedocument.";
    private const string WordType = OpenXml + "wordprocessingml.";
    private const string ExcelType = OpenXml + "spreadsheetml.";
    private const string WordMain = WordType + "document.main+xml";
    private const string ExcelMain = ExcelType + "sheet.main+xml";
    private const string WorksheetType = ExcelType + "worksheet+xml";
    private const int MaximumParts = 512;
    private const int MaximumXmlPartBytes = 8 * 1024 * 1024;
    private const int MaximumImagePartBytes = 24 * 1024 * 1024;
    private const int MaximumImagePixels = 80_000_000;
    private const int MaximumWorksheets = 64;
    private static readonly XNamespace Types =
        "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Relationships =
        "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace OfficeRelationships =
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Spreadsheet =
        "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Word =
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Compatibility =
        "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private static readonly Dictionary<string, string> CommonRelationships = new(
        StringComparer.Ordinal
    )
    {
        ["metadata/core-properties"] = "application/vnd.openxmlformats-package.core-properties+xml",
        ["extended-properties"] = OpenXml + "extended-properties+xml",
        ["custom-properties"] = OpenXml + "custom-properties+xml",
        ["theme"] = OpenXml + "theme+xml",
    };
    private static readonly Dictionary<string, string> WordRelationships = new(
        StringComparer.Ordinal
    )
    {
        ["officeDocument"] = WordMain,
        ["styles"] = WordType + "styles+xml",
        ["settings"] = WordType + "settings+xml",
        ["webSettings"] = WordType + "webSettings+xml",
        ["fontTable"] = WordType + "fontTable+xml",
        ["numbering"] = WordType + "numbering+xml",
        ["header"] = WordType + "header+xml",
        ["footer"] = WordType + "footer+xml",
        ["footnotes"] = WordType + "footnotes+xml",
        ["endnotes"] = WordType + "endnotes+xml",
        ["image"] = "image/png",
    };
    private static readonly Dictionary<string, string> ExcelRelationships = new(
        StringComparer.Ordinal
    )
    {
        ["officeDocument"] = ExcelMain,
        ["worksheet"] = WorksheetType,
        ["styles"] = ExcelType + "styles+xml",
        ["sharedStrings"] = ExcelType + "sharedStrings+xml",
        ["calcChain"] = ExcelType + "calcChain+xml",
    };

    private static readonly HashSet<string> FormulaFunctions = new(
        [
            "ABS",
            "AND",
            "AVERAGE",
            "CEILING",
            "CONCATENATE",
            "COUNT",
            "COUNTA",
            "COUNTBLANK",
            "COUNTIF",
            "COUNTIFS",
            "DATE",
            "DAY",
            "EXACT",
            "FALSE",
            "FIND",
            "FLOOR",
            "HLOOKUP",
            "IF",
            "IFERROR",
            "INDEX",
            "INT",
            "LEFT",
            "LEN",
            "LOWER",
            "MATCH",
            "MAX",
            "MID",
            "MIN",
            "MOD",
            "MONTH",
            "NOT",
            "OR",
            "PRODUCT",
            "REPLACE",
            "RIGHT",
            "ROUND",
            "ROUNDDOWN",
            "ROUNDUP",
            "SEARCH",
            "SQRT",
            "SUBSTITUTE",
            "SUBTOTAL",
            "SUM",
            "SUMIF",
            "SUMIFS",
            "SUMPRODUCT",
            "TEXT",
            "TRIM",
            "TRUE",
            "UPPER",
            "VALUE",
            "VLOOKUP",
            "YEAR",
        ],
        StringComparer.OrdinalIgnoreCase
    );
    private static readonly Regex FormulaTokens = new(
        """\G(?:"(?:[^"]|"")*"|'(?:[^']|'')*'|[A-Za-z_][A-Za-z_0-9.]*|[0-9]+|[\s$!#.,;:+\-*/^%&=<>(){}?])""",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100)
    );
    private static readonly Regex PartName = new(
        @"^[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking
    );

    private OfficePackage(string path, string? workbookPath, IReadOnlyList<Worksheet> worksheets)
    {
        Path = path;
        WorkbookPath = workbookPath;
        Worksheets = worksheets;
    }

    internal string Path { get; }
    private string? WorkbookPath { get; }
    internal IReadOnlyList<Worksheet> Worksheets { get; }

    internal sealed record Worksheet(int Ordinal, string Name, string Path, bool Hidden);

    internal static async Task<OfficePackage> PrepareAsync(
        OfficeRenderInput input,
        string stagedPath,
        CancellationToken cancellationToken
    )
    {
        var xlsx = input.Extension == ".xlsx";
        var expectedMain = xlsx ? ExcelMain : WordMain;
        var appRelationships = xlsx ? ExcelRelationships : WordRelationships;
        try
        {
            using var original = File.OpenRead(input.Path);
            InspectEnvelope(original);
            using var archive = new ZipArchive(original, ZipArchiveMode.Read);
            var entries = Inventory(archive, input.MaximumExpandedBytes);
            var expansion = new Expansion(input.MaximumExpandedBytes, input.ChargeExpansion);
            var manifest = ParseXml(
                await ReadAsync(RequiredEntry(entries, TypesPath), expansion, cancellationToken),
                cancellationToken
            );
            var types = ReadTypes(manifest, entries.Keys, appRelationships.Values);
            using var normalized = ZipFile.Open(stagedPath, ZipArchiveMode.Create);
            await WriteXmlAsync(normalized, TypesPath, manifest, cancellationToken);
            var relations = new Dictionary<string, Dictionary<string, string>>(
                StringComparer.Ordinal
            );
            foreach (var part in types.Where(part => part.Value == RelationshipType))
            {
                var xml = ParseXml(
                    await ReadAsync(entries[part.Key], expansion, cancellationToken),
                    cancellationToken
                );
                var source = RelationshipSource(part.Key);
                if (source.Length != 0 && !types.ContainsKey(source))
                    throw Invalid("A relationship part has no source.");
                relations.Add(source, ReadRelationships(xml, source, types, appRelationships));
                await WriteXmlAsync(normalized, part.Key, xml, cancellationToken);
            }

            if (!relations.TryGetValue("", out var rootLinks))
                throw Invalid("The Office package has no root relationships.");
            var mainParts = rootLinks
                .Values.Where(target => types[target] == expectedMain)
                .ToArray();
            if (mainParts.Length != 1 || types.Count(part => part.Value == expectedMain) != 1)
                throw Invalid("The Office package does not match its file extension.");

            var main = mainParts[0];
            var mainXml = ParseXml(
                await ReadAsync(entries[main], expansion, cancellationToken),
                cancellationToken
            );
            var worksheets = xlsx
                ? ReadWorkbook(mainXml, relations.GetValueOrDefault(main), types)
                : [];
            var sheetNames = worksheets
                .Select(sheet => sheet.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var visibleSheets = worksheets
                .Where(sheet => !sheet.Hidden)
                .ToDictionary(sheet => sheet.Path);
            ValidateMarkup(mainXml, xlsx, sheetNames, cancellationToken);
            await WriteXmlAsync(normalized, main, mainXml, cancellationToken);

            if (xlsx && types.Count(part => part.Value == WorksheetType) != worksheets.Count)
                throw Invalid("The workbook contains an unlisted or repeated worksheet part.");

            foreach (
                var part in types.Where(part => part.Key != main && part.Value != RelationshipType)
            )
            {
                var bytes = await ReadAsync(entries[part.Key], expansion, cancellationToken);
                if (part.Value is "image/png" or "image/jpeg")
                {
                    ValidateImage(bytes, part.Value);
                    await WriteBytesAsync(normalized, part.Key, bytes, cancellationToken);
                    continue;
                }

                var xml = ParseXml(bytes, cancellationToken);
                if (part.Value == WorksheetType && xml.Root?.Name != Spreadsheet + "worksheet")
                    throw Invalid("A worksheet part does not contain a worksheet.");
                ValidateMarkup(xml, xlsx, sheetNames, cancellationToken);
                if (visibleSheets.TryGetValue(part.Key, out var sheet) && !HasCells(xml))
                    throw Invalid($"Worksheet '{sheet.Name}' has no printable cell content.");
                await WriteXmlAsync(normalized, part.Key, xml, cancellationToken);
            }

            if (!xlsx && mainXml.Root?.Name != Word + "document")
                throw Invalid("The main DOCX part does not contain a document.");
            return new OfficePackage(stagedPath, xlsx ? main : null, worksheets);
        }
        catch (Exception ex)
            when (ex
                    is InvalidDataException
                        or XmlException
                        or RegexMatchTimeoutException
                        or NotSupportedException
            )
        {
            throw Invalid("The Office package is malformed or uses unsupported XML.");
        }
    }

    private static bool HasCells(XDocument worksheet) =>
        worksheet
            .Descendants(Spreadsheet + "c")
            .Any(cell =>
                cell.Element(Spreadsheet + "f") is not null
                || !string.IsNullOrWhiteSpace((string?)cell.Element(Spreadsheet + "v"))
                || cell.Descendants(Spreadsheet + "t")
                    .Any(text => !string.IsNullOrWhiteSpace(text.Value))
            );

    private static void InspectEnvelope(FileStream stream)
    {
        const uint localSignature = 0x04034b50;
        const uint endSignature = 0x06054b50;
        const int endSize = 22;
        Span<byte> signature = stackalloc byte[sizeof(uint)];
        if (
            stream.Length < endSize
            || stream.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false)
                != signature.Length
            || BinaryPrimitives.ReadUInt32LittleEndian(signature) != localSignature
        )
            throw Invalid("The Office input is not an OOXML ZIP package.");
        var tail = new byte[(int)Math.Min(stream.Length, endSize + ushort.MaxValue)];
        stream.Position = stream.Length - tail.Length;
        stream.ReadExactly(tail);
        for (var offset = tail.Length - endSize; offset >= 0; offset--)
        {
            var end = tail.AsSpan(offset);
            if (
                BinaryPrimitives.ReadUInt32LittleEndian(end) != endSignature
                || BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length - endSize
            )
                continue;
            var count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
            if (
                BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0
                || BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != count
            )
                throw Invalid("Split Office ZIP packages are unsupported.");
            if (count > MaximumParts)
                throw Limit("The Office package has too many parts.");
            stream.Position = 0;
            return;
        }
        throw Invalid("The Office ZIP package has no valid end record.");
    }

    internal async Task WriteWorksheetViewAsync(
        string outputPath,
        Worksheet target,
        CancellationToken cancellationToken
    )
    {
        using var source = ZipFile.OpenRead(Path);
        using var destination = ZipFile.Open(outputPath, ZipArchiveMode.Create);
        foreach (var entry in source.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only the workbook's visibility changes. A hidden dependency tab is still loaded
            // and participates in formulas, unlike a workbook copied one sheet at a time.
            if (entry.FullName == WorkbookPath)
            {
                using var original = entry.Open();
                var workbook = XDocument.Load(original);
                var tabs = workbook
                    .Root!.Element(Spreadsheet + "sheets")!
                    .Elements(Spreadsheet + "sheet");
                var ordinal = 0;
                foreach (var tab in tabs)
                    tab.SetAttributeValue(
                        "state",
                        ++ordinal == target.Ordinal ? "visible" : "hidden"
                    );
                // Calc can print a hidden tab if it still declares an explicit print area.
                // Keep other tabs' data and formulas, but remove their print definitions.
                var definitions = workbook.Root.Element(Spreadsheet + "definedNames");
                if (definitions is not null)
                {
                    definitions
                        .Elements(Spreadsheet + "definedName")
                        .Where(definition =>
                            (int?)definition.Attribute("localSheetId") != target.Ordinal - 1
                        )
                        .Remove();
                    if (!definitions.HasElements)
                        definitions.Remove();
                }
                var views = workbook.Root.Element(Spreadsheet + "bookViews");
                if (views is null)
                {
                    views = new XElement(
                        Spreadsheet + "bookViews",
                        new XElement(Spreadsheet + "workbookView")
                    );
                    workbook.Root.Element(Spreadsheet + "sheets")!.AddBeforeSelf(views);
                }

                foreach (var view in views.Elements(Spreadsheet + "workbookView"))
                {
                    view.SetAttributeValue("activeTab", target.Ordinal - 1);
                    view.SetAttributeValue("firstSheet", target.Ordinal - 1);
                }

                await WriteXmlAsync(destination, entry.FullName, workbook, cancellationToken);
                continue;
            }

            using var input = entry.Open();
            using var output = destination.CreateEntry(entry.FullName).Open();
            await input.CopyToAsync(output, cancellationToken);
        }
    }

    private static Dictionary<string, ZipArchiveEntry> Inventory(ZipArchive archive, long maxBytes)
    {
        if (archive.Entries.Count > MaximumParts)
            throw Limit("The Office package has too many parts.");
        var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long remaining = maxBytes;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            var directory = name.EndsWith('/');
            var path = directory ? name[..^1] : name;
            if (
                (path != TypesPath && !PartName.IsMatch(path))
                || path.Split('/').Any(segment => segment is "." or ".." || segment.EndsWith('.'))
                || (directory && entry.Length != 0)
                || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000
            )
                throw Invalid("The Office package contains an unsafe part path.");
            if (entry.Length > remaining)
                throw Limit("The Office package exceeds the expanded byte limit.");
            remaining -= entry.Length;
            if (!directory && !parts.TryAdd(path, entry))
                throw Invalid("The Office package contains duplicate part paths.");
        }

        return new Dictionary<string, ZipArchiveEntry>(parts, StringComparer.Ordinal);
    }

    private static Dictionary<string, string> ReadTypes(
        XDocument xml,
        IEnumerable<string> parts,
        IEnumerable<string> appTypes
    )
    {
        if (xml.Root?.Name != Types + "Types")
            throw Invalid("The Office package has no valid content-type manifest.");
        var supported = CommonRelationships
            .Values.Concat(appTypes)
            .ToHashSet(StringComparer.Ordinal);
        supported.Add(RelationshipType);
        if (supported.Contains("image/png"))
            supported.Add("image/jpeg");
        var partNames = parts.ToHashSet(StringComparer.Ordinal);
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in xml.Root.Elements())
        {
            var type = (string?)kind.Attribute("ContentType");
            if (type is null || (!supported.Contains(type) && type != "application/xml"))
                throw Invalid("The Office package declares an unsupported or active content type.");
            if (kind.Name == Types + "Override")
            {
                var name = (string?)kind.Attribute("PartName");
                if (
                    name is null
                    || !name.StartsWith('/')
                    || !partNames.Contains(name[1..])
                    || !overrides.TryAdd(name[1..], type)
                )
                    throw Invalid("The Office package has an invalid content-type override.");
            }
            else if (kind.Name == Types + "Default")
            {
                var extension = (string?)kind.Attribute("Extension");
                if (string.IsNullOrEmpty(extension) || !defaults.TryAdd(extension, type))
                    throw Invalid("The Office package has an invalid content-type default.");
            }
            else
                throw Invalid("The Office package has an unknown content-type declaration.");
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in partNames.Where(name => name != TypesPath))
        {
            var extension = System.IO.Path.GetExtension(part).TrimStart('.');
            var type = overrides.GetValueOrDefault(part) ?? defaults.GetValueOrDefault(extension);
            if (part == RootRelationships)
                type = overrides.GetValueOrDefault(part) ?? defaults.GetValueOrDefault("rels");
            if (type is null || !supported.Contains(type))
                throw Invalid("The Office package contains an unrecognized part.");
            if (
                part.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)
                != (type == RelationshipType)
            )
                throw Invalid("The Office package contains a misdeclared relationships part.");
            result.Add(part, type);
        }

        return result;
    }

    private static Dictionary<string, string> ReadRelationships(
        XDocument xml,
        string source,
        IReadOnlyDictionary<string, string> types,
        IReadOnlyDictionary<string, string> appRelationships
    )
    {
        if (xml.Root?.Name != Relationships + "Relationships")
            throw Invalid("An Office relationship part is malformed.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        const string officePrefix =
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        const string packagePrefix =
            "http://schemas.openxmlformats.org/package/2006/relationships/";
        foreach (var relationship in xml.Root.Elements())
        {
            var mode = (string?)relationship.Attribute("TargetMode");
            if (mode is not (null or "Internal"))
                throw Invalid("External Office relationships are unsupported.");
            var id = (string?)relationship.Attribute("Id");
            var kind = (string?)relationship.Attribute("Type") ?? "";
            var target = (string?)relationship.Attribute("Target") ?? "";
            string? expected = null;
            if (kind.StartsWith(officePrefix, StringComparison.Ordinal))
                expected = appRelationships.GetValueOrDefault(kind[officePrefix.Length..])
                    ?? CommonRelationships.GetValueOrDefault(kind[officePrefix.Length..]);
            if (kind == packagePrefix + "metadata/core-properties")
                expected = CommonRelationships["metadata/core-properties"];
            if (
                relationship.Name != Relationships + "Relationship"
                || string.IsNullOrEmpty(id)
                || expected is null
                || relationship.HasElements
            )
                throw Invalid("The Office package uses an unsupported relationship.");
            var resolved = ResolveTarget(source, target);
            var actual = types.GetValueOrDefault(resolved);
            if (
                (actual != expected && (expected != "image/png" || actual != "image/jpeg"))
                || !result.TryAdd(id, resolved)
            )
                throw Invalid("An Office relationship does not match its target part.");
        }

        return result;
    }

    private static string RelationshipSource(string path)
    {
        if (path == RootRelationships)
            return "";
        const string inner = "/_rels/";
        var index = path.LastIndexOf(inner, StringComparison.Ordinal);
        if (index >= 0)
            return path[..index] + "/" + path[(index + inner.Length)..^5];
        if (path.StartsWith("_rels/", StringComparison.Ordinal))
            return path[6..^5];
        throw Invalid("A relationship part is outside its expected folder.");
    }

    private static string ResolveTarget(string source, string target)
    {
        var rootRelative = target.StartsWith('/');
        var path = rootRelative ? target[1..] : target;
        if (!PartName.IsMatch(path))
            throw Invalid("The Office package contains an external or unsafe relationship target.");
        var separator = source.LastIndexOf('/');
        var segments =
            !rootRelative && separator >= 0 ? source[..separator].Split('/').ToList() : [];
        foreach (var component in path.Split('/'))
        {
            if (component == "..")
            {
                if (segments.Count == 0)
                    throw Invalid("A relationship target escapes the Office package.");
                segments.RemoveAt(segments.Count - 1);
            }
            else if (component != ".")
                segments.Add(component);
        }

        return string.Join('/', segments);
    }

    private static IReadOnlyList<Worksheet> ReadWorkbook(
        XDocument xml,
        IReadOnlyDictionary<string, string>? relationships,
        IReadOnlyDictionary<string, string> types
    )
    {
        var sheets = xml.Root?.Element(Spreadsheet + "sheets")?.Elements().ToArray();
        if (
            xml.Root?.Name != Spreadsheet + "workbook"
            || sheets is null
            || sheets.Length == 0
            || relationships is null
            || xml.Descendants(Spreadsheet + "sheets").Count() != 1
            || xml.Descendants(Spreadsheet + "sheet").Count() != sheets.Length
            || xml.Descendants(Spreadsheet + "definedNames").Count() > 1
        )
            throw Invalid("The XLSX workbook does not contain a valid worksheet list.");
        if (sheets.Length > MaximumWorksheets)
            throw Limit("The workbook has too many worksheets.");
        var result = new List<Worksheet>(sheets.Length);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sheetIds = new HashSet<uint>();
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sheet in sheets)
        {
            var name = (string?)sheet.Attribute("name");
            var state = (string?)sheet.Attribute("state");
            var relation = (string?)sheet.Attribute(OfficeRelationships + "id");
            if (
                sheet.Name != Spreadsheet + "sheet"
                || string.IsNullOrWhiteSpace(name)
                || name.Length > 31
                || name.Any(ch => char.IsControl(ch) || "[]:*?/\\".Contains(ch))
                || name.StartsWith('\'')
                || name.EndsWith('\'')
                || !names.Add(name)
                || !uint.TryParse((string?)sheet.Attribute("sheetId"), out var sheetId)
                || sheetId == 0
                || !sheetIds.Add(sheetId)
                || state is not (null or "visible" or "hidden" or "veryHidden")
                || relation is null
                || !relationships.TryGetValue(relation, out var path)
                || types[path] != WorksheetType
                || !targets.Add(path)
            )
                throw Invalid(
                    "The workbook has invalid, duplicate, or unsupported worksheet metadata."
                );
            result.Add(
                new Worksheet(result.Count + 1, name, path, state is "hidden" or "veryHidden")
            );
        }

        if (result.All(sheet => sheet.Hidden))
            throw Invalid("The workbook has no visible worksheets.");
        return result;
    }

    private static void ValidateMarkup(
        XDocument xml,
        bool xlsx,
        IReadOnlySet<string> sheetNames,
        CancellationToken cancellationToken
    )
    {
        foreach (var element in xml.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = element.Name;
            if (
                name.Namespace == Compatibility && name.LocalName == "AlternateContent"
                || name.NamespaceName == "urn:schemas-microsoft-com:vml"
                || element.Attribute(XNamespace.Xml + "base") is not null
            )
                throw Invalid(
                    "The Office package uses unsupported alternate, legacy, or external markup."
                );
            if (
                name.Namespace == Word
                && name.LocalName
                    is "instrText"
                        or "delInstrText"
                        or "fldSimple"
                        or "fldChar"
                        or "altChunk"
                        or "object"
                        or "pict"
                        or "control"
                        or "subDoc"
                        or "mailMerge"
                        or "attachedTemplate"
                        or "ins"
                        or "del"
                        or "moveFrom"
                        or "moveTo"
            )
                throw Invalid(
                    "DOCX fields, embedded objects, and linked documents are unsupported."
                );
            if (!xlsx || name.Namespace != Spreadsheet)
                continue;
            if (
                name.LocalName
                is "externalReferences"
                    or "externalReference"
                    or "extLst"
                    or "oleObjects"
                    or "controls"
                    or "webPublishItems"
                    or "webPublishObjects"
                    or "customWorkbookViews"
                    or "customSheetViews"
                    or "drawing"
                    or "legacyDrawing"
                    or "legacyDrawingHF"
                    or "hyperlinks"
            )
                throw Invalid(
                    "The workbook uses unsupported external, embedded, or alternate content."
                );
            if (name.LocalName == "definedName")
            {
                if (
                    (string?)element.Attribute("name")
                        is not ("_xlnm.Print_Area" or "_xlnm.Print_Titles")
                    || element.Parent?.Name != Spreadsheet + "definedNames"
                    || element.Parent.Parent != xml.Root
                    || element
                        .Attributes()
                        .Any(attribute =>
                            attribute.Name.LocalName is not ("name" or "localSheetId")
                        )
                )
                    throw Invalid(
                        "Only worksheet-local print area and print title definitions are supported."
                    );
                ValidatePrintDefinition(xml, element);
            }
            else if (name.LocalName is "f" or "formula" or "formula1" or "formula2")
            {
                if (element.HasElements)
                    throw Invalid("A workbook formula has unsupported markup.");
                ValidateFormula(element.Value, sheetNames);
            }
        }
    }

    private static void ValidatePrintDefinition(XDocument xml, XElement element)
    {
        var tabs = xml
            .Root?.Element(Spreadsheet + "sheets")
            ?.Elements(Spreadsheet + "sheet")
            .ToArray();
        if (
            tabs is null
            || !int.TryParse((string?)element.Attribute("localSheetId"), out var index)
            || index < 0
            || index >= tabs.Length
        )
            throw Invalid("A workbook print definition is not scoped to a worksheet.");
        var sheet = (string)tabs[index].Attribute("name")!;
        var names = new HashSet<string>([sheet], StringComparer.OrdinalIgnoreCase);
        ValidateFormula(element.Value, names);
        var escaped = Regex.Escape(sheet.Replace("'", "''"));
        const string cell = @"\$[A-Z]{1,3}\$[1-9]\d{0,6}";
        const string columns = @"\$[A-Z]{1,3}:\$[A-Z]{1,3}";
        const string rows = @"\$[1-9]\d{0,6}:\$[1-9]\d{0,6}";
        var ranges =
            $@"(?:'{escaped}'|{Regex.Escape(sheet)})!(?:{cell}(?::{cell})?|{columns}|{rows})";
        if (
            !Regex.IsMatch(
                element.Value,
                $@"\A{ranges}(?:,{ranges})*\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100)
            )
        )
            throw Invalid(
                "A workbook print definition does not refer to ranges on its own worksheet."
            );
    }

    private static void ValidateFormula(string text, IReadOnlySet<string> sheetNames)
    {
        if (text.Length > 8192)
            throw Limit("The workbook contains a formula over the supported length.");
        for (var position = 0; position < text.Length; )
        {
            var match = FormulaTokens.Match(text, position);
            if (!match.Success)
                throw Invalid("The workbook uses an external or unsupported formula.");
            var token = match.Value;
            position += token.Length;
            if (token.StartsWith('"'))
                continue;
            var next = position;
            while (next < text.Length && char.IsWhiteSpace(text[next]))
                next++;
            if (token.StartsWith('\''))
            {
                if (
                    next == text.Length
                    || text[next] != '!'
                    || !sheetNames.Contains(token[1..^1].Replace("''", "'"))
                )
                    throw Invalid(
                        "The workbook formula refers to an unknown or external worksheet."
                    );
            }
            else if (char.IsAsciiLetter(token[0]) || token[0] == '_')
            {
                if (next < text.Length && text[next] == '(' && !FormulaFunctions.Contains(token))
                    throw Invalid(
                        "The workbook uses a function outside the supported local formula set."
                    );
                if (next < text.Length && text[next] == '!' && !sheetNames.Contains(token))
                    throw Invalid(
                        "The workbook formula refers to an unknown or external worksheet."
                    );
            }
        }
    }

    private static ZipArchiveEntry RequiredEntry(
        IReadOnlyDictionary<string, ZipArchiveEntry> entries,
        string path
    ) =>
        entries.TryGetValue(path, out var entry)
            ? entry
            : throw Invalid("The Office package is incomplete.");

    private static async Task<byte[]> ReadAsync(
        ZipArchiveEntry entry,
        Expansion expansion,
        CancellationToken cancellationToken
    )
    {
        var image =
            entry.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);
        if (entry.Length > (image ? MaximumImagePartBytes : MaximumXmlPartBytes))
            throw Limit("An Office package part exceeds the supported size.");
        var length = (int)entry.Length;
        var bytes = new byte[length];
        using var stream = entry.Open();
        var position = 0;
        while (position < length)
        {
            var read = await stream.ReadAsync(
                bytes.AsMemory(position, Math.Min(length - position, 64 * 1024)),
                cancellationToken
            );
            if (read == 0)
                throw Invalid("An Office package part ended before its declared length.");
            expansion.Charge(read);
            position += read;
        }

        var extra = new byte[1];
        if (await stream.ReadAsync(extra, cancellationToken) != 0)
        {
            expansion.Charge(1);
            throw Invalid("An Office package part exceeded its declared length.");
        }
        return bytes;
    }

    private static XDocument ParseXml(byte[] bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(bytes);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumXmlPartBytes,
        };
        using (var check = XmlReader.Create(stream, settings))
        {
            var nodes = 0;
            while (check.Read())
            {
                if (++nodes % 512 == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                if (nodes > 350_000 || check.Depth > 128)
                    throw Limit("An Office XML part exceeds the supported structure limit.");
                if (check.NodeType == XmlNodeType.ProcessingInstruction)
                    throw Invalid(
                        "The Office package contains unsupported XML processing instructions."
                    );
            }
        }
        stream.Position = 0;
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private static void ValidateImage(byte[] bytes, string type)
    {
        if (type == "image/png")
        {
            if (
                bytes.Length < 24
                || !bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
                || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)
            )
                throw Invalid("An Office image does not match its declared PNG format.");
            CheckImageDimensions(
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)),
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20))
            );
            return;
        }

        if (bytes.AsSpan().StartsWith(new byte[] { 255, 216 }))
            for (var offset = 2; offset + 4 <= bytes.Length; )
            {
                if (bytes[offset++] != 255)
                    break;
                var marker = bytes[offset++];
                if (marker == 255)
                {
                    offset--;
                    continue;
                }
                var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
                if (length < 2 || length > bytes.Length - offset || marker is 0xda or 0xd9)
                    break;
                if (marker is 0xc0 or 0xc1 or 0xc2 && length >= 8)
                {
                    CheckImageDimensions(
                        BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 5)),
                        BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 3))
                    );
                    return;
                }
                offset += length;
            }
        throw Invalid("An Office image does not match a supported JPEG format.");
    }

    private static void CheckImageDimensions(uint width, uint height)
    {
        if (width == 0 || height == 0 || (ulong)width * height > MaximumImagePixels)
            throw Limit("An Office image exceeds the supported dimensions.");
    }

    private static async Task WriteXmlAsync(
        ZipArchive destination,
        string name,
        XDocument xml,
        CancellationToken cancellationToken
    )
    {
        using var stream = destination.CreateEntry(name).Open();
        await xml.SaveAsync(stream, SaveOptions.DisableFormatting, cancellationToken);
    }

    private static async Task WriteBytesAsync(
        ZipArchive destination,
        string name,
        byte[] bytes,
        CancellationToken cancellationToken
    )
    {
        using var stream = destination.CreateEntry(name).Open();
        await stream.WriteAsync(bytes, cancellationToken);
    }

    private static PacketIntakeException Invalid(string message) => new(message);

    private static PacketIntakeException Limit(string message) => new(message, 413);

    private sealed class Expansion(long limit, Action<long>? charge)
    {
        private long used;

        internal void Charge(int count)
        {
            if (count > limit - used)
                throw Limit("The Office package exceeds the expanded byte limit.");
            used += count;
            charge?.Invoke(count);
        }
    }
}
