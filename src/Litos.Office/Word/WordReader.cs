using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Data;
using Litos.Office.Excel;
using WTable = DocumentFormat.OpenXml.Wordprocessing.Table;
using DateFormat = Litos.Office.Data.DateFormat;
using NumberFormat = Litos.Office.Data.NumberFormat;

namespace Litos.Office.Word;

/// <summary>How a column's values read in the document: a number format, a date format, or
/// neither (text).</summary>
public sealed record ColumnFormat(NumberFormat? Number = null, DateFormat? Date = null)
{
    public static ColumnFormat Text { get; } = new();
}

/// <summary>
/// One top-level table of the body. <see cref="Table"/> is header row → columns, then every other
/// non-empty row, the totals row last when <see cref="HasTotalRow"/> (the same convention as an
/// Excel sheet, so <see cref="Learning.ExampleTable.Split"/> applies). <see cref="FirstDataRow"/>
/// and <see cref="TotalRow"/> are positions among the Word table's rows (the heading is row 0).
/// <see cref="Problem"/> says why this table can't be the report's data table; it is still read so
/// its text is known.
/// </summary>
public sealed record ReportTable(
    int Index,
    Data.Table Table,
    IReadOnlyList<ColumnFormat> Formats,
    int FirstDataRow,
    int? TotalRow,
    string? Problem)
{
    public bool HasTotalRow => TotalRow is not null;
}

/// <summary>A paragraph's visible text and where it is: the part, the paragraph's position among
/// that part's paragraphs, and the top-level body table it sits in, if any.</summary>
public sealed record TextSpan(string Part, int Paragraph, string Text, int? Table = null);

public sealed record LoadedReport(
    string FileName,
    IReadOnlyList<ReportTable> Tables,
    IReadOnlyList<TextSpan> Texts,
    IReadOnlyList<Finding> Findings);

/// <summary>
/// Reads a gated .docx into tables and text (Word design §3 WordReader). Read-only from bytes: the
/// document is never changed, nothing is evaluated, and every value is typed through
/// <see cref="TextValues"/>, so a column is a number column only when every cell reads as one
/// number format and would be written back exactly as it appears.
/// </summary>
public static class WordReader
{
    public const string BodyPart = "/word/document.xml";

    public static LoadedReport Read(byte[] bytes, string fileName, OfficeLimits? limits = null, CancellationToken ct = default)
    {
        limits ??= OfficeLimits.Default;
        var gate = WordGate.Check(bytes, fileName, limits);
        if (!gate.Ok)
        {
            var error = gate.Findings.First(f => f.Severity == FindingSeverity.Error);
            throw new OfficeFileException(error.Code, error.Message);
        }

        var name = Path.GetFileName(fileName);
        var findings = new List<Finding>(gate.Findings);
        try
        {
            using var doc = WordprocessingDocument.Open(new MemoryStream(bytes, writable: false), false,
                new OpenSettings { MaxCharactersInPart = PackageChecks.MaxInspectedXmlBytes });
            var main = doc.MainDocumentPart ?? throw new OfficeFileException("not_a_document", $"{name} isn't a valid Word document (it has no document part).");
            var body = main.Document?.Body ?? throw new OfficeFileException("not_a_document", $"{name} has no body text.");

            var tables = body.Descendants<WTable>().Where(t => !t.Ancestors<WTable>().Any()).ToList();
            var reportTables = new List<ReportTable>();
            for (var i = 0; i < tables.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                reportTables.Add(ReadTable(i, tables[i], limits));
            }

            var texts = new List<TextSpan>();
            foreach (var (part, root) in WordText.RootsOf(main))
                AddSpans(texts, part, root, part == BodyPart ? tables : []);

            return new LoadedReport(name, reportTables, texts, findings);
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or System.Xml.XmlException or InvalidOperationException)
        {
            throw new OfficeFileException("not_a_document", $"{name} couldn't be read as a Word document ({ex.Message}).", ex);
        }
    }

    /// <summary>The report's data table: the usable table whose headings name the most source
    /// columns (ignoring case). Null with a person-readable blocker when none matches or two match
    /// equally well; a table that matched but can't be used says why.</summary>
    public static (ReportTable? Table, string? Blocker) ChooseDataTable(LoadedReport report, IEnumerable<string> sourceColumns)
    {
        var source = sourceColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scored = report.Tables
            .Where(t => t.Problem is null)
            .Select(t => (Table: t, Score: t.Table.ColumnNames.Count(source.Contains)))
            .Where(t => t.Score > 0)
            .OrderByDescending(t => t.Score)
            .ToList();

        if (scored.Count == 0)
        {
            var skipped = report.Tables.Where(t => t.Problem is not null).Select(t => $"Table {t.Index + 1} couldn't be read: {t.Problem}");
            var why = report.Tables.Count == 0
                ? $"{report.FileName} has no table. Litos learns Word reports that list the data in a table; reports with no table aren't supported yet."
                : $"No table in {report.FileName} has a column heading that matches a column of the source data ({string.Join(", ", source.Take(8))}).";
            return (null, string.Join(" ", [why, .. skipped]));
        }
        if (scored.Count > 1 && scored[1].Score == scored[0].Score)
            return (null, $"Tables {scored[0].Table.Index + 1} and {scored[1].Table.Index + 1} of {report.FileName} both look like the data table. " +
                          "Delete one of them from the example, or make their headings different, and try again.");
        return (scored[0].Table, null);
    }

