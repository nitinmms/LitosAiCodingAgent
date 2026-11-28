using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Data;
using Litos.Office.Word;
using static Litos.Office.Tests.DocxFixtures;
using NumberFormat = Litos.Office.Data.NumberFormat;
using Table = DocumentFormat.OpenXml.Wordprocessing.Table;
using Litos.Office.Reports;

namespace Litos.Office.Tests;

/// <summary>
/// A Word report read into tables and text (Word design §3 WordReader): typed only through
/// TextValues, the totals row last, field text left out, and every table that can't be the data
/// table saying why.
/// </summary>
public class WordReaderTests
{
    private static LoadedReport Read(DocxBuilder builder, OfficeLimits? limits = null) =>
        WordReader.Read(builder.Build(), "Sales Report.docx", limits);

    private static DocxBuilder SalesReport() => New()
        .P("Monthly sales for ", "November 2026")
        .Table(["Region", "Total Sales"], ["East", "₹1,250.00"], ["North", "₹12,34,567.00"], ["Total", "₹12,35,817.00"])
        .P("Completed orders: 3");

    [Fact]
    public void ATable_IsReadWithTypedColumns_AndItsTotalsRowLast()
    {
        var report = Read(SalesReport());

        var table = Assert.Single(report.Tables);
        Assert.Null(table.Problem);
        Assert.True(table.HasTotalRow);
        Assert.Equal(1, table.FirstDataRow);
        Assert.Equal(["Region", "Total Sales"], table.Table.ColumnNames);
        Assert.Equal(3, table.Table.Rows.Count);
        Assert.Equal(CellValue.OfNumber(1234567.00m), table.Table.Rows[1][1]);
        Assert.Equal(CellValue.OfText("Total"), table.Table.Rows[2][0]);
        Assert.Equal(CellValue.OfNumber(1235817m), table.Table.Rows[2][1]);
        Assert.Equal(new NumberFormat(2, Grouping.Indian, "₹"), table.Formats[1].Number);
        Assert.Equal(ColumnFormat.Text, table.Formats[0]);
    }

    [Fact]
    public void DateColumns_AreTypedWhenEveryCellUsesOnePattern()
    {
        var report = Read(New().Table(["Site", "Inspected"], ["Pune", "05 Nov 2026"], ["Agra", "12 Nov 2026"]));

        var table = report.Tables[0];
        Assert.Equal("dd MMM yyyy", table.Formats[1].Date!.Pattern);
        Assert.Equal(CellValue.OfDate(new DateTime(2026, 11, 12)), table.Table.Rows[1][1]);
    }

    [Theory]
    [InlineData("12", "12.5")]          // decimals disagree
    [InlineData("1,234,567", "12,34,567")] // groupings disagree
    [InlineData("12", "n/a")]            // not all numbers
    [InlineData("05 Nov 2026", "2026-11-12")] // two date patterns
    [InlineData("007", "008")]           // identifiers
    public void AColumnWithoutOneExactFormat_StaysText(string first, string second)
    {
        var report = Read(New().Table(["Site", "Value"], ["Pune", first], ["Agra", second]));

        Assert.Equal(ColumnFormat.Text, report.Tables[0].Formats[1]);
        Assert.Equal(CellValue.OfText(first), report.Tables[0].Table.Rows[0][1]);
    }

    [Fact]
    public void EmptyCellsInANumberColumn_AreEmpty_AndEmptyRowsAreSkipped()
    {
        var report = Read(New().Table(["Site", "Faults"], ["", ""], ["Pune", "3"], ["", ""], ["Agra", ""]));

        var table = report.Tables[0];
        Assert.Equal(2, table.FirstDataRow);
        Assert.Equal(2, table.Table.Rows.Count);
        Assert.True(table.Table.Rows[1][1].IsEmpty);
        Assert.NotNull(table.Formats[1].Number);
    }

    [Fact]
    public void TextSplitOverRuns_IsOneCellValue()
    {
        var cell = new TableCell(new Paragraph(R("₹1,2"), R("50"), R(".00", bold: true)));
        var table = new Table(new TableRow(new TableCell(Para("Region")), new TableCell(Para("Sales"))),
            new TableRow(new TableCell(Para("East")), cell));

        var report = Read(New().Add(table));

        Assert.Equal(CellValue.OfNumber(1250m), report.Tables[0].Table.Rows[0][1]);
    }

    [Theory]
    [MemberData(nameof(UnusableTables))]
    public void ATableThatCantBeTheDataTable_SaysWhy(Table table, string reason)
    {
        var report = Read(New().Add(table));

        Assert.Contains(reason, report.Tables[0].Problem);
    }

    public static TheoryData<Table, string> UnusableTables()
    {
        var merged = Table(["Region", "Sales"], ["East", "5"]);
        merged.Elements<TableRow>().Last().Elements<TableCell>().First().PrependChild(new TableCellProperties(new GridSpan { Val = 2 }));
        var nested = Table(["Region", "Sales"], ["East", "5"]);
        nested.Elements<TableRow>().Last().Elements<TableCell>().First().Append(Table(["a"], ["b"]));
        return new TheoryData<Table, string>
        {
            { Table(["Region", ""], ["East", "5"]), "no heading" },
            { Table(["Region", "Region"], ["East", "5"]), "same heading" },
            { Table(["Region", "Sales"], ["East"]), "has 1 cells" },
            { merged, "merged cells" },
            { nested, "table inside a cell" },
        };
    }

