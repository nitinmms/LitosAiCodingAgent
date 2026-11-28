using ClosedXML.Excel;
using Litos.Agent.Providers;
using Litos.Agent.Streaming;
using Litos.Gui.Buzzies.Learning;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>Workbooks for the Gui-side learning tests (the Office tests have their own).</summary>
internal static class LearningFiles
{
    public static byte[] Sheet(string name, string[] headers, params object?[][] rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet(name);
        for (var c = 0; c < headers.Length; c++)
            sheet.Cell(1, c + 1).Value = headers[c];
        for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < rows[r].Length; c++)
                switch (rows[r][c])
                {
                    case string s: sheet.Cell(r + 2, c + 1).Value = s; break;
                    case decimal d: sheet.Cell(r + 2, c + 1).Value = d; break;
                    case null: break;
                }
        sheet.Row(1).Style.Font.Bold = true;
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public static LoadedInput SalesRaw() => LoadedInput.FromBytes("Sales_Raw.xlsx", Sheet("Sales", ["Region", "Amount", "Status"],
        ["North", 100m, "Completed"], ["South", 200m, "Completed"], ["North", 50m, "Cancelled"], ["North", 300m, "Completed"]));

    public static LoadedInput SalesFinal() => LoadedInput.FromBytes("Sales_Final.xlsx", Sheet("Summary", ["Region", "Total Sales"],
        ["North", 400m], ["South", 200m], ["Grand Total", 600m]));

    /// <summary>The spec's completed example as a Word report: a month, the grand total and the
    /// number of regions in the text, and the data table with its totals row.</summary>
    public static LoadedInput SalesReport(string? extraParagraph = null, string[][]? table = null) =>
        LoadedInput.FromBytes("Sales Report.docx", Docx(
            ["Regional sales: November 2026", "Completed sales came to ₹600.00 across 2 regions.", .. extraParagraph is null ? Array.Empty<string>() : [extraParagraph]],
            table ?? [["Region", "Total Sales"], ["North", "₹400.00"], ["South", "₹200.00"], ["Grand Total", "₹600.00"]]));

    public static byte[] Docx(string[] paragraphs, string[][] table)
    {
        using var stream = new MemoryStream();
        using (var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(stream, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            static W.Paragraph Para(string text) => new(new W.Run(new W.Text(text) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve }));
            var body = new W.Body(paragraphs.Select(Para));
            body.Append(new W.Table(
                [new W.TableProperties(new W.TableStyle { Val = "TableGrid" }),
                 new W.TableGrid(table[0].Select(_ => new W.GridColumn { Width = "2400" })),
                 .. table.Select(row => new W.TableRow(row.Select(cell => new W.TableCell(Para(cell)))))]));
            body.Append(new W.SectionProperties());
            doc.AddMainDocumentPart().Document = new W.Document(body);
        }
        return stream.ToArray();
    }

    public static LoadedInput SalesFresh() => LoadedInput.FromBytes("Sales_Dec.xlsx", Sheet("Sales", ["Region", "Amount", "Status"],
        ["North", 120m, "Completed"], ["South", 80m, "Completed"], ["South", 40m, "Cancelled"], ["East", 50m, "Completed"]));
}

/// <summary>A provider that fails the way a down network or a bad key does. It records every
/// request, so a test can prove a path never reached a model.</summary>
internal sealed class ThrowingChatProvider(Exception error) : IChatProvider
{
    public string ProviderName => "throwing";

    public List<ChatRequest> Requests { get; } = [];

    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ModelInfo>>([]);

    public async IAsyncEnumerable<AgentEvent> StreamAsync(ChatRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Requests.Add(request);
        await Task.Yield();
        throw error;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
}
