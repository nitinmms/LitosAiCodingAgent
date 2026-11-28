using Litos.Office.Data;
using Litos.Office.Excel;

namespace Litos.Office.Reports;

/// <summary>What a learned skill's report is written as.</summary>
public enum ReportFormat { Excel, Word, PowerPoint }

/// <summary>What <see cref="Learning.PlanAssembler"/> needs to write a filled report: its format
/// and its data table's column formats, in the example's column order.</summary>
public sealed record ReportShape(ReportFormat Format, IReadOnlyList<ColumnFormat> Columns);

/// <summary>How a column's values read in the document: a number format, a date format, or
/// neither (text).</summary>
public sealed record ColumnFormat(NumberFormat? Number = null, DateFormat? Date = null)
{
    public static ColumnFormat Text { get; } = new();
}

/// <summary>
/// One table of a Word report or a deck. <see cref="Table"/> is header row → columns, then every
/// other non-empty row, the totals row last when <see cref="HasTotalRow"/> (the same convention as
/// an Excel sheet, so <see cref="Learning.ExampleTable.Split"/> applies). <see cref="FirstDataRow"/>
/// and <see cref="TotalRow"/> are positions among the table's own rows (the heading is row 0).
/// <see cref="Problem"/> says why this table can't be the data table; it is still read so its text
/// is known.
/// </summary>
public sealed record ReportTable(
    int Index,
    Table Table,
    IReadOnlyList<ColumnFormat> Formats,
    int FirstDataRow,
    int? TotalRow,
    string? Problem)
{
    public bool HasTotalRow => TotalRow is not null;
}

/// <summary>A paragraph's visible text and where it is: the part (a Word part or a slide), the
/// paragraph's position among that part's paragraphs, and the table it sits in, if any.</summary>
public sealed record TextSpan(string Part, int Paragraph, string Text, int? Table = null);

/// <summary>A Word report or a deck as Litos learns from it: its tables and its text.</summary>
public sealed record LoadedReport(
    string FileName,
    IReadOnlyList<ReportTable> Tables,
    IReadOnlyList<TextSpan> Texts,
    IReadOnlyList<Finding> Findings);

/// <summary>Where a field's value sits in the example: characters [Start, Start + Length) of a
/// paragraph's text, addressed as <see cref="TextSpan"/> addresses it.</summary>
public sealed record FieldSpan(string Id, string Part, int Paragraph, int Start, int Length);

/// <summary>
/// The format-neutral half of reading a report's tables (Word design §3, PowerPoint design P1): a
/// reader hands over the heading texts and each row's cell texts; this types every column through
/// <see cref="TextValues"/>, finds the totals row, and chooses which table is the data table. The
/// readers keep only what is particular to their format (merged cells, nesting, layout).
/// </summary>
public static class ReportTables
{
    public const int MaxHeadingChars = 200;

    public static ReportTable Unusable(int index, string why) => new(index, new Table([], []), [], 1, null, why);

    /// <summary>A heading's name: its text on one line, at most 200 characters. The read-back
    /// checks use the same, so a heading typed over two lines compares as it was learned.</summary>
    public static string Heading(string text) => Clip(text.ReplaceLineEndings(" "), MaxHeadingChars);

    /// <summary>A table from its heading texts (already normalised by <see cref="Heading"/>) and
    /// its rows below the heading, each with its position among the table's rows.</summary>
    public static ReportTable FromCells(int index, IReadOnlyList<string> headers, IReadOnlyList<(int Position, string[] Cells)> rows, OfficeLimits limits)
    {
        if (headers.Count == 0)
            return Unusable(index, "its first row is empty.");
        if (headers.Any(h => h.Length == 0))
            return Unusable(index, "a column has no heading in the first row.");
        if (headers.Distinct(StringComparer.Ordinal).Count() != headers.Count)
            return Unusable(index, "two columns have the same heading.");
        if (rows.Count > limits.MaxTableRows)
            return Unusable(index, $"it has more than {limits.MaxTableRows:N0} rows.");

        var texts = new List<string[]>();
        var positions = new List<int>();
        foreach (var (position, cells) in rows)
        {
            if (cells.Length != headers.Count)
                return Unusable(index, $"row {position + 1} has {cells.Length} cells but the heading row has {headers.Count}.");
            var row = cells.Select(c => Clip(c, limits.MaxCellChars)).ToArray();
            if (row.All(t => t.Length == 0))
                continue;
            positions.Add(position);
            texts.Add(row);
        }

        var hasTotal = texts.Count > 0 && ExcelReader.IsTotalRow(texts[^1].Select(Untyped).ToArray());
        var dataCount = hasTotal ? texts.Count - 1 : texts.Count;
        var formats = new List<ColumnFormat>();
        var typed = texts.Select(_ => new CellValue[headers.Count]).ToList();
        for (var c = 0; c < headers.Count; c++)
        {
            var format = FormatOf(Enumerable.Range(0, dataCount).Select(r => texts[r][c]).ToList());
            formats.Add(format);
            for (var r = 0; r < texts.Count; r++)
                typed[r][c] = ValueOf(texts[r][c], format);
        }

        return new ReportTable(index, Table.From(headers, typed), formats, positions.Count > 0 ? positions[0] : 1, hasTotal ? positions[^1] : null, null);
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
                ? $"{report.FileName} has no table. Litos learns reports that list the data in a table; reports with no table aren't supported yet."
                : $"No table in {report.FileName} has a column heading that matches a column of the source data ({string.Join(", ", source.Take(8))}).";
            return (null, string.Join(" ", [why, .. skipped]));
        }
        if (scored.Count > 1 && scored[1].Score == scored[0].Score)
            return (null, $"Tables {scored[0].Table.Index + 1} and {scored[1].Table.Index + 1} of {report.FileName} both look like the data table. " +
                          "Delete one of them from the example, or make their headings different, and try again.");
        return (scored[0].Table, null);
    }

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

    internal static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>
/// The placeholders a stored report template holds (Word and PowerPoint alike): <c>{{fN}}</c> for
/// field N, <c>{{cI}}</c> for column I of the row template, <c>{{tI}}</c> for column I of the
/// totals row. One syntax, one pattern, so the extractors, writers and gates agree.
/// </summary>
public static partial class Placeholders
{
    public static string Field(string id) => "{{" + id + "}}";

    public static string Cell(int column) => "{{c" + column + "}}";

    public static string Total(int column) => "{{t" + column + "}}";

    /// <summary>Group 1 is the kind (f, c or t), group 2 the number.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\{\{([fct])(\d{1,4})\}\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    public static partial System.Text.RegularExpressions.Regex Pattern();
}
