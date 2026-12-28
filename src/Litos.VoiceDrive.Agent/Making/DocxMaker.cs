using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>
/// Writes a Word document with the Open XML SDK (MIT): real Title and Heading styles (so Word's navigation works), real
/// bullet and numbered lists, bordered tables with a repeating header row, and charts and photos as pictures.
/// Hindi is set in the complex-script font (Nirmala UI, which Word and Office on phones have).
/// </summary>
public static class DocxMaker
{
    const string BodyFont = "Calibri", HindiFont = "Nirmala UI";
    const long MaxPictureWidth = 6L * 914400; // 6 inches in EMU
    const int BulletList = 1, NumberedList = 2;

    public static void Write(DocumentSpec spec, Stream output)
    {
        using var word = WordprocessingDocument.Create(output, WordprocessingDocumentType.Document);
        var main = word.AddMainDocumentPart();
        main.Document = new Document(new Body());
        AddStyles(main);
        var numbering = AddNumbering(main);
        var body = main.Document.Body!;
        var pictures = 0;
        var lists = 2;
        word.PackageProperties.Title = spec.Title ?? spec.FileName;
        word.PackageProperties.Creator = "Litos";

        if (spec.Title is { } title) body.Append(Para(title, "Title"));
        foreach (var block in spec.Blocks)
            switch (block.Kind)
            {
                case BlockKind.Heading:
                    body.Append(Para(block.Text, "Heading" + block.Level));
                    break;
                case BlockKind.Paragraph:
                    body.Append(Para(block.Text, null));
                    break;
                case BlockKind.Notes:
                    body.Append(Para(block.Text, null, italic: true));
                    break;
                case BlockKind.Bullets:
                {
                    var num = BulletList;
                    if (block.Numbered)
                    {
                        num = ++lists; // each numbered list starts again at 1
                        numbering.Append(new NumberingInstance(new AbstractNumId { Val = NumberedList },
                            new LevelOverride(new StartOverrideNumberingValue { Val = 1 }) { LevelIndex = 0 }) { NumberID = num });
                    }
                    foreach (var item in block.Items)
                    {
                        var p = Para(item, "ListParagraph");
                        p.ParagraphProperties!.Append(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = num }));
                        body.Append(p);
                    }
                    break;
                }
                case BlockKind.Table:
                    body.Append(Table(block));
                    body.Append(new Paragraph());
                    break;
                case BlockKind.Chart:
                    body.Append(Picture(main, ImageBytes.FromPng(ChartDrawer.Png(block.Chart!), 1200, 750), ++pictures));
                    break;
                case BlockKind.Image:
                    body.Append(Picture(main, ImageBytes.Load(block.ImagePath!), ++pictures));
                    break;
                case BlockKind.PageBreak:
                    body.Append(new Paragraph(new Run(new Break { Type = BreakValues.Page })));
                    break;
            }
        body.Append(new SectionProperties(
            new PageSize { Width = 11906, Height = 16838 }, // A4
            new PageMargin { Top = 1134, Bottom = 1134, Left = 1134, Right = 1134, Header = 708, Footer = 708, Gutter = 0 }));
        numbering.Save();
        main.Document.Save();
    }

    static Paragraph Para(string text, string? style, bool italic = false, bool bold = false)
    {
        var properties = new ParagraphProperties();
        if (style is not null) properties.Append(new ParagraphStyleId { Val = style });
        var paragraph = new Paragraph(properties);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var run = new Run();
        var runProperties = new RunProperties();
        if (bold) runProperties.Append(new Bold(), new BoldComplexScript());
        if (italic) runProperties.Append(new Italic(), new Color { Val = "6B7280" });
        if (runProperties.HasChildren) run.Append(runProperties);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) run.Append(new Break());
            run.Append(new Text(lines[i]) { Space = SpaceProcessingModeValues.Preserve });
        }
        paragraph.Append(run);
        return paragraph;
    }

    static Table Table(DocBlock block)
    {
        var columns = Math.Max(block.Columns.Count, block.Rows.Select(r => r.Count).DefaultIfEmpty(0).Max());
        var border = new Func<OpenXmlElement>[]
        {
            () => new TopBorder { Val = BorderValues.Single, Size = 4, Color = "C8CDD5" },
            () => new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "C8CDD5" },
            () => new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "C8CDD5" },
            () => new RightBorder { Val = BorderValues.Single, Size = 4, Color = "C8CDD5" },
            () => new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "C8CDD5" },
            () => new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "C8CDD5" },
        };
        var table = new Table(new TableProperties(
            new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
            new TableBorders(border.Select(b => b())),
            new TableLayout { Type = TableLayoutValues.Autofit }));
        var grid = new TableGrid();
        for (var i = 0; i < columns; i++) grid.Append(new GridColumn());
        table.Append(grid);
        var numeric = Enumerable.Range(0, columns).Select(c => block.Rows.Count > 0 && block.Rows.All(r => c >= r.Count || r[c].Number is not null || r[c].Text.Length == 0)).ToList();

        TableRow Row(IReadOnlyList<string> cells, bool header)
        {
            var row = new TableRow();
            if (header) row.Append(new TableRowProperties(new TableHeader()));
            for (var i = 0; i < columns; i++)
            {
                var p = Para(i < cells.Count ? cells[i] : "", null, bold: header);
                p.ParagraphProperties!.Append(new SpacingBetweenLines { After = "0" });
                if (!header && numeric[i]) p.ParagraphProperties!.Append(new Justification { Val = JustificationValues.Right });
                var cell = new TableCell(header ? new TableCellProperties(new Shading { Val = ShadingPatternValues.Clear, Fill = "EEF1F5" }) : new TableCellProperties(), p);
                row.Append(cell);
            }
            return row;
        }

        if (block.Columns.Count > 0) table.Append(Row(block.Columns, true));
        foreach (var r in block.Rows) table.Append(Row([.. r.Select(c => c.Text)], false));
        return table;
    }

    static Paragraph Picture(MainDocumentPart main, ImageBytes image, int id)
    {
        var part = main.AddImagePart(image.Png ? ImagePartType.Png : ImagePartType.Jpeg);
        using (var stream = new MemoryStream(image.Data)) part.FeedData(stream);
        var rel = main.GetIdOfPart(part);
        long cx = image.Width * 9525L, cy = image.Height * 9525L;
        if (cx > MaxPictureWidth) { cy = cy * MaxPictureWidth / cx; cx = MaxPictureWidth; }
        var name = "Picture " + id.ToString(CultureInfo.InvariantCulture);
        var graphic = new A.Graphic(new A.GraphicData(
            new PIC.Picture(
                new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = 0U, Name = name }, new PIC.NonVisualPictureDrawingProperties()),
                new PIC.BlipFill(new A.Blip { Embed = rel }, new A.Stretch(new A.FillRectangle())),
                new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
        { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" });
        var inline = new DW.Inline(
            new DW.Extent { Cx = cx, Cy = cy },
            new DW.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
            new DW.DocProperties { Id = (uint)id, Name = name },
            new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
            graphic)
        { DistanceFromTop = 0, DistanceFromBottom = 0, DistanceFromLeft = 0, DistanceFromRight = 0 };
        return new Paragraph(new ParagraphProperties(new Justification { Val = JustificationValues.Center }), new Run(new Drawing(inline)));
    }

    static void AddStyles(MainDocumentPart main)
    {
        var part = main.AddNewPart<StyleDefinitionsPart>();
        RunFonts Fonts() => new() { Ascii = BodyFont, HighAnsi = BodyFont, ComplexScript = HindiFont, EastAsia = BodyFont };
        Style Heading(string id, string name, int size, int outline, string color) => new(
            new StyleName { Val = name }, new BasedOn { Val = "Normal" }, new NextParagraphStyle { Val = "Normal" }, new PrimaryStyle(),
            new StyleParagraphProperties(new KeepNext(), new SpacingBetweenLines { Before = "240", After = "80" }, new OutlineLevel { Val = outline }),
            new StyleRunProperties(new Bold(), new BoldComplexScript(), new Color { Val = color },
                new FontSize { Val = size.ToString(CultureInfo.InvariantCulture) }, new FontSizeComplexScript { Val = size.ToString(CultureInfo.InvariantCulture) }))
        { Type = StyleValues.Paragraph, StyleId = id };

        part.Styles = new Styles(
            new DocDefaults(
                new RunPropertiesDefault(new RunPropertiesBaseStyle(Fonts(), new FontSize { Val = "22" }, new FontSizeComplexScript { Val = "22" },
                    new Languages { Val = "en-IN", Bidi = "hi-IN" })),
                new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(new SpacingBetweenLines { After = "120", Line = "276", LineRule = LineSpacingRuleValues.Auto }))),
            new Style(new StyleName { Val = "Normal" }, new PrimaryStyle()) { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true },
            new Style(new StyleName { Val = "Title" }, new BasedOn { Val = "Normal" }, new NextParagraphStyle { Val = "Normal" }, new PrimaryStyle(),
                new StyleParagraphProperties(new SpacingBetweenLines { After = "240" }),
                new StyleRunProperties(new Bold(), new BoldComplexScript(), new Color { Val = "1F232B" }, new FontSize { Val = "48" }, new FontSizeComplexScript { Val = "48" }))
            { Type = StyleValues.Paragraph, StyleId = "Title" },
            Heading("Heading1", "heading 1", 32, 0, "1F4E9A"),
            Heading("Heading2", "heading 2", 26, 1, "1F4E9A"),
            Heading("Heading3", "heading 3", 23, 2, "2E3440"),
            new Style(new StyleName { Val = "List Paragraph" }, new BasedOn { Val = "Normal" }, new PrimaryStyle(),
                new StyleParagraphProperties(new SpacingBetweenLines { After = "60" }, new Indentation { Left = "720" }, new ContextualSpacing()))
            { Type = StyleValues.Paragraph, StyleId = "ListParagraph" });
        part.Styles.Save();
    }

    static Numbering AddNumbering(MainDocumentPart main)
    {
        var part = main.AddNewPart<NumberingDefinitionsPart>();
        AbstractNum List(int id, NumberFormatValues format, string text) => new(
            new MultiLevelType { Val = MultiLevelValues.SingleLevel },
            new Level(new OpenXmlElement?[]
            {
                new StartNumberingValue { Val = 1 },
                new NumberingFormat { Val = format },
                new LevelText { Val = text },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(new Indentation { Left = "720", Hanging = "360" }),
                format == NumberFormatValues.Bullet ? new NumberingSymbolRunProperties(new RunFonts { Ascii = "Symbol", HighAnsi = "Symbol", Hint = FontTypeHintValues.Default }) : null,
            }.OfType<OpenXmlElement>())
            { LevelIndex = 0 })
        { AbstractNumberId = id };

        part.Numbering = new Numbering(
            List(BulletList, NumberFormatValues.Bullet, "\uF0B7"),
            List(NumberedList, NumberFormatValues.Decimal, "%1."),
            new NumberingInstance(new AbstractNumId { Val = BulletList }) { NumberID = BulletList },
            new NumberingInstance(new AbstractNumId { Val = NumberedList }) { NumberID = NumberedList });
        return part.Numbering;
    }
}