    [Fact]
    public void TooManyRows_MakesTheTableUnusable()
    {
        var report = Read(New().Table(["A"], ["1"], ["2"], ["3"]), new OfficeLimits(MaxTableRows: 2));

        Assert.Contains("more than 2 rows", report.Tables[0].Problem);
    }

    [Fact]
    public void NestedTables_AreNotCountedAsTopLevelTables()
    {
        var outer = Table(["Region", "Sales"], ["East", "5"]);
        var cell = outer.Elements<TableRow>().Last().Elements<TableCell>().First();
        cell.Append(Table(["x"], ["y"]));

        var report = Read(New().Add(outer).Table(["Site"], ["Pune"]));

        Assert.Equal(2, report.Tables.Count);
        Assert.Equal(["Site"], report.Tables[1].Table.ColumnNames);
    }

    [Fact]
    public void Texts_CoverBodyTablesHeadersAndFooters_WithTheirTable()
    {
        var report = Read(SalesReport().Header(Para("Acme ", "Ltd")).Footer(Para("Prepared by Ops")));

        Assert.Contains(report.Texts, t => t.Part == WordReader.BodyPart && t.Text == "Monthly sales for November 2026" && t.Table is null);
        Assert.Contains(report.Texts, t => t.Text == "₹12,34,567.00" && t.Table == 0);
        Assert.Contains(report.Texts, t => t.Part.StartsWith("/word/header", StringComparison.Ordinal) && t.Text == "Acme Ltd");
        Assert.Contains(report.Texts, t => t.Part.StartsWith("/word/footer", StringComparison.Ordinal) && t.Text == "Prepared by Ops");
        Assert.DoesNotContain(report.Texts, t => t.Text.Trim().Length == 0);
    }

    [Fact]
    public void TextSpans_AddressParagraphsInDocumentOrder()
    {
        var report = Read(New().P("first").P("").P("third"));

        Assert.Equal([0, 2], report.Texts.Select(t => t.Paragraph));
    }

    [Fact]
    public void FieldInstructionsAndResults_AreNotText()
    {
        var footer = new Paragraph(
            R("Page "),
            new Run(new FieldChar { FieldCharType = FieldCharValues.Begin }),
            new Run(new FieldCode(" PAGE ") { Space = SpaceProcessingModeValues.Preserve }),
            new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }),
            R("7"),
            new Run(new FieldChar { FieldCharType = FieldCharValues.End }),
            R(" of "),
            new SimpleField(R("9")) { Instruction = " NUMPAGES " });

        var report = Read(New().P("x").Footer(footer));

        Assert.Contains(report.Texts, t => t.Text == "Page  of ");
    }

    [Fact]
    public void TabsAndBreaks_AreWhitespace()
    {
        var paragraph = new Paragraph(new Run(new Text("Total:"), new TabChar(), new Text("5"), new Break(), new Text("units")));

        var report = Read(New().Add(paragraph));

        Assert.Equal("Total:\t5\nunits", Assert.Single(report.Texts).Text);
    }

    [Fact]
    public void ARefusedDocument_Throws_WithTheGatesCode()
    {
        var ex = Assert.Throws<OfficeFileException>(() => WordReader.Read(New().Add(TrackedInsert()).Build(), "Sales Report.docx"));

        Assert.Equal("tracked_changes", ex.Code);
        Assert.Contains("Sales Report.docx", ex.Message);
    }

    [Fact]
    public void GateWarnings_AreKept()
    {
        var report = WordReader.Read(new DocxBuilder { Comments = true }.P("x").Build(), "a.docx");

        Assert.Equal("comments", Assert.Single(report.Findings).Code);
    }

    [Fact]
    public void ChooseDataTable_PicksTheTableNamingTheMostSourceColumns()
    {
        var report = Read(New()
            .Table(["Prepared by", "Date"], ["Ops", "x"])
            .Table(["region", "Total Sales"], ["East", "5"])
            .Table(["Region", "Status", "Notes"], ["East", "Completed", "-"]));

        var (table, blocker) = ReportTables.ChooseDataTable(report, ["Region", "Amount", "Status"]);

        Assert.Null(blocker);
        Assert.Equal(2, table!.Index);
    }

    [Fact]
    public void ChooseDataTable_RefusesATie()
    {
        var report = Read(New().Table(["Region", "Sales"], ["East", "5"]).Table(["Region", "Count"], ["East", "1"]));

        var (table, blocker) = ReportTables.ChooseDataTable(report, ["Region", "Amount"]);

        Assert.Null(table);
        Assert.Contains("Tables 1 and 2", blocker);
    }

    [Fact]
    public void ChooseDataTable_ExplainsWhenNothingMatches_IncludingUnusableTables()
    {
        var merged = Table(["Region", "Sales"], ["East", "5"]);
        merged.Elements<TableRow>().Last().Elements<TableCell>().First().PrependChild(new TableCellProperties(new VerticalMerge()));
        var report = Read(New().Table(["Site"], ["Pune"]).Add(merged));

        var (table, blocker) = ReportTables.ChooseDataTable(report, ["Region", "Amount"]);

        Assert.Null(table);
        Assert.Contains("No table in Sales Report.docx", blocker);
        Assert.Contains("Table 2 couldn't be read: it has merged cells", blocker);
    }

    [Fact]
    public void ChooseDataTable_ExplainsAReportWithNoTable()
    {
        var (_, blocker) = ReportTables.ChooseDataTable(Read(New().P("Just text")), ["Region"]);

        Assert.Contains("has no table", blocker);
        Assert.Contains("aren't supported yet", blocker);
    }
}
