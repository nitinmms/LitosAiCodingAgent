using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using A = DocumentFormat.OpenXml.Drawing;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>
/// Writes a PowerPoint deck with the Open XML SDK (MIT), 16:9. A title slide from the title and any text before the
/// first heading, then a slide per heading: text on the left and a chart, photo or table on the right when there are
/// both. Long text and long tables carry on to "(continued)" slides; notes blocks become speaker notes.
/// </summary>
public static class PptxMaker
{
    const long SlideWidth = 12192000, SlideHeight = 6858000, Edge = 457200; // 0.5 inch
    const int MaxLines = 9, MaxChars = 650, MaxTableRows = 10;
    const string Latin = "Calibri", Hindi = "Nirmala UI";

    /// <summary>One slide's content before it is laid out.</summary>
    internal sealed class SlidePlan
    {
        public string Title = "";
        public string? Subtitle;
        public bool IsTitleSlide;
        public List<(string Text, int Level, bool Numbered, int Number)> Lines = [];
        public DocBlock? Visual;
        public List<string> Notes = [];

        public int Chars => Lines.Sum(l => l.Text.Length);
    }

    public static int Write(DocumentSpec spec, Stream output)
    {
        var plans = Plan(spec);
        using var deck = PresentationDocument.Create(output, PresentationDocumentType.Presentation);
        var presentation = deck.AddPresentationPart();
        presentation.Presentation = new Presentation();
        var (master, layout) = AddMaster(presentation);
        var notesMaster = AddNotesMaster(presentation);
        deck.PackageProperties.Title = spec.Title ?? spec.FileName;
        deck.PackageProperties.Creator = "Litos";

        var ids = new SlideIdList();
        uint next = 256;
        var n = 0;
        foreach (var plan in plans)
        {
            var part = presentation.AddNewPart<SlidePart>($"rIdSlide{++n}");
            part.AddPart(layout);
            part.Slide = Slide(part, plan);
            if (plan.Notes.Count > 0)
            {
                var notes = part.AddNewPart<NotesSlidePart>();
                notes.AddPart(notesMaster);
                notes.AddPart(part);
                notes.NotesSlide = Notes(string.Join("\n", plan.Notes));
            }
            ids.Append(new SlideId { Id = next++, RelationshipId = presentation.GetIdOfPart(part) });
        }
        presentation.Presentation.Append(
            new SlideMasterIdList(new SlideMasterId { Id = 2147483648U, RelationshipId = presentation.GetIdOfPart(master) }),
            new NotesMasterIdList(new NotesMasterId { Id = presentation.GetIdOfPart(notesMaster) }),
            ids,
            new SlideSize { Cx = (int)SlideWidth, Cy = (int)SlideHeight },
            new NotesSize { Cx = 6858000, Cy = 9144000 },
            new DefaultTextStyle());
        presentation.Presentation.Save();
        return plans.Count;
    }

    // ---------- planning ----------

