using DocumentFormat.OpenXml.Packaging;
using Litos.Office.Exec;
using Litos.Office.Plan;
using Litos.Office.Reports;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace Litos.Office.Pptx;

/// <summary>Where a deck's tables sit, for the template, the writer and the layout check.</summary>
internal static class PptTables
{
    public static P.GraphicFrame? FrameOf(A.Table table) => table.Ancestors<P.GraphicFrame>().FirstOrDefault();

    public static long HeightOf(A.TableRow row) => row.Height?.Value ?? 0;

    /// <summary>The frame's height follows its rows: PowerPoint draws rows past a frame that is too
    /// short, but other tools don't.</summary>
    public static void FitFrame(A.Table table)
    {
        if (FrameOf(table)?.Transform?.Extents is { } extents)
            extents.Cy = table.Elements<A.TableRow>().Sum(HeightOf);
    }

    public static (A.Table Table, int Slide)? Find(PresentationPart presentation, Func<A.Table, bool> match) =>
        PptReader.AllTables(presentation).Where(t => match(t.Table)).Select(t => ((A.Table, int)?)(t.Table, t.Number)).FirstOrDefault();

    public static A.TableRow? RowWith(A.Table table, string placeholder) =>
        table.Elements<A.TableRow>().FirstOrDefault(r => r.Descendants<A.Text>().Any(t => t.Text.Contains(placeholder, StringComparison.Ordinal)));
}

/// <summary>
/// Turns the completed example deck into the template a skill stores (PowerPoint design §3): each
/// field's text becomes <c>{{fN}}</c>, the data table keeps its heading row, one row template and
/// its totals row, and its frame shrinks to fit. Comments are removed; slides, masters, layouts,
/// themes, images, notes and animations are left exactly as they are.
/// </summary>
public static class PptTemplateExtractor
{
    public static byte[] Extract(byte[] exampleBytes, ReportTable dataTable, IReadOnlyList<FieldSpan> fields)
    {
        if (dataTable.Problem is not null)
            throw new ArgumentException($"Table {dataTable.Index + 1} can't be the data table: {dataTable.Problem}", nameof(dataTable));

        using var stream = new MemoryStream();
        stream.Write(exampleBytes);
        using (var deck = PresentationDocument.Open(stream, true))
        {
            var presentation = deck.PresentationPart ?? throw new OfficeFileException("not_a_presentation", "The example has no presentation part.");
            DropComments(presentation);

            var slides = PptText.SlidesOf(presentation).ToDictionary(s => s.Uri.OriginalString, s => PptText.ParagraphsOf(s.Slide!), StringComparer.Ordinal);
            foreach (var span in fields.OrderBy(f => f.Part, StringComparer.Ordinal).ThenBy(f => f.Paragraph).ThenByDescending(f => f.Start))
            {
                if (!slides.TryGetValue(span.Part, out var paragraphs) || span.Paragraph < 0 || span.Paragraph >= paragraphs.Count)
                    throw new ArgumentException($"Field {span.Id} points at a paragraph the example doesn't have.", nameof(fields));
                PptText.ReplaceSpan(paragraphs[span.Paragraph], span.Start, span.Length, Placeholders.Field(span.Id));
            }

            var tables = PptReader.AllTables(presentation);
            if (dataTable.Index < 0 || dataTable.Index >= tables.Count)
                throw new ArgumentException("The data table isn't in the example.", nameof(dataTable));
            KeepRowTemplate(tables[dataTable.Index].Table, dataTable);
        }
        return stream.ToArray();
    }

    private static void KeepRowTemplate(A.Table table, ReportTable dataTable)
    {
        var rows = table.Elements<A.TableRow>().ToList();
        if (dataTable.Table.Rows.Count == 0 || dataTable.FirstDataRow >= rows.Count)
            throw new OfficeFileException("no_data_rows", "The example's data table has no rows to learn from.");

        var template = rows[dataTable.FirstDataRow];
        var total = dataTable.TotalRow is { } at && at < rows.Count ? rows[at] : null;
        if (ReferenceEquals(total, template))
            throw new OfficeFileException("no_data_rows", "The example's data table has only a totals row.");

        foreach (var row in rows.Skip(1).Where(r => !ReferenceEquals(r, template) && !ReferenceEquals(r, total)))
            row.Remove();
        var cells = template.Elements<A.TableCell>().ToList();
        for (var c = 0; c < cells.Count; c++)
            PptText.SetCellText(cells[c], Placeholders.Cell(c));
        if (total is not null)
        {
            var totalCells = total.Elements<A.TableCell>().ToList();
            for (var c = 0; c < totalCells.Count; c++)
                PptText.SetCellText(totalCells[c], Placeholders.Total(c));
        }
        PptTables.FitFrame(table);
    }

