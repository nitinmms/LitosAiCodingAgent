using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Exec;
using Litos.Office.Plan;
using WTable = DocumentFormat.OpenXml.Wordprocessing.Table;

namespace Litos.Office.Word;

/// <summary>A written report, in memory. <see cref="Problems"/> lists every placeholder that
/// couldn't be filled and every field that had nowhere to go; a report with any is never published.</summary>
public sealed record DocumentWrite(byte[] Bytes, int DataTable, IReadOnlyList<string> Problems);

/// <summary>
/// Fills a stored Word template for one run (Word design §3 WordWriter): fields first, then one
/// copy of the row template per output row and the totals row, all through the SDK's text API, so a
/// value is only ever text. Values are written after the placeholders were found, and never scanned
/// again, so a cell that happens to read "{{f1}}" stays exactly that.
/// </summary>
public static partial class WordWriter
{
    [GeneratedRegex(@"\{\{([fct])(\d{1,4})\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    public static DocumentWrite Write(byte[] template, WriteDocumentStep step, ExecResult result, IReadOnlyList<ScalarValue> scalars, CancellationToken ct = default)
    {
        var problems = new List<string>();
        using var stream = new MemoryStream();
        stream.Write(template);
        int dataIndex;
        using (var doc = WordprocessingDocument.Open(stream, true))
        {
            var main = doc.MainDocumentPart ?? throw new OfficeFileException("not_a_document", "The skill's report template has no document part.");
            var tables = main.Document?.Body?.Descendants<WTable>().Where(t => !t.Ancestors<WTable>().Any()).ToList() ?? [];
            dataIndex = tables.FindIndex(t => RowWith(t, WordTemplateExtractor.Cell(0)) is not null);
            var table = dataIndex >= 0 ? tables[dataIndex] : null;
            var rowTemplate = table is null ? null : RowWith(table, WordTemplateExtractor.Cell(0));
            var totalRow = table is null ? null : RowWith(table, WordTemplateExtractor.Total(0));
            if (table is null)
                problems.Add("The report template has no data table.");

            FillFields(main, step, scalars, rowTemplate, totalRow, problems);
            ct.ThrowIfCancellationRequested();
            if (rowTemplate is not null)
                FillRows(rowTemplate, step, result, problems, ct);
            FillTotal(totalRow, step, result, problems);
        }
        return new DocumentWrite(stream.ToArray(), dataIndex, problems);
    }

    private static TableRow? RowWith(WTable table, string placeholder) =>
        table.Elements<TableRow>().FirstOrDefault(r => r.Descendants<Text>().Any(t => t.Text.Contains(placeholder, StringComparison.Ordinal)));

    /// <summary>Every <c>{{fN}}</c> anywhere in the document. A cell or total placeholder outside
    /// the data table's two template rows means the template was changed: a problem.</summary>
    private static void FillFields(MainDocumentPart main, WriteDocumentStep step, IReadOnlyList<ScalarValue> scalars,
        TableRow? rowTemplate, TableRow? totalRow, List<string> problems)
    {
        var values = scalars.ToDictionary(s => s.Id, s => s.Text, StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, root) in WordText.RootsOf(main))
        {
            foreach (var text in root.Descendants<Text>().Where(t => t.Text.Contains("{{", StringComparison.Ordinal)).ToList())
            {
                var inTemplateRows = text.Ancestors<TableRow>().Any(r => ReferenceEquals(r, rowTemplate) || ReferenceEquals(r, totalRow));
                var filled = Placeholder().Replace(text.Text, m =>
                {
                    var id = m.Groups[1].Value + m.Groups[2].Value;
                    if (m.Groups[1].Value != "f")
                    {
                        if (!inTemplateRows)
                            problems.Add($"The report template has {m.Value} outside its data table.");
                        return m.Value;
                    }
                    if (!values.TryGetValue(id, out var value))
                    {
                        problems.Add($"The report template has {m.Value}, but the skill has no field {id}.");
                        return m.Value;
                    }
                    placed.Add(id);
                    return value;
                });
                if (filled != text.Text)
                    WordText.SetText(text, filled);
            }
        }
        foreach (var field in step.Fields.Where(f => !placed.Contains(f.Id)))
            problems.Add($"Field {field.Id} has no place in the report template.");
    }

    private static void FillRows(TableRow rowTemplate, WriteDocumentStep step, ExecResult result, List<string> problems, CancellationToken ct)
    {
        for (var r = 0; r < result.Output.Rows.Count; r++)
        {
            if (r % 500 == 0)
                ct.ThrowIfCancellationRequested();
            var row = (TableRow)rowTemplate.CloneNode(true);
            Fill(row, "c", result.Output.Rows[r], step, problems);
            rowTemplate.InsertBeforeSelf(row);
        }
        rowTemplate.Remove();
    }

    private static void FillTotal(TableRow? totalRow, WriteDocumentStep step, ExecResult result, List<string> problems)
    {
        if (result.GrandTotal is { } total)
        {
            if (totalRow is null)
                problems.Add("The skill writes a totals row, but the report template has none.");
            else
                Fill(totalRow, "t", total, step, problems);
        }
        else
            totalRow?.Remove();
    }

    private static void Fill(TableRow row, string kind, Data.CellValue[] values, WriteDocumentStep step, List<string> problems)
    {
        foreach (var text in row.Descendants<Text>().Where(t => t.Text.Contains("{{", StringComparison.Ordinal)).ToList())
        {
            var filled = Placeholder().Replace(text.Text, m =>
            {
                if (m.Groups[1].Value != kind)
                    return m.Value;
                var column = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (column >= step.Columns.Count || column >= values.Length)
                {
                    problems.Add($"The report template has {m.Value}, but the report has {step.Columns.Count} column(s).");
                    return m.Value;
                }
                var map = step.Columns[column];
                return ScalarValues.Format(values[column], map.Number, map.Date);
            });
            if (filled != text.Text)
                WordText.SetText(text, filled);
        }
    }
}
