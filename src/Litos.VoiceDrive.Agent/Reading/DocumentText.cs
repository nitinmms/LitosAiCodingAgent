using System.Text;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using W = DocumentFormat.OpenXml.Wordprocessing;
using S = DocumentFormat.OpenXml.Spreadsheet;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using P = DocumentFormat.OpenXml.Presentation;

namespace Litos.VoiceDrive.Agent.Reading;

/// <summary>
/// The text of a shared document, read on the phone (§4.5): PDFs with PdfPig (a "[Page n]" line before each page), and
/// Word, Excel and PowerPoint with the Open XML SDK, a small converter of our own instead of MarkItDown. Headings are
/// marked with #, tables are rows of cells separated by |, and each sheet and slide has a heading of its own.
/// </summary>
public static class DocumentText
{
    public static bool CanRead(string path) => Path.GetExtension(path).ToLowerInvariant() is ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".txt" or ".md" or ".csv" or ".tsv" or ".json" or ".html" or ".htm";

    /// <summary>The document's text; <see cref="ReadProblem"/> when it can't be read.</summary>
    public static string Read(string path, CancellationToken ct = default)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            return extension switch
            {
                ".pdf" => Pdf(File.ReadAllBytes(path), ct),
                ".docx" => Word(path),
                ".xlsx" => Excel(path),
                ".pptx" => PowerPoint(path),
                ".doc" or ".xls" or ".ppt" => throw new ReadProblem("This older Office format can't be read on the phone. Save it as .docx, .xlsx or .pptx, or as a PDF, and share that."),
                ".html" or ".htm" => WebPageReader.TextOf(new AngleSharp.Html.Parser.HtmlParser().ParseDocument(File.ReadAllText(path)).Body!),
                _ => File.ReadAllText(path),
            };
        }
        catch (ReadProblem)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ReadProblem("It couldn't be opened. It may be damaged or need a password.");
        }
    }

    public static string Pdf(byte[] pdf, CancellationToken ct = default)
    {
        using var document = PdfDocument.Open(pdf);
        var text = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var content = ContentOrderTextExtractor.GetText(page).Replace("\r\n", "\n").Trim();
            if (content.Length > 0) text.Append($"[Page {page.Number}]\n").Append(content).Append("\n\n");
        }
        return text.ToString().TrimEnd();
    }

    public static string Word(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return "";
        var text = new StringBuilder();
        foreach (var block in body.ChildElements)
        {
            switch (block)
            {
                case W.Paragraph p:
                    var line = ParagraphText(p);
                    if (line.Length == 0) continue;
                    var style = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
                    var level = style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && int.TryParse(style[7..], out var n) ? Math.Clamp(n, 1, 6)
                        : style.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    var bullet = p.ParagraphProperties?.NumberingProperties is not null;
                    text.Append(level > 0 ? new string('#', level) + " " : bullet ? "- " : "").AppendLine(line);
                    break;
                case W.Table table:
                    foreach (var row in table.Elements<W.TableRow>())
                        text.AppendLine("| " + string.Join(" | ", row.Elements<W.TableCell>().Select(c => string.Join(" ", c.Elements<W.Paragraph>().Select(ParagraphText)).Trim())) + " |");
                    text.AppendLine();
                    break;
            }
        }
        return text.ToString().Trim();
    }

    static string ParagraphText(W.Paragraph p) => string.Concat(p.Descendants().Select(e => e switch
    {
        W.Text t => t.Text,
        W.TabChar => "\t",
        W.Break => "\n",
        _ => "",
    })).Trim();

    public static string Excel(string path)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        var book = doc.WorkbookPart;
        if (book?.Workbook?.Sheets is null) return "";
        var shared = book.SharedStringTablePart?.SharedStringTable?.Elements<S.SharedStringItem>().Select(i => i.InnerText).ToArray() ?? [];
        var text = new StringBuilder();
        foreach (var sheet in book.Workbook.Sheets.Elements<S.Sheet>())
        {
            if (sheet.Id?.Value is not { } id || book.GetPartById(id) is not WorksheetPart part) continue;
            text.AppendLine($"## Sheet: {sheet.Name}");
            foreach (var row in part.Worksheet?.Descendants<S.Row>() ?? [])
            {
                var cells = new List<string>();
                foreach (var cell in row.Elements<S.Cell>())
                {
                    // Columns by letter, so a gap stays a gap and the columns line up.
                    var column = ColumnIndex(cell.CellReference?.Value);
                    while (column > 0 && cells.Count < column) cells.Add("");
                    cells.Add(CellText(cell, shared));
                }
                while (cells.Count > 0 && cells[^1].Length == 0) cells.RemoveAt(cells.Count - 1);
                if (cells.Count > 0) text.AppendLine("| " + string.Join(" | ", cells) + " |");
            }
            text.AppendLine();
        }
        return text.ToString().Trim();
    }

    static string CellText(S.Cell cell, string[] shared)
    {
        var value = cell.CellValue?.Text ?? cell.InlineString?.InnerText ?? "";
        if (cell.DataType?.Value == S.CellValues.SharedString && int.TryParse(value, out var i) && i >= 0 && i < shared.Length) return shared[i].Trim();
        if (cell.DataType?.Value == S.CellValues.Boolean) return value == "1" ? "TRUE" : "FALSE";
        return value.Trim();
    }

    /// <summary>"C7" → 2 (A is 0); -1 when there is no reference.</summary>
    internal static int ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return -1;
        var index = 0;
        foreach (var c in reference)
        {
            if (!char.IsLetter(c)) break;
            index = index * 26 + (char.ToUpperInvariant(c) - 'A' + 1);
        }
        return index - 1;
    }

    /// <summary>The line under a slide that is mostly a picture: numbers in a picture can't be read (grill me §4.1).</summary>
    public const string PictureOnly = "[A picture with little text: any numbers in it can't be read.]";

    const int PictureSlideChars = 40;

    /// <summary>
    /// A chart's numbers from its cached values (grill me §4.1), without opening Excel:
    /// <c>Chart "Revenue by quarter": Q1 12, Q2 14</c>, with each series named when there is more than one.
    /// </summary>
    internal static string? ChartLine(ChartPart part)
    {
        var chart = part.ChartSpace?.GetFirstChild<C.Chart>();
        if (chart?.PlotArea is not { } plot) return null;
        var title = string.Concat(chart.Title?.Descendants<A.Text>().Select(t => t.Text) ?? []).Trim();
        var series = plot.Descendants().Where(e => e.LocalName == "ser").Select(ser =>
        {
            var name = string.Concat(ser.GetFirstChild<C.SeriesText>()?.Descendants<C.NumericValue>().Select(v => v.Text) ?? []).Trim();
            var categories = ser.Elements().FirstOrDefault(e => e.LocalName is "cat" or "xVal")?.Descendants<C.NumericValue>().Select(v => v.Text.Trim()).ToList() ?? [];
            var values = ser.Elements().FirstOrDefault(e => e.LocalName is "val" or "yVal")?.Descendants<C.NumericValue>().Select(v => Number(v.Text)).ToList() ?? [];
            var points = values.Select((v, i) => i < categories.Count && categories[i].Length > 0 ? $"{categories[i]} {v}" : v);
            return (Name: name, Points: string.Join(", ", points));
        }).Where(s => s.Points.Length > 0).ToList();
        if (series.Count == 0) return null;
        var head = $"Chart \"{(title.Length > 0 ? title : "untitled")}\"";
        return series.Count == 1 && series[0].Name.Length == 0
            ? $"{head}: {series[0].Points}"
            : head + " — " + string.Join("; ", series.Select((s, i) => $"{(s.Name.Length > 0 ? s.Name : $"Series {i + 1}")}: {s.Points}"));
    }

    /// <summary>A cached value as written, without the float noise a chart's cache often holds ("14.000000000000002" → "14").</summary>
    static string Number(string text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
            ? Math.Round(d, 6).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)
            : text.Trim();

    public static string PowerPoint(string path)
    {
        using var doc = PresentationDocument.Open(path, false);
        var presentation = doc.PresentationPart;
        var ids = presentation?.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>().ToList() ?? [];
        var text = new StringBuilder();
        var number = 0;
        foreach (var id in ids)
        {
            number++;
            if (id.RelationshipId?.Value is not { } rel || presentation!.GetPartById(rel) is not SlidePart slide) continue;
            text.AppendLine($"## Slide {number}");
            var words = 0;
            foreach (var paragraph in slide.Slide?.Descendants<A.Paragraph>() ?? [])
            {
                var line = string.Concat(paragraph.Descendants<A.Text>().Select(t => t.Text)).Trim();
                if (line.Length == 0) continue;
                text.AppendLine(line);
                words += line.Length;
            }
            var charts = slide.ChartParts.Select(ChartLine).Where(l => l is not null).ToList();
            foreach (var chart in charts) text.AppendLine(chart);
            if (charts.Count == 0 && words < PictureSlideChars && slide.Slide?.Descendants<P.Picture>().Any() == true) text.AppendLine(PictureOnly);
            var notes = slide.NotesSlidePart?.NotesSlide?.Descendants<A.Text>().Select(t => t.Text).Where(t => t.Trim().Length > 0 && !int.TryParse(t, out _)).ToList();
            if (notes is { Count: > 0 }) text.AppendLine("Notes: " + string.Join(" ", notes).Trim());
            text.AppendLine();
        }
        return text.ToString().Trim();
    }
}