    /// <summary>Comments are notes about the example, often about its data; they aren't kept.</summary>
    private static void DropComments(PresentationPart presentation)
    {
        static bool IsComment(OpenXmlPart part) =>
            part.RelationshipType.EndsWith("/comments", StringComparison.OrdinalIgnoreCase)
            || part.RelationshipType.EndsWith("/commentAuthors", StringComparison.OrdinalIgnoreCase)
            || part.RelationshipType.EndsWith("/authors", StringComparison.OrdinalIgnoreCase);

        foreach (var slide in PptText.SlidesOf(presentation))
            foreach (var part in slide.Parts.Select(p => p.OpenXmlPart).Where(IsComment).ToList())
                slide.DeletePart(part);
        foreach (var part in presentation.Parts.Select(p => p.OpenXmlPart).Where(IsComment).ToList())
            presentation.DeletePart(part);
    }
}

/// <summary>
/// Fills a stored deck for one run (PowerPoint design §3), in Word's order: fields first, then one
/// copy of the row template per output row and the totals row, all through the SDK's text API. The
/// data table's frame is resized to its rows.
/// </summary>
public static class PptWriter
{
    public static DocumentWrite Write(byte[] template, WritePresentationStep step, ExecResult result, IReadOnlyList<ScalarValue> scalars, CancellationToken ct = default)
    {
        var problems = new List<string>();
        using var stream = new MemoryStream();
        stream.Write(template);
        var dataIndex = -1;
        using (var deck = PresentationDocument.Open(stream, true))
        {
            var presentation = deck.PresentationPart ?? throw new OfficeFileException("not_a_presentation", "The skill's deck template has no presentation part.");
            var tables = PptReader.AllTables(presentation);
            for (var i = 0; i < tables.Count && dataIndex < 0; i++)
                if (PptTables.RowWith(tables[i].Table, Placeholders.Cell(0)) is not null)
                    dataIndex = i;
            var table = dataIndex >= 0 ? tables[dataIndex].Table : null;
            var rowTemplate = table is null ? null : PptTables.RowWith(table, Placeholders.Cell(0));
            var totalRow = table is null ? null : PptTables.RowWith(table, Placeholders.Total(0));
            if (table is null)
                problems.Add("The deck template has no data table.");

            FillFields(presentation, step, scalars, rowTemplate, totalRow, problems);
            ct.ThrowIfCancellationRequested();
            if (rowTemplate is not null)
            {
                for (var r = 0; r < result.Output.Rows.Count; r++)
                {
                    if (r % 500 == 0)
                        ct.ThrowIfCancellationRequested();
                    var row = (A.TableRow)rowTemplate.CloneNode(true);
                    Fill(row, "c", result.Output.Rows[r], step, problems);
                    rowTemplate.InsertBeforeSelf(row);
                }
                rowTemplate.Remove();
            }
            if (result.GrandTotal is { } total)
            {
                if (totalRow is null)
                    problems.Add("The skill writes a totals row, but the deck template has none.");
                else
                    Fill(totalRow, "t", total, step, problems);
            }
            else
                totalRow?.Remove();
            if (table is not null)
                PptTables.FitFrame(table);
        }
        return new DocumentWrite(stream.ToArray(), dataIndex, problems);
    }

    private static void FillFields(PresentationPart presentation, WritePresentationStep step, IReadOnlyList<ScalarValue> scalars,
        A.TableRow? rowTemplate, A.TableRow? totalRow, List<string> problems)
    {
        var values = scalars.ToDictionary(s => s.Id, s => s.Text, StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slide in PptText.SlidesOf(presentation))
        {
            foreach (var text in slide.Slide!.Descendants<A.Text>().Where(t => t.Text.Contains("{{", StringComparison.Ordinal)).ToList())
            {
                var inTemplateRows = text.Ancestors<A.TableRow>().Any(r => ReferenceEquals(r, rowTemplate) || ReferenceEquals(r, totalRow));
                var filled = Placeholders.Pattern().Replace(text.Text, m =>
                {
                    var id = m.Groups[1].Value + m.Groups[2].Value;
                    if (m.Groups[1].Value != "f")
                    {
                        if (!inTemplateRows)
                            problems.Add($"The deck template has {m.Value} outside its data table.");
                        return m.Value;
                    }
                    if (!values.TryGetValue(id, out var value))
                    {
                        problems.Add($"The deck template has {m.Value}, but the skill has no field {id}.");
                        return m.Value;
                    }
                    placed.Add(id);
                    return value;
                });
                if (filled != text.Text)
                    PptText.SetText(text, filled);
            }
        }
        foreach (var field in step.Fields.Where(f => !placed.Contains(f.Id)))
            problems.Add($"Field {field.Id} has no place in the deck template.");
    }