    internal static List<SlidePlan> Plan(DocumentSpec spec)
    {
        var slides = new List<SlidePlan>();
        var first = new SlidePlan { IsTitleSlide = true, Title = spec.Title ?? "" };
        slides.Add(first);
        SlidePlan current = first;
        var title = first.Title;

        SlidePlan Continue(string heading)
        {
            var slide = new SlidePlan { Title = heading };
            slides.Add(slide);
            return slide;
        }

        foreach (var block in spec.Blocks)
        {
            switch (block.Kind)
            {
                case BlockKind.Heading when current.IsTitleSlide && current.Title.Length == 0:
                    current.Title = block.Text;
                    break;
                case BlockKind.Heading:
                    title = block.Text;
                    current = Continue(title);
                    break;
                case BlockKind.PageBreak:
                    if (!current.IsTitleSlide || current.Title.Length > 0) current = Continue(Cont(title));
                    break;
                case BlockKind.Notes:
                    current.Notes.Add(block.Text);
                    break;
                case BlockKind.Paragraph when current.IsTitleSlide:
                    current.Subtitle = current.Subtitle is null ? block.Text : current.Subtitle + "\n" + block.Text;
                    break;
                case BlockKind.Paragraph or BlockKind.Bullets:
                {
                    var lines = block.Kind == BlockKind.Paragraph
                        ? block.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => (t, 0, false, 0)).ToList()
                        : block.Items.Select((t, i) => (t, 1, block.Numbered, i + 1)).ToList();
                    foreach (var line in lines)
                    {
                        if (current.IsTitleSlide || current.Lines.Count >= MaxLines || current.Chars + line.t.Length > MaxChars && current.Lines.Count > 0)
                            current = Continue(current.IsTitleSlide ? title : Cont(title));
                        current.Lines.Add(line);
                    }
                    break;
                }
                case BlockKind.Table when block.Rows.Count > MaxTableRows:
                    for (var at = 0; at < block.Rows.Count; at += MaxTableRows)
                    {
                        if (current.IsTitleSlide || current.Visual is not null || current.Lines.Count > 0) current = Continue(at == 0 ? title : Cont(title));
                        current.Visual = block with { Rows = [.. block.Rows.Skip(at).Take(MaxTableRows)] };
                    }
                    break;
                case BlockKind.Table or BlockKind.Chart or BlockKind.Image:
                    if (current.IsTitleSlide || current.Visual is not null) current = Continue(current.IsTitleSlide ? title : Cont(title));
                    current.Visual = block;
                    break;
            }
        }
        if (first.Title.Length == 0) first.Title = spec.FileName;
        return slides;
    }

    static string Cont(string title) => title.EndsWith("(continued)", StringComparison.Ordinal) ? title : (title.Length == 0 ? "" : title + " (continued)");

    // ---------- slides ----------

    static Slide Slide(SlidePart part, SlidePlan plan)
    {
        var tree = new ShapeTree(
            new NonVisualGroupShapeProperties(new NonVisualDrawingProperties { Id = 1U, Name = "" }, new NonVisualGroupShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
            new GroupShapeProperties(new A.TransformGroup()));
        uint id = 2;
        if (plan.IsTitleSlide)
        {
            tree.Append(TextBox(id++, "Title", Edge * 2, SlideHeight / 2 - 1300000, SlideWidth - Edge * 4, 1300000,
                [Paragraph(plan.Title, 4400, bold: true, color: "1F232B", centre: true)], anchorBottom: true));
            if (plan.Subtitle is { } sub)
                tree.Append(TextBox(id++, "Subtitle", Edge * 2, SlideHeight / 2 + 150000, SlideWidth - Edge * 4, 1500000,
                    [.. sub.Split('\n').Select(l => Paragraph(l, 2000, color: "4B5563", centre: true))]));
        }
        else
        {
            var top = Edge;
            if (plan.Title.Length > 0)
            {
                tree.Append(TextBox(id++, "Title", Edge, Edge, SlideWidth - 2 * Edge, 900000, [Paragraph(plan.Title, 3000, bold: true, color: "1F4E9A")], anchorBottom: true));
                top = Edge + 1000000;
            }
            var height = SlideHeight - top - Edge;
            var hasText = plan.Lines.Count > 0;
            var textWidth = plan.Visual is null ? SlideWidth - 2 * Edge : (SlideWidth - 3 * Edge) * 45 / 100;
            if (hasText)
            {
                var size = plan.Chars > 450 || plan.Lines.Count > 7 ? 1600 : plan.Visual is null ? 2200 : 1800;
                tree.Append(TextBox(id++, "Text", Edge, top, textWidth, height,
                    [.. plan.Lines.Select(l => Paragraph(l.Text, size, level: l.Level, numbered: l.Numbered, number: l.Number))]));
            }
            if (plan.Visual is { } visual)
            {
                var left = hasText ? Edge * 2 + textWidth : Edge;
                var width = SlideWidth - left - Edge;
                if (visual.Kind == BlockKind.Table) tree.Append(Table(id++, visual, left, top, width, height));
                else
                {
                    var image = visual.Kind == BlockKind.Chart ? ImageBytes.FromPng(ChartDrawer.Png(visual.Chart!), 1200, 750) : ImageBytes.Load(visual.ImagePath!);
                    tree.Append(Picture(part, id++, image, left, top, width, height));
                }
            }
        }
        return new Slide(new CommonSlideData(tree), new ColorMapOverride(new A.MasterColorMapping()));
    }

    static A.Paragraph Paragraph(string text, int size, bool bold = false, string color = "1F232B", bool centre = false, int level = 0, bool numbered = false, int number = 0)
    {
        var props = new A.ParagraphProperties(new A.SpaceAfter(new A.SpacingPoints { Val = 600 })) { Alignment = centre ? A.TextAlignmentTypeValues.Center : A.TextAlignmentTypeValues.Left };
        if (level > 0)
        {
            props.LeftMargin = 342900;
            props.Indent = -342900;
            props.Append(numbered
                ? new A.AutoNumberedBullet { Type = A.TextAutoNumberSchemeValues.ArabicPeriod, StartAt = number == 1 ? null : number }
                : new A.CharacterBullet { Char = "•" });
        }
        else props.Append(new A.NoBullet());
        var run = new A.Run(
            new A.RunProperties(new A.SolidFill(new A.RgbColorModelHex { Val = color }), new A.LatinFont { Typeface = Latin }, new A.ComplexScriptFont { Typeface = Hindi })
            { Language = "en-IN", FontSize = size, Bold = bold, Dirty = false },
            new A.Text(text));
        return new A.Paragraph(props, run);
    }

    static Shape TextBox(uint id, string name, long x, long y, long cx, long cy, IEnumerable<A.Paragraph> paragraphs, bool anchorBottom = false) => new(
        new NonVisualShapeProperties(new NonVisualDrawingProperties { Id = id, Name = name }, new NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }) { TextBox = true }, new ApplicationNonVisualDrawingProperties()),
        new ShapeProperties(new A.Transform2D(new A.Offset { X = x, Y = y }, new A.Extents { Cx = cx, Cy = cy }), new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }, new A.NoFill()),
        new TextBody(new OpenXmlElement[]
        {
            new A.BodyProperties(new A.NormalAutoFit()) { Wrap = A.TextWrappingValues.Square, Anchor = anchorBottom ? A.TextAnchoringTypeValues.Bottom : A.TextAnchoringTypeValues.Top },
            new A.ListStyle(),
        }.Concat(paragraphs)));

    static Picture Picture(SlidePart part, uint id, ImageBytes image, long x, long y, long maxWidth, long maxHeight)
    {
        var imagePart = part.AddImagePart(image.Png ? ImagePartType.Png : ImagePartType.Jpeg);
        using (var stream = new MemoryStream(image.Data)) imagePart.FeedData(stream);
        var scale = Math.Min((double)maxWidth / image.Width, (double)maxHeight / image.Height);
        long cx = (long)(image.Width * scale), cy = (long)(image.Height * scale);
        return new Picture(
            new NonVisualPictureProperties(new NonVisualDrawingProperties { Id = id, Name = "Picture " + id }, new NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true }), new ApplicationNonVisualDrawingProperties()),
            new BlipFill(new A.Blip { Embed = part.GetIdOfPart(imagePart) }, new A.Stretch(new A.FillRectangle())),
            new ShapeProperties(new A.Transform2D(new A.Offset { X = x + (maxWidth - cx) / 2, Y = y + (maxHeight - cy) / 2 }, new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
    }

    static GraphicFrame Table(uint id, DocBlock block, long x, long y, long width, long height)
    {
        var columns = Math.Max(1, Math.Max(block.Columns.Count, block.Rows.Select(r => r.Count).DefaultIfEmpty(0).Max()));
        var rows = block.Rows.Count + (block.Columns.Count > 0 ? 1 : 0);
        var rowHeight = Math.Min(480000L, height / Math.Max(1, rows));
        var size = rows > 8 || columns > 5 ? 1200 : 1400;
        var grid = new A.TableGrid();
        for (var c = 0; c < columns; c++) grid.Append(new A.GridColumn { Width = width / columns });
        var table = new A.Table(new A.TableProperties { FirstRow = block.Columns.Count > 0, BandRow = true }, grid);

        A.TableRow Row(IReadOnlyList<string> cells, bool header)
        {
            var row = new A.TableRow { Height = rowHeight };
            for (var c = 0; c < columns; c++)
            {
                var text = c < cells.Count ? cells[c] : "";
                var line = new A.LineReference();
                var cellProps = new A.TableCellProperties(
                    new A.LeftBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = "C8CDD5" })) { Width = 6350 },
                    new A.RightBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = "C8CDD5" })) { Width = 6350 },
                    new A.TopBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = "C8CDD5" })) { Width = 6350 },
                    new A.BottomBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = "C8CDD5" })) { Width = 6350 },
                    new A.SolidFill(new A.RgbColorModelHex { Val = header ? "EEF1F5" : "FFFFFF" }));
                row.Append(new A.TableCell(
                    new A.TextBody(new A.BodyProperties(), new A.ListStyle(), Paragraph(text, size, bold: header)),
                    cellProps));
            }
            return row;
        }

        if (block.Columns.Count > 0) table.Append(Row(block.Columns, true));
        foreach (var r in block.Rows) table.Append(Row([.. r.Select(c => c.Text)], false));
        return new GraphicFrame(
            new NonVisualGraphicFrameProperties(new NonVisualDrawingProperties { Id = id, Name = "Table " + id }, new NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }), new ApplicationNonVisualDrawingProperties()),
            new Transform(new A.Offset { X = x, Y = y }, new A.Extents { Cx = width, Cy = rowHeight * rows }),
            new A.Graphic(new A.GraphicData(table) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" }));
    }

    static NotesSlide Notes(string text) => new(
        new CommonSlideData(new ShapeTree(
            new NonVisualGroupShapeProperties(new NonVisualDrawingProperties { Id = 1U, Name = "" }, new NonVisualGroupShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
            new GroupShapeProperties(new A.TransformGroup()),
            new Shape(
                new NonVisualShapeProperties(new NonVisualDrawingProperties { Id = 2U, Name = "Notes" }, new NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                    new ApplicationNonVisualDrawingProperties(new PlaceholderShape { Type = PlaceholderValues.Body, Index = 1U })),
                new ShapeProperties(),
                new TextBody(new OpenXmlElement[] { new A.BodyProperties(), new A.ListStyle() }.Concat(text.Split('\n').Select(l => new A.Paragraph(new A.Run(new A.Text(l))))))))),
        new ColorMapOverride(new A.MasterColorMapping()));

    // ---------- the master, layout, notes master and theme every deck needs ----------

    static (SlideMasterPart, SlideLayoutPart) AddMaster(PresentationPart presentation)
    {
        var master = presentation.AddNewPart<SlideMasterPart>("rIdMaster");
        var layout = master.AddNewPart<SlideLayoutPart>("rIdLayout");
        layout.SlideLayout = new SlideLayout(new CommonSlideData(EmptyTree()) { Name = "Blank" }, new ColorMapOverride(new A.MasterColorMapping())) { Type = SlideLayoutValues.Blank };
        layout.AddPart(master);
        var theme = master.AddNewPart<ThemePart>("rIdTheme");
        theme.Theme = Theme();
        master.SlideMaster = new SlideMaster(
            new CommonSlideData(new Background(new BackgroundStyleReference(new A.SchemeColor { Val = A.SchemeColorValues.Background1 }) { Index = 1001U }), EmptyTree()),
            new ColorMap { Background1 = A.ColorSchemeIndexValues.Light1, Text1 = A.ColorSchemeIndexValues.Dark1, Background2 = A.ColorSchemeIndexValues.Light2, Text2 = A.ColorSchemeIndexValues.Dark2,
                Accent1 = A.ColorSchemeIndexValues.Accent1, Accent2 = A.ColorSchemeIndexValues.Accent2, Accent3 = A.ColorSchemeIndexValues.Accent3, Accent4 = A.ColorSchemeIndexValues.Accent4,
                Accent5 = A.ColorSchemeIndexValues.Accent5, Accent6 = A.ColorSchemeIndexValues.Accent6, Hyperlink = A.ColorSchemeIndexValues.Hyperlink, FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink },
            new SlideLayoutIdList(new SlideLayoutId { Id = 2147483649U, RelationshipId = "rIdLayout" }),
            new TextStyles(new TitleStyle(), new BodyStyle(), new OtherStyle()));
        return (master, layout);
    }

    static NotesMasterPart AddNotesMaster(PresentationPart presentation)
    {
        var notes = presentation.AddNewPart<NotesMasterPart>("rIdNotesMaster");
        var theme = notes.AddNewPart<ThemePart>("rIdNotesTheme");
        theme.Theme = Theme();
        notes.NotesMaster = new NotesMaster(
            new CommonSlideData(EmptyTree()),
            new ColorMap { Background1 = A.ColorSchemeIndexValues.Light1, Text1 = A.ColorSchemeIndexValues.Dark1, Background2 = A.ColorSchemeIndexValues.Light2, Text2 = A.ColorSchemeIndexValues.Dark2,
                Accent1 = A.ColorSchemeIndexValues.Accent1, Accent2 = A.ColorSchemeIndexValues.Accent2, Accent3 = A.ColorSchemeIndexValues.Accent3, Accent4 = A.ColorSchemeIndexValues.Accent4,
                Accent5 = A.ColorSchemeIndexValues.Accent5, Accent6 = A.ColorSchemeIndexValues.Accent6, Hyperlink = A.ColorSchemeIndexValues.Hyperlink, FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink });
        return notes;
    }

    static ShapeTree EmptyTree() => new(
        new NonVisualGroupShapeProperties(new NonVisualDrawingProperties { Id = 1U, Name = "" }, new NonVisualGroupShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
        new GroupShapeProperties(new A.TransformGroup()));

    static A.Theme Theme()
    {
        static A.SolidFill Scheme(A.SchemeColorValues v) => new(new A.SchemeColor { Val = v });
        static A.Outline Line(int w) => new(Scheme(A.SchemeColorValues.PhColor)) { Width = w, CapType = A.LineCapValues.Flat, CompoundLineType = A.CompoundLineValues.Single, Alignment = A.PenAlignmentValues.Center };
        static A.EffectStyle Effect() => new(new A.EffectList());
        static A.Color2Type Hex<T>(string hex) where T : A.Color2Type, new() => new T { RgbColorModelHex = new A.RgbColorModelHex { Val = hex } };
        static OpenXmlElement[] Faces() => [new A.LatinFont { Typeface = Latin }, new A.EastAsianFont { Typeface = "" }, new A.ComplexScriptFont { Typeface = Hindi }];

        return new A.Theme(new A.ThemeElements(
            new A.ColorScheme(
                new A.Dark1Color(new A.SystemColor { Val = A.SystemColorValues.WindowText, LastColor = "000000" }),
                new A.Light1Color(new A.SystemColor { Val = A.SystemColorValues.Window, LastColor = "FFFFFF" }),
                Hex<A.Dark2Color>("1F232B"), Hex<A.Light2Color>("EEF1F5"),
                Hex<A.Accent1Color>("2E6FD8"), Hex<A.Accent2Color>("E87A24"), Hex<A.Accent3Color>("2AA16B"),
                Hex<A.Accent4Color>("C93C4B"), Hex<A.Accent5Color>("7B5CD6"), Hex<A.Accent6Color>("1FA6B8"),
                Hex<A.Hyperlink>("2E6FD8"), Hex<A.FollowedHyperlinkColor>("7B5CD6"))
            { Name = "Litos" },
            new A.FontScheme(new A.MajorFont(Faces()), new A.MinorFont(Faces())) { Name = "Litos" },
            new A.FormatScheme(
                new A.FillStyleList(Scheme(A.SchemeColorValues.PhColor), Scheme(A.SchemeColorValues.PhColor), Scheme(A.SchemeColorValues.PhColor)),
                new A.LineStyleList(Line(9525), Line(25400), Line(38100)),
                new A.EffectStyleList(Effect(), Effect(), Effect()),
                new A.BackgroundFillStyleList(Scheme(A.SchemeColorValues.PhColor), Scheme(A.SchemeColorValues.PhColor), Scheme(A.SchemeColorValues.PhColor)))
            { Name = "Litos" }))
        { Name = "Litos" };
    }
}
