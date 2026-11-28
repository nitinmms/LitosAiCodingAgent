using DocumentFormat.OpenXml.Packaging;
using Litos.Office.Data;
using Litos.Office.Pptx;
using Litos.Office.Reports;
using static Litos.Office.Tests.PptxFixtures;
using A = DocumentFormat.OpenXml.Drawing;

namespace Litos.Office.Tests;

/// <summary>The deck gate (PowerPoint design §2): plain .pptx only, no charts (decision 1), nothing
/// embedded or linked, no text colliding with placeholders.</summary>
public class PresentationGateTests
{
    private static GateResult Check(byte[] bytes, string name = "review.pptx", OfficeLimits? limits = null) =>
        PresentationGate.Check(bytes, name, limits);

    private static void AssertRefused(GateResult result, string code)
    {
        Assert.False(result.Ok);
        var error = Assert.Single(result.Findings, f => f.Severity == FindingSeverity.Error);
        Assert.Equal(code, error.Code);
        Assert.Contains("review.pptx", error.Message);
    }

    [Fact]
    public void TheFixtures_AreValidDecks()
    {
        foreach (var bytes in new[] { Clean(), SalesDeck().Build() })
        {
            using var deck = PresentationDocument.Open(new MemoryStream(bytes), false);
            Assert.Empty(new DocumentFormat.OpenXml.Validation.OpenXmlValidator().Validate(deck));
        }
    }

    [Fact]
    public void ACleanDeck_Passes()
    {
        var result = Check(SalesDeck().Raw(SlideNumberBox).Build());

        Assert.True(result.Ok, result.FirstError);
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData("review.pptm")]
    [InlineData("review.ppt")]
    [InlineData("review.potx")]
    [InlineData("review.ppsx")]
    [InlineData("review.docx")]
    public void AnythingButPptx_IsRefusedByExtension(string name)
    {
        Assert.Equal("not_pptx", Check(Clean(), name).Findings[0].Code);
    }

    [Fact]
    public void TheSizeAndOleAndZipChecks_ApplyAsForTheOtherGates()
    {
        AssertRefused(Check(Clean(), limits: new OfficeLimits(MaxFileBytes: 100)), "too_large");
        AssertRefused(Check([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0]), "encrypted_or_legacy");
        AssertRefused(Check("not a zip"u8.ToArray()), "not_a_presentation");
        AssertRefused(Check(DocxFixtures.Clean()), "not_a_presentation");
        AssertRefused(Check(Clean(), limits: new OfficeLimits(MaxUncompressedBytes: 500)), "expands_too_far");
        AssertRefused(Check(Clean(), limits: new OfficeLimits(MaxZipEntries: 3)), "too_many_parts");
    }

    [Fact]
    public void MacrosAreRefused_ByPartAndByContentType()
    {
        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "ppt/vbaProject.bin", "x")), "macros");
        AssertRefused(Check(new PptxBuilder { MainContentType = "application/vnd.ms-powerpoint.presentation.macroEnabled.main+xml" }.Text(["x"]).Build()), "macros");
    }

    [Theory]
    [InlineData("application/vnd.openxmlformats-officedocument.presentationml.template.main+xml")]
    [InlineData("application/vnd.openxmlformats-officedocument.presentationml.slideshow.main+xml")]
    public void ATemplateOrShowRenamedPptx_IsRefused(string type)
    {
        AssertRefused(Check(new PptxBuilder { MainContentType = type }.Text(["x"]).Build()), "not_pptx");
    }

    [Fact]
    public void AChart_IsRefused_ByItsFrame_OrByItsPart()
    {
        AssertRefused(Check(SalesDeck().Raw(ChartFrame).Build()), "charts");
        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "ppt/charts/chart1.xml", "<x/>")), "charts");
        // A chart's own workbook is in ppt/embeddings: the chart is still what the user hears about.
        AssertRefused(Check(XlsxFixtures.WithEntries(Clean(), ("ppt/charts/chart1.xml", "<x/>"u8.ToArray()), ("ppt/embeddings/Book1.xlsx", XlsxFixtures.Clean()))), "charts");
    }

    [Fact]
    public void AChartInALayout_IsRefused()
    {
        var layout = XlsxFixtures.EntryText(Clean(), "ppt/slideLayouts/slideLayout1.xml")
            .Replace("<p:grpSpPr/>", "<p:grpSpPr/>" + ChartFrame.Replace("{id}", "9", StringComparison.Ordinal), StringComparison.Ordinal);

        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "ppt/slideLayouts/slideLayout1.xml", layout)), "charts");
    }

    [Fact]
    public void EmbeddedAndOleObjects_AreRefused()
    {
        AssertRefused(Check(SalesDeck().Raw(OleFrame).Build()), "embedded_objects");
        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "ppt/embeddings/oleObject1.bin", "x")), "embedded_objects");
        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "ppt/activeX/activeX1.xml", "<x/>")), "embedded_objects");
    }

    [Fact]
    public void ALinkedPicture_IsRefused()
    {
        AssertRefused(Check(new PptxBuilder { LinkedImage = "http://example.com/logo.png" }.Text(["x"]).Build()), "external_links");
    }

    [Fact]
    public void SmartArtAndComments_PassWithAWarning()
    {
        var smartArt = Check(SalesDeck().Raw(SmartArtFrame).Build());
        var comments = Check(XlsxFixtures.WithEntry(Clean(), "ppt/comments/comment1.xml", "<x/>"));

        Assert.True(smartArt.Ok);
        Assert.Equal("smartart", Assert.Single(smartArt.Findings).Code);
        Assert.True(comments.Ok);
        Assert.Equal("comments", Assert.Single(comments.Findings).Code);
    }

    [Fact]
    public void PlaceholderBraces_AreRefused_EvenSplitOverRuns()
    {
        AssertRefused(Check(New().Text(["Total {{x}}"]).Build()), "placeholder_text");
        AssertRefused(Check(New().Text(["Total {", "{x"]).Build()), "placeholder_text");
        AssertRefused(Check(New().Table(["Region"], ["}}"]).Build()), "placeholder_text");
        Assert.True(Check(New().Text(["a { b"], ["{"]).Build()).Ok);
    }

    [Fact]
    public void TooManySlides_IsRefused()
    {
        var builder = New();
        for (var i = 0; i < 4; i++)
            builder.Slide().Text([$"slide {i}"]);

        Assert.True(Check(builder.Build(), limits: new OfficeLimits(MaxSlides: 4)).Ok);
        AssertRefused(Check(builder.Slide().Build(), limits: new OfficeLimits(MaxSlides: 4)), "too_large");
    }

    [Fact]
    public void ADtdInASlide_IsRefusedAsDamaged()
    {
        const string hostile = "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"aaaa\">]><p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>";

        AssertRefused(Check(XlsxFixtures.WithEntry(Clean(), "ppt/slides/slide1.xml", hostile)), "not_a_presentation");
    }
}