    private static void Fill(A.TableRow row, string kind, Data.CellValue[] values, WritePresentationStep step, List<string> problems)
    {
        foreach (var text in row.Descendants<A.Text>().Where(t => t.Text.Contains("{{", StringComparison.Ordinal)).ToList())
        {
            var filled = Placeholders.Pattern().Replace(text.Text, m =>
            {
                if (m.Groups[1].Value != kind)
                    return m.Value;
                var column = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (column >= step.Columns.Count || column >= values.Length)
                {
                    problems.Add($"The deck template has {m.Value}, but the report has {step.Columns.Count} column(s).");
                    return m.Value;
                }
                var map = step.Columns[column];
                return ScalarValues.Format(values[column], map.Number, map.Date);
            });
            if (filled != text.Text)
                PptText.SetText(text, filled);
        }
    }
}

/// <summary>
/// The checks on a written deck (PowerPoint design §3): <see cref="FilledReportChecks"/>, plus two
/// layout checks, because a slide has a fixed size. <see cref="LayoutFits"/> fails a deck whose data
/// table would run off its slide; <see cref="TextFits"/> warns when filled text is estimated not to
/// fit its column or box. Nothing is rendered: both are estimates from the stored geometry and font
/// sizes, which is why the test page also asks for a look at every slide.
/// </summary>
public static class PptReportCheck
{
    public const string LayoutFits = "layout_fits";
    public const string TextFits = "text_fits";

    private const long EmuPerPoint = 12700;
    private const int DefaultFontHundredths = 1800;
    private const long DefaultInsetX = 91440;
    private const long DefaultInsetY = 45720;
    /// <summary>An average character's width as a share of the font size. Measured at 0.44 on a
    /// PowerPoint 16 render of the live pass (Aptos, 18 pt); 0.45 keeps the estimate a little
    /// cautious without warning about text that visibly fits.</summary>
    private const double CharWidthPerPoint = 0.45;
    private const double LineHeightPerPoint = 1.2;

    public static IReadOnlyList<ValidationItem> Check(byte[] template, DocumentWrite written, WritePresentationStep step, ExecResult result,
        IReadOnlyList<ScalarValue> scalars, bool roundtrip)
    {
        var items = FilledReportChecks.Check(template, written, step, result, scalars, roundtrip, ReadTable, s => PresentationDocument.Open(s, false));
        try
        {
            using var deck = PresentationDocument.Open(new MemoryStream(written.Bytes, writable: false), false);
            var presentation = deck.PresentationPart!;
            var slideHeight = presentation.Presentation?.SlideSize?.Cy?.Value ?? 6858000;
            var tables = PptReader.AllTables(presentation);
            if (written.DataTable >= 0 && written.DataTable < tables.Count)
                items.Add(Layout(tables[written.DataTable].Table, tables[written.DataTable].Number, slideHeight, result));
            items.Add(TextFit(template, presentation, written.DataTable >= 0 && written.DataTable < tables.Count ? tables[written.DataTable].Table : null));
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or System.Xml.XmlException or InvalidOperationException)
        {
            items.Add(FilledReportChecks.Fail(LayoutFits, $"The saved deck couldn't be opened to check its layout ({ex.Message})."));
        }
        return items;
    }

    private static List<List<string>>? ReadTable(byte[] bytes, int index)
    {
        using var deck = PresentationDocument.Open(new MemoryStream(bytes, writable: false), false);
        var tables = PptReader.AllTables(deck.PresentationPart!);
        if (index < 0 || index >= tables.Count)
            return null;
        return tables[index].Table.Elements<A.TableRow>()
            .Select((r, i) => r.Elements<A.TableCell>().Select(c => i == 0 ? PptReader.HeadingOf(c) : PptText.TextOf(c)).ToList())
            .ToList();
    }

    /// <summary>The table's top plus its rows' heights against the slide's height.</summary>
    internal static ValidationItem Layout(A.Table table, int slide, long slideHeight, ExecResult result)
    {
        var top = PptTables.FrameOf(table)?.Transform?.Offset?.Y?.Value ?? 0;
        var rows = table.Elements<A.TableRow>().ToList();
        var bottom = top + rows.Sum(PptTables.HeightOf);
        if (bottom <= slideHeight)
            return FilledReportChecks.Pass(LayoutFits, $"The table fits on slide {slide}.");

        var fixedHeight = rows.Take(1).Concat(result.GrandTotal is null ? [] : rows.TakeLast(1)).Sum(PptTables.HeightOf);
        var rowHeight = result.Output.Rows.Count > 0 ? PptTables.HeightOf(rows[1]) : 0;
        var room = rowHeight > 0 ? Math.Max(0, (slideHeight - top - fixedHeight) / rowHeight) : 0;
        return FilledReportChecks.Fail(LayoutFits,
            $"The table on slide {slide} has room for {room} row(s); this file gives {result.Output.Rows.Count}, so it would run off the slide. " +
            "Make the rows shorter or the table start higher in the example, or split the report.");
    }

