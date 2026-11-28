using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Litos.Office.Reports;
using A = DocumentFormat.OpenXml.Drawing;

namespace Litos.Office.Pptx;

/// <summary>
/// Reads a gated .pptx into the same shape as a Word report (PowerPoint design §3): every table on
/// every slide, in the order the deck shows them, typed by <see cref="ReportTables"/>, and one
/// <see cref="TextSpan"/> per paragraph with the slide's part as its part. Speaker notes, layouts and
/// masters are not read: they are kept as they are. Read-only from bytes.
/// </summary>
public static class PptReader
{
    public static LoadedReport Read(byte[] bytes, string fileName, OfficeLimits? limits = null, CancellationToken ct = default)
    {
        limits ??= OfficeLimits.Default;
        var gate = PresentationGate.Check(bytes, fileName, limits);
        if (!gate.Ok)
        {
            var error = gate.Findings.First(f => f.Severity == FindingSeverity.Error);
            throw new OfficeFileException(error.Code, error.Message);
        }

        var name = Path.GetFileName(fileName);
        try
        {
            using var deck = PresentationDocument.Open(new MemoryStream(bytes, writable: false), false,
                new OpenSettings { MaxCharactersInPart = PackageChecks.MaxInspectedXmlBytes });
            var presentation = deck.PresentationPart ?? throw new OfficeFileException("not_a_presentation", $"{name} isn't a valid PowerPoint deck (it has no presentation part).");

            var tables = new List<ReportTable>();
            var texts = new List<TextSpan>();
            foreach (var slide in PptText.SlidesOf(presentation))
            {
                ct.ThrowIfCancellationRequested();
                if (slide.Slide is not { } root)
                    continue;
                var onSlide = TablesOf(root);
                var first = tables.Count;
                foreach (var table in onSlide)
                    tables.Add(ReadTable(tables.Count, table, limits));

                var paragraphs = PptText.ParagraphsOf(root);
                for (var p = 0; p < paragraphs.Count; p++)
                {
                    var text = PptText.TextOf(paragraphs[p]);
                    if (text.Trim().Length == 0)
                        continue;
                    var table = paragraphs[p].Ancestors<A.Table>().FirstOrDefault();
                    int? index = table is null ? null : first + IndexOf(onSlide, table);
                    texts.Add(new TextSpan(slide.Uri.OriginalString, p, text, index));
                }
            }
            return new LoadedReport(name, tables, texts, gate.Findings);
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or System.Xml.XmlException or InvalidOperationException)
        {
            throw new OfficeFileException("not_a_presentation", $"{name} couldn't be read as a PowerPoint deck ({ex.Message}).", ex);
        }
    }

    /// <summary>A slide's tables in shape order.</summary>
    public static IReadOnlyList<A.Table> TablesOf(OpenXmlElement slide) => slide.Descendants<A.Table>().ToList();

    /// <summary>Every table of the deck in slide order, then shape order: the index a
    /// <see cref="ReportTable"/> has.</summary>
    public static IReadOnlyList<(SlidePart Slide, int Number, A.Table Table)> AllTables(PresentationPart presentation) =>
        [.. PptText.SlidesOf(presentation).SelectMany((s, i) => s.Slide is { } root ? TablesOf(root).Select(t => (s, i + 1, t)) : [])];

    /// <summary>The slide (1 = first shown) that table <paramref name="tableIndex"/> is on, or 0.</summary>
    public static int SlideNumberOf(byte[] bytes, int tableIndex)
    {
        using var deck = PresentationDocument.Open(new MemoryStream(bytes, writable: false), false);
        var tables = deck.PresentationPart is { } presentation ? AllTables(presentation) : [];
        return tableIndex >= 0 && tableIndex < tables.Count ? tables[tableIndex].Number : 0;
    }

    private static int IndexOf(IReadOnlyList<A.Table> tables, A.Table table)
    {
        for (var i = 0; i < tables.Count; i++)
            if (ReferenceEquals(tables[i], table))
                return i;
        return 0;
    }

    private static ReportTable ReadTable(int index, A.Table table, OfficeLimits limits)
    {
        var rows = table.Elements<A.TableRow>().ToList();
        if (rows.Count == 0)
            return ReportTables.Unusable(index, "it has no rows.");
        var cells = table.Descendants<A.TableCell>().ToList();
        if (cells.Any(c => c.GridSpan?.Value > 1 || c.RowSpan?.Value > 1 || c.HorizontalMerge?.Value == true || c.VerticalMerge?.Value == true))
            return ReportTables.Unusable(index, "it has merged cells. Unmerge them so each value has its own cell.");

        var headers = rows[0].Elements<A.TableCell>().Select(HeadingOf).ToList();
        var body = rows.Skip(1).Select((r, i) => (i + 1, r.Elements<A.TableCell>().Select(PptText.TextOf).ToArray())).ToList();
        return ReportTables.FromCells(index, headers, body, limits);
    }

    /// <summary>A heading cell's name (<see cref="ReportTables.Heading"/>).</summary>
    public static string HeadingOf(A.TableCell cell) => ReportTables.Heading(PptText.TextOf(cell));
}
