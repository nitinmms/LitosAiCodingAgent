using ClosedXML.Excel;
using Litos.Office.Excel;

namespace Litos.Office.Tests;

/// <summary>
/// Step 11 hardening on the Office side: the template is the only thing kept from the user's
/// example, so nothing in it may carry more than formatting — no hyperlinks, comments, names,
/// validation lists, formulas or cell text below the header.
/// </summary>
public class HardeningTests
{
    private static byte[] DecoratedExample() => XlsxFixtures.Build(w =>
    {
        var s = w.AddWorksheet("Summary");
        s.Cell(1, 1).Value = "Region";
        s.Cell(1, 2).Value = "Total Sales";
        s.Cell(1, 1).SetHyperlink(new XLHyperlink(new Uri("https://example.invalid/track")));
        s.Cell(1, 2).CreateComment().AddText("Prepared by finance — confidential note");
        s.Cell(2, 1).Value = "North";
        s.Cell(2, 2).Value = 400m;
        s.Cell(3, 1).Value = "South";
        s.Cell(3, 2).Value = 200m;
        s.Cell(4, 1).Value = "Grand Total";
        s.Cell(4, 2).FormulaA1 = "SUM(B2:B3)";
        s.Range("A2:A3").CreateDataValidation().List("\"North,South\"");
        w.DefinedNames.Add("SecretRange", s.Range("B2:B3"));
        s.Row(4).Style.Font.Bold = true;
    });

    [Fact]
    public void TheTemplate_KeepsNoLinksCommentsNamesValidationOrFormulas()
    {
        var example = DecoratedExample();
        var style = ExcelReader.Read(example, "Final.xlsx").Style;

        var (template, _) = TemplateExtractor.Extract(example, style);

        using var workbook = new XLWorkbook(new MemoryStream(template));
        var sheet = Assert.Single(workbook.Worksheets);
        Assert.Empty(sheet.Hyperlinks);
        Assert.DoesNotContain(sheet.CellsUsed(XLCellsUsedOptions.All), c => c.HasComment || c.HasFormula || c.HasHyperlink);
        Assert.Empty(workbook.DefinedNames);
        Assert.Empty(sheet.DefinedNames);
        Assert.Empty(sheet.DataValidations);
        Assert.Equal(["Region", "Total Sales"], sheet.CellsUsed(XLCellsUsedOptions.Contents).Select(c => c.GetText()));
        Assert.True(WorkbookGate.Check(template, "template.xlsx").Ok);
    }
}