    private static void AddSpans(List<TextSpan> texts, string part, OpenXmlElement root, IReadOnlyList<WTable> tables)
    {
        var paragraphs = WordText.ParagraphsOf(root);
        for (var p = 0; p < paragraphs.Count; p++)
        {
            var text = WordText.TextOf(paragraphs[p]);
            if (text.Trim().Length == 0)
                continue;
            var table = paragraphs[p].Ancestors<WTable>().LastOrDefault();
            int? index = table is null ? null : IndexOf(tables, table);
            texts.Add(new TextSpan(part, p, text, index));
        }
    }

    private static int? IndexOf(IReadOnlyList<WTable> tables, WTable table)
    {
        for (var i = 0; i < tables.Count; i++)
            if (ReferenceEquals(tables[i], table))
                return i;
        return null;
    }

    private static ReportTable ReadTable(int index, WTable table, OfficeLimits limits)
    {
        var rows = table.Elements<TableRow>().ToList();
        ReportTable Unusable(string why) => new(index, new Data.Table([], []), [], 1, null, why);

        if (rows.Count == 0)
            return Unusable("it has no rows.");
        if (table.Descendants<TableRow>().Count() != rows.Count)
            return Unusable("it has a table inside a cell, or rows inside content controls.");
        if (rows.Count - 1 > limits.MaxTableRows)
            return Unusable($"it has more than {limits.MaxTableRows:N0} rows.");
        if (table.Descendants<GridSpan>().Any(g => g.Val?.Value > 1) || table.Descendants<VerticalMerge>().Any() || table.Descendants<HorizontalMerge>().Any())
            return Unusable("it has merged cells. Unmerge them so each value has its own cell.");

        var headerCells = rows[0].Elements<TableCell>().ToList();
        var headers = headerCells.Select(HeadingOf).ToList();
        if (headers.Count == 0)
            return Unusable("its first row is empty.");
        if (headers.Any(h => h.Length == 0))
            return Unusable("a column has no heading in the first row.");
        if (headers.Distinct(StringComparer.Ordinal).Count() != headers.Count)
            return Unusable("two columns have the same heading.");

        // Text first; each column is typed once all its cells are known.
        var texts = new List<string[]>();
        var positions = new List<int>();
        for (var r = 1; r < rows.Count; r++)
        {
            var cells = rows[r].Elements<TableCell>().ToList();
            if (cells.Count != headers.Count)
                return Unusable($"row {r + 1} has {cells.Count} cells but the heading row has {headers.Count}.");
            var row = cells.Select(c => Clip(WordText.TextOf(c), limits.MaxCellChars)).ToArray();
            if (row.All(t => t.Length == 0))
                continue;
            positions.Add(r);
            texts.Add(row);
        }

        var hasTotal = texts.Count > 0 && ExcelReader.IsTotalRow(texts[^1].Select(Untyped).ToArray());
        var dataCount = hasTotal ? texts.Count - 1 : texts.Count;
        var formats = new List<ColumnFormat>();
        var typed = texts.Select(_ => new CellValue[headers.Count]).ToList();
        for (var c = 0; c < headers.Count; c++)
        {
            var column = Enumerable.Range(0, dataCount).Select(r => texts[r][c]).ToList();
            var format = FormatOf(column);
            formats.Add(format);
            for (var r = 0; r < texts.Count; r++)
                typed[r][c] = ValueOf(texts[r][c], format);
        }

        return new ReportTable(index, Data.Table.From(headers, typed), formats, positions.Count > 0 ? positions[0] : 1, hasTotal ? positions[^1] : null, null);
    }

    /// <summary>A heading cell's name: its text on one line, at most 200 characters. The read-back
    /// check uses the same, so a heading typed over two lines compares as it was learned.</summary>
    public static string HeadingOf(TableCell cell) => Clip(WordText.TextOf(cell).ReplaceLineEndings(" "), 200);

    /// <summary>A number or date format that every non-empty cell of the column reads in and
    /// writes back exactly; otherwise text.</summary>
    internal static ColumnFormat FormatOf(IReadOnlyList<string> cells)
    {
        var filled = cells.Where(t => t.Length > 0).ToList();
        if (filled.Count == 0)
            return ColumnFormat.Text;

        var numbers = new List<(string, decimal, NumberFormat)>();
        foreach (var text in filled)
        {
            if (!TextValues.TryParseNumber(text, out var value, out var format))
                break;
            numbers.Add((text, value, format));
        }
        if (numbers.Count == filled.Count && TextValues.CommonFormat(numbers) is { } common)
            return new ColumnFormat(Number: TextValues.Widen(common, numbers.Max(n => Math.Abs(n.Item2))));

        return TextValues.CommonDateFormat(filled) is { } date ? new ColumnFormat(Date: date) : ColumnFormat.Text;
    }

    /// <summary>A cell's value under its column's format; a cell that doesn't fit (a totals label
    /// in a number column) stays text.</summary>
    internal static CellValue ValueOf(string text, ColumnFormat format)
    {
        if (text.Length == 0)
            return CellValue.Empty;
        if (format.Number is { } number && TextValues.TryParseNumber(text, out var value, out _)
            && TextValues.FormatNumber(value, number) == text)
            return CellValue.OfNumber(value);
        if (format.Date is { } date && TextValues.TryParseDate(text, date, out var day))
            return CellValue.OfDate(day);
        return CellValue.OfText(text);
    }

    private static CellValue Untyped(string text) => text.Length == 0 ? CellValue.Empty : CellValue.OfText(text);

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}
