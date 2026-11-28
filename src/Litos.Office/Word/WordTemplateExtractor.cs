using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using WTable = DocumentFormat.OpenXml.Wordprocessing.Table;

namespace Litos.Office.Word;

/// <summary>Where a field's value sits in the example: characters [Start, Start + Length) of a
/// paragraph's text, addressed as <see cref="TextSpan"/> addresses it.</summary>
public sealed record FieldSpan(string Id, string Part, int Paragraph, int Start, int Length);

/// <summary>
/// Turns the completed example into the report template a skill stores (Word design §3): each
/// field's text becomes <c>{{fN}}</c>, the data table keeps its heading row, one row template whose
/// cells read <c>{{cI}}</c> and its totals row (<c>{{tI}}</c>), and every other data row is
/// deleted. The link to an attached Word template and the comments are removed; nothing else is
/// changed, so styles, headers, footers, numbering, images and the fixed wording all stay.
/// </summary>
public static class WordTemplateExtractor
{
    public static string Field(string id) => "{{" + id + "}}";

    public static string Cell(int column) => "{{c" + column + "}}";

    public static string Total(int column) => "{{t" + column + "}}";

    public static byte[] Extract(byte[] exampleBytes, ReportTable dataTable, IReadOnlyList<FieldSpan> fields)
    {
        if (dataTable.Problem is not null)
            throw new ArgumentException($"Table {dataTable.Index + 1} can't be the data table: {dataTable.Problem}", nameof(dataTable));

        using var stream = new MemoryStream();
        stream.Write(exampleBytes);
        using (var doc = WordprocessingDocument.Open(stream, true))
        {
            var main = doc.MainDocumentPart ?? throw new OfficeFileException("not_a_document", "The example has no document part.");
            DropAttachedTemplate(main);
            DropComments(main);

            // Fields first, last-to-first within a paragraph so earlier offsets stay right. Spans are
            // addressed by paragraph position, which the table rewrite below would change.
            var roots = WordText.RootsOf(main).ToDictionary(r => r.Part, r => WordText.ParagraphsOf(r.Root), StringComparer.Ordinal);
            foreach (var span in fields.OrderBy(f => f.Part, StringComparer.Ordinal).ThenBy(f => f.Paragraph).ThenByDescending(f => f.Start))
            {
                if (!roots.TryGetValue(span.Part, out var paragraphs) || span.Paragraph < 0 || span.Paragraph >= paragraphs.Count)
                    throw new ArgumentException($"Field {span.Id} points at a paragraph the example doesn't have.", nameof(fields));
                WordText.ReplaceSpan(paragraphs[span.Paragraph], span.Start, span.Length, Field(span.Id));
            }

            var body = main.Document!.Body!;
            var table = body.Descendants<WTable>().Where(t => !t.Ancestors<WTable>().Any()).ElementAtOrDefault(dataTable.Index)
                        ?? throw new ArgumentException("The data table isn't in the example.", nameof(dataTable));
            KeepRowTemplate(table, dataTable);
        }
        return stream.ToArray();
    }

    private static void KeepRowTemplate(WTable table, ReportTable dataTable)
    {
        var rows = table.Elements<TableRow>().ToList();
        if (dataTable.Table.Rows.Count == 0 || dataTable.FirstDataRow >= rows.Count)
            throw new OfficeFileException("no_data_rows", "The example's data table has no rows to learn from.");

        var template = rows[dataTable.FirstDataRow];
        var total = dataTable.TotalRow is { } at && at < rows.Count ? rows[at] : null;
        if (ReferenceEquals(total, template))
            throw new OfficeFileException("no_data_rows", "The example's data table has only a totals row.");

        foreach (var row in rows.Skip(1).Where(r => !ReferenceEquals(r, template) && !ReferenceEquals(r, total)))
            row.Remove();

        var cells = template.Elements<TableCell>().ToList();
        for (var c = 0; c < cells.Count; c++)
            WordText.SetCellText(cells[c], Cell(c));
        if (total is not null)
        {
            var totalCells = total.Elements<TableCell>().ToList();
            for (var c = 0; c < totalCells.Count; c++)
                WordText.SetCellText(totalCells[c], Total(c));
        }
    }

    private static void DropAttachedTemplate(MainDocumentPart main)
    {
        if (main.DocumentSettingsPart is not { } settings)
            return;
        foreach (var attached in settings.Settings?.Descendants<AttachedTemplate>().ToList() ?? [])
            attached.Remove();
        foreach (var link in settings.ExternalRelationships.Where(r => r.RelationshipType == WordGate.AttachedTemplateRelationship).ToList())
            settings.DeleteExternalRelationship(link);
    }

    /// <summary>Comments are notes about the example, often about its data; they aren't kept.</summary>
    private static void DropComments(MainDocumentPart main)
    {
        foreach (var (_, root) in WordText.RootsOf(main))
        {
            foreach (var mark in root.Descendants().Where(e => e is CommentRangeStart or CommentRangeEnd).ToList())
                mark.Remove();
            foreach (var reference in root.Descendants<CommentReference>().ToList())
            {
                var run = reference.Parent as Run;
                reference.Remove();
                if (run is not null && !run.ChildElements.Any(e => e is not RunProperties))
                    run.Remove();
            }
        }
        foreach (var part in main.Parts.Select(p => p.OpenXmlPart)
                     .Where(p => p.RelationshipType.Contains("/comments", StringComparison.OrdinalIgnoreCase)
                                 || p.RelationshipType.EndsWith("/commentsExtended", StringComparison.OrdinalIgnoreCase)
                                 || p.RelationshipType.EndsWith("/commentsIds", StringComparison.OrdinalIgnoreCase)
                                 || p.RelationshipType.EndsWith("/commentsExtensible", StringComparison.OrdinalIgnoreCase))
                     .ToList())
            main.DeletePart(part);
    }
}
