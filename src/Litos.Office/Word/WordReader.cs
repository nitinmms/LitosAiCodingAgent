using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Reports;
using WTable = DocumentFormat.OpenXml.Wordprocessing.Table;

namespace Litos.Office.Word;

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
        if (rows.Count == 0)
            return ReportTables.Unusable(index, "it has no rows.");
        if (table.Descendants<TableRow>().Count() != rows.Count)
            return ReportTables.Unusable(index, "it has a table inside a cell, or rows inside content controls.");
        if (table.Descendants<GridSpan>().Any(g => g.Val?.Value > 1) || table.Descendants<VerticalMerge>().Any() || table.Descendants<HorizontalMerge>().Any())
            return ReportTables.Unusable(index, "it has merged cells. Unmerge them so each value has its own cell.");

        var headers = rows[0].Elements<TableCell>().Select(HeadingOf).ToList();
        var body = rows.Skip(1).Select((r, i) => (i + 1, r.Elements<TableCell>().Select(WordText.TextOf).ToArray())).ToList();
        return ReportTables.FromCells(index, headers, body, limits);
    }

    /// <summary>A heading cell's name (<see cref="ReportTables.Heading"/>).</summary>
    public static string HeadingOf(TableCell cell) => ReportTables.Heading(WordText.TextOf(cell));
}