    /// <summary>Warns, never fails: a filled cell wider than its column (it wraps, and the row
    /// grows taller than the layout check assumed), or filled text that needs more lines than its
    /// box has, in a box that doesn't shrink text to fit.</summary>
    internal static ValidationItem TextFit(byte[] template, PresentationPart output, A.Table? dataTable)
    {
        var risks = new List<string>();
        if (dataTable is not null)
        {
            var widths = dataTable.TableGrid?.Elements<A.GridColumn>().Select(g => g.Width?.Value ?? 0).ToList() ?? [];
            foreach (var row in dataTable.Elements<A.TableRow>().Skip(1))
            {
                var cells = row.Elements<A.TableCell>().ToList();
                for (var c = 0; c < cells.Count && c < widths.Count; c++)
                {
                    var text = PptText.TextOf(cells[c]);
                    var perLine = CharsPerLine(widths[c] - 2 * DefaultInsetX, FontOf(cells[c]));
                    if (text.Split('\n').Any(line => line.Length > perLine))
                        risks.Add($"\"{FilledReportChecks.Clip(text)}\" may wrap in its column");
                }
            }
        }

        var slides = PptText.SlidesOf(output);
        foreach (var (slideIndex, shapeIndex) in FieldShapes(template))
        {
            if (slideIndex >= slides.Count || slides[slideIndex].Slide?.Descendants<P.Shape>().ElementAtOrDefault(shapeIndex) is not { } shape)
                continue;
            var body = shape.TextBody;
            var extents = shape.ShapeProperties?.Transform2D?.Extents;
            if (body is null || extents?.Cx is null || extents.Cy is null || AutoFits(body.BodyProperties))
                continue;
            var font = body.Descendants<A.RunProperties>().Select(r => r.FontSize?.Value).FirstOrDefault(f => f is not null) ?? DefaultFontHundredths;
            var perLine = CharsPerLine(extents.Cx.Value - 2 * DefaultInsetX, font);
            var lines = (int)Math.Max(1, (extents.Cy.Value - 2 * DefaultInsetY) / (LineHeightPerPoint * font / 100.0 * EmuPerPoint));
            var needed = body.Elements<A.Paragraph>().Sum(p => PptText.TextOf(p).Split('\n').Sum(l => Math.Max(1, (int)Math.Ceiling(l.Length / (double)perLine))));
            if (needed > lines)
                risks.Add($"the text on slide {slideIndex + 1} may not fit its box");
        }

        return risks.Count == 0
            ? FilledReportChecks.Pass(TextFits, "The filled text is estimated to fit its boxes and columns.")
            : FilledReportChecks.Warn(TextFits, $"Check the slides: {string.Join("; ", risks.Take(3))}{(risks.Count > 3 ? $"; and {risks.Count - 3} more" : "")}.");
    }

    /// <summary>The shapes that held a field placeholder in the template, by slide and position.
    /// The writer never adds or removes shapes, so the same positions name them in the output.</summary>
    private static List<(int Slide, int Shape)> FieldShapes(byte[] template)
    {
        using var deck = PresentationDocument.Open(new MemoryStream(template, writable: false), false);
        var found = new List<(int, int)>();
        var slides = PptText.SlidesOf(deck.PresentationPart!);
        for (var s = 0; s < slides.Count; s++)
        {
            var shapes = slides[s].Slide?.Descendants<P.Shape>().ToList() ?? [];
            for (var i = 0; i < shapes.Count; i++)
                if (shapes[i].Descendants<A.Text>().Any(t => t.Text.Contains("{{f", StringComparison.Ordinal)))
                    found.Add((s, i));
        }
        return found;
    }

    private static bool AutoFits(A.BodyProperties? properties) =>
        properties?.GetFirstChild<A.NormalAutoFit>() is not null || properties?.GetFirstChild<A.ShapeAutoFit>() is not null;

    private static int FontOf(A.TableCell cell) =>
        cell.Descendants<A.RunProperties>().Select(r => r.FontSize?.Value).FirstOrDefault(f => f is not null) ?? DefaultFontHundredths;

    private static int CharsPerLine(long widthEmu, int fontHundredths) =>
        (int)Math.Max(1, widthEmu / (CharWidthPerPoint * fontHundredths / 100.0 * EmuPerPoint));
}