/// <summary>DrawingML text (PowerPoint design §3 PptText), mirroring the WordText tests.</summary>
public class PptTextTests
{
    private static A.Paragraph Parse(string paragraphXml)
    {
        var body = new A.TextBody($"<a:txBody xmlns:a=\"{PptxBuilder.A}\"><a:bodyPr/><a:lstStyle/>{paragraphXml}</a:txBody>");
        return body.GetFirstChild<A.Paragraph>()!;
    }

    private static A.Paragraph SlideNumberParagraph()
    {
        var shape = SlideNumberBox.Replace("{id}", "5", StringComparison.Ordinal);
        var start = shape.IndexOf("<a:p>", StringComparison.Ordinal);
        return Parse(shape[start..(shape.IndexOf("</a:p>", StringComparison.Ordinal) + 6)]);
    }

    [Fact]
    public void Fields_AreLeftOut_AndBreaksAreNewlines()
    {
        Assert.Equal("Slide  of the review\nConfidential", PptText.TextOf(SlideNumberParagraph()));
    }

    [Fact]
    public void ReplaceSpan_AcrossRuns_KeepsTheFirstRunsFormatting()
    {
        var paragraph = Parse(PptxBuilder.Paragraph(["Sales ₹1,2", "**50.00**", " today"]));

        PptText.ReplaceSpan(paragraph, 6, 9, "{{f1}}");

        Assert.Equal("Sales {{f1}} today", PptText.TextOf(paragraph));
        Assert.Equal(["Sales {{f1}}", " today"], paragraph.Elements<A.Run>().Select(r => r.Text!.Text));
        Assert.Null(paragraph.Elements<A.Run>().First().RunProperties!.Bold);
    }

    [Fact]
    public void ReplaceSpan_RefusesABreak_OrAFieldsText()
    {
        var paragraph = SlideNumberParagraph();

        Assert.Throws<ArgumentException>(() => PptText.ReplaceSpan(paragraph, 18, 4, "x"));
        Assert.Throws<ArgumentException>(() => PptText.ReplaceSpan(paragraph, 0, 0, "x"));
    }

    [Fact]
    public void SetText_TurnsALineBreakIntoABreakAndARunWithTheSameFormat()
    {
        var paragraph = Parse(PptxBuilder.Paragraph(["**North**"]));

        PptText.SetText(paragraph.Elements<A.Run>().Single().Text!, "North\nRegion");

        Assert.Equal("North\nRegion", PptText.TextOf(paragraph));
        Assert.All(paragraph.Elements<A.Run>(), r => Assert.True(r.RunProperties!.Bold!.Value));
        Assert.Single(paragraph.Elements<A.Break>());
    }

    [Fact]
    public void SetCellText_KeepsOneRun_InTheFirstParagraph()
    {
        var cell = new A.TableCell($"<a:tc xmlns:a=\"{PptxBuilder.A}\"><a:txBody><a:bodyPr/><a:lstStyle/>{PptxBuilder.Paragraph(["**Nor**", "th"])}{PptxBuilder.Paragraph(["two"])}</a:txBody><a:tcPr/></a:tc>");

        PptText.SetCellText(cell, "{{c0}}");

        var paragraph = Assert.Single(cell.TextBody!.Elements<A.Paragraph>());
        var run = Assert.Single(paragraph.Elements<A.Run>());
        Assert.Equal("{{c0}}", run.Text!.Text);
        Assert.True(run.RunProperties!.Bold!.Value);
    }

    [Fact]
    public void SetCellText_OnAnEmptyCell_AddsARunLikeTheEndMark()
    {
        var cell = new A.TableCell($"<a:tc xmlns:a=\"{PptxBuilder.A}\"><a:txBody><a:bodyPr/><a:lstStyle/><a:p><a:endParaRPr lang=\"en-US\" sz=\"1400\"/></a:p></a:txBody><a:tcPr/></a:tc>");

        PptText.SetCellText(cell, "5");

        var paragraph = cell.TextBody!.Elements<A.Paragraph>().Single();
        Assert.Equal("5", PptText.TextOf(paragraph));
        Assert.Equal(1400, paragraph.Elements<A.Run>().Single().RunProperties!.FontSize!.Value);
        Assert.IsType<A.EndParagraphRunProperties>(paragraph.LastChild);
    }
}

/// <summary>A deck read into tables and text (PowerPoint design §3 PptReader).</summary>
public class PptReaderTests
{
    private static LoadedReport Read(PptxBuilder builder) => PptReader.Read(builder.Build(), "Review.pptx");

    [Fact]
    public void TheSalesDeck_HasItsTableTyped_AndItsTextPerSlide()
    {
        var report = Read(SalesDeck());

        var table = Assert.Single(report.Tables);
        Assert.Null(table.Problem);
        Assert.True(table.HasTotalRow);
        Assert.Equal(["Region", "Total Sales"], table.Table.ColumnNames);
        Assert.Equal(CellValue.OfNumber(400m), table.Table.Rows[0][1]);
        Assert.Equal(new NumberFormat(2, Grouping.Indian, "₹"), table.Formats[1].Number);
        Assert.Contains(report.Texts, t => t.Part == "/ppt/slides/slide2.xml" && t.Text == "Regional sales: November 2026" && t.Table is null);
        Assert.Contains(report.Texts, t => t.Part == "/ppt/slides/slide2.xml" && t.Text == "Completed sales came to ₹600.00 across 2 regions.");
        Assert.Contains(report.Texts, t => t.Part == "/ppt/slides/slide3.xml" && t.Text == "₹400.00" && t.Table == 0);
    }

    [Fact]
    public void TablesAcrossSlides_AreNumberedInTheOrderTheDeckShowsThem()
    {
        var bytes = New().Slide().Table(["A"], ["1"]).Slide().Table(["B"], ["2"]).Table(["C"], ["3"]).Build();
        // Show slide 2 first: swap the two slide ids' order in the list.
        var presentation = XlsxFixtures.EntryText(bytes, "ppt/presentation.xml")
            .Replace("<p:sldId id=\"256\" r:id=\"rIdS1\"/><p:sldId id=\"257\" r:id=\"rIdS2\"/>", "<p:sldId id=\"257\" r:id=\"rIdS2\"/><p:sldId id=\"256\" r:id=\"rIdS1\"/>", StringComparison.Ordinal);

        var report = PptReader.Read(XlsxFixtures.WithEntry(bytes, "ppt/presentation.xml", presentation), "Review.pptx");

        Assert.Equal(["B", "C", "A"], report.Tables.Select(t => t.Table.ColumnNames.Single()));
        Assert.Equal([0, 1, 2], report.Tables.Select(t => t.Index));
        Assert.Equal(2, report.Texts.Single(t => t.Text == "1").Table);
    }

    [Fact]
    public void AFieldsText_IsNotReadAsText()
    {
        var report = Read(SalesDeck().Raw(SlideNumberBox));

        Assert.DoesNotContain(report.Texts, t => t.Text.Contains('3') && t.Text.Contains("Slide", StringComparison.Ordinal));
        Assert.Contains(report.Texts, t => t.Text == "Slide  of the review\nConfidential");
    }

    [Fact]
    public void MergedCells_MakeATableUnusable()
    {
        var merged = PptxBuilder.Row(["Region", "Sales"]) + PptxBuilder.Row(["East", "5"]).Replace("<a:tc>", "<a:tc gridSpan=\"2\">", StringComparison.Ordinal);

        var report = Read(New().RawTable(1371600, merged, 2, 2));

        Assert.Contains("merged cells", report.Tables[0].Problem);
    }

    [Fact]
    public void ChoosingTheDataTable_WorksAcrossSlides()
    {
        var report = Read(New().Slide().Table(["Prepared by"], ["Ops"]).Slide().Table(["Region", "Total Sales"], ["North", "5"]));

        var (table, blocker) = ReportTables.ChooseDataTable(report, ["Region", "Amount", "Status"]);

        Assert.Null(blocker);
        Assert.Equal(1, table!.Index);
    }

    [Fact]
    public void ARefusedDeck_Throws_WithTheGatesCode()
    {
        var ex = Assert.Throws<OfficeFileException>(() => PptReader.Read(SalesDeck().Raw(ChartFrame).Build(), "Review.pptx"));

        Assert.Equal("charts", ex.Code);
    }
}
