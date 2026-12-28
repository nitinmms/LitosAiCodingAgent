using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Litos.VoiceDrive.Agent.Making;
using Litos.VoiceDrive.Agent.Reading;
using SkiaSharp;

namespace Litos.VoiceDrive.Agent.Tests;

public sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "litos-agent-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public TempFolder() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public class DocumentSpecTests
{
    static DocumentSpec Parse(string json, Func<string, string?>? image = null) => DocumentSpec.Parse(JsonNode.Parse(json), image ?? (_ => null));

    [Fact]
    public void ReadsEveryKindOfBlock()
    {
        var spec = Parse("""
            { "format": "word", "file_name": "Trip", "title": "Goa trip",
              "blocks": [
                { "type": "h2", "text": "Budget" },
                { "type": "paragraph", "text": "Four days." },
                { "type": "bullets", "items": ["Hotel", "Food"], "numbered": true },
                { "type": "table", "columns": ["Item", "Cost"], "rows": [["Hotel", 12000], ["Food", "3,000"]] },
                { "type": "chart", "chart_type": "pie", "labels": ["Hotel", "Food"], "series": [{ "name": "Cost", "values": [12000, 3000] }] },
                { "type": "page_break" },
                "A loose line" ] }
            """);
        Assert.Equal(DocFormat.Docx, spec.Format);
        Assert.Equal("Goa trip", spec.Title);
        Assert.Equal([BlockKind.Heading, BlockKind.Paragraph, BlockKind.Bullets, BlockKind.Table, BlockKind.Chart, BlockKind.PageBreak, BlockKind.Paragraph], spec.Blocks.Select(b => b.Kind));
        Assert.Equal(1, spec.Blocks[0].Level);
        Assert.True(spec.Blocks[2].Numbered);
        var table = spec.Blocks[3];
        Assert.Equal(12000, table.Rows[0][1].Number);
        Assert.Null(table.Rows[1][1].Number); // a string stays text, as the model sent it
        Assert.Equal("pie", spec.Blocks[4].Chart!.Kind);
    }

    [Fact]
    public void RowsAsObjectsTakeTheirKeysAsColumns()
    {
        var spec = Parse("""{ "format": "xlsx", "file_name": "x", "blocks": [ { "type": "table", "rows": [ { "Name": "A", "Score": 3 } ] } ] }""");
        Assert.Equal(["Name", "Score"], spec.Blocks[0].Columns);
        Assert.Equal(3, spec.Blocks[0].Rows[0][1].Number);
    }

    [Theory]
    [InlineData("""{ "format": "exe", "file_name": "x", "blocks": [ { "type": "paragraph", "text": "a" } ] }""", "'format'")]
    [InlineData("""{ "format": "pdf", "file_name": "x", "blocks": [] }""", "no blocks")]
    [InlineData("""{ "format": "pdf", "file_name": "x", "blocks": [ { "type": "image", "file": "missing.jpg" } ] }""", "missing.jpg")]
    [InlineData("""{ "format": "pdf", "file_name": "x", "blocks": [ { "type": "chart", "chart_type": "radar", "series": [[1]] } ] }""", "bar, line or pie")]
    [InlineData("""{ "format": "pdf", "file_name": "x", "blocks": [ { "type": "wobble" } ] }""", "wobble")]
    public void ExplainsWhatIsWrong(string json, string expected)
    {
        var problem = Assert.Throws<MakeProblem>(() => Parse(json));
        Assert.Contains(expected, problem.Message);
    }

    [Fact]
    public void AChartWithoutLabelsIsNumbered()
    {
        var chart = DocumentSpec.ChartOf(JsonNode.Parse("""{ "values": [1, 2, 3] }""")!.AsObject());
        Assert.Equal(["1", "2", "3"], chart.Labels);
        Assert.Equal("bar", chart.Kind);
    }
}

public class MakersTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly MadeFiles _files;

    public MakersTests() => _files = new MadeFiles(_temp.File("made"));

    public void Dispose() => _temp.Dispose();

    static DocumentSpec Sample(DocFormat format, int rows = 4, string? image = null)
    {
        var blocks = new List<DocBlock>
        {
            new(BlockKind.Heading) { Text = "Summary" },
            new(BlockKind.Paragraph) { Text = "The trip cost less than planned. यात्रा अच्छी रही।" },
            new(BlockKind.Bullets) { Items = ["Hotel booked", "Train tickets"] },
            new(BlockKind.Bullets) { Items = ["First", "Second"], Numbered = true },
            new(BlockKind.Heading) { Text = "Costs", Level = 2 },
            new(BlockKind.Table)
            {
                Name = "Costs",
                Columns = ["Item", "Rupees"],
                Rows = [.. Enumerable.Range(1, rows).Select(i => (IReadOnlyList<Cell>)[new Cell($"Item {i}"), new Cell((i * 100).ToString(), i * 100)])],
            },
            new(BlockKind.Chart) { Chart = new ChartSpec("bar", "Costs", ["Hotel", "Food"], [new ChartSeries("2026", [1200, 300])]) },
            new(BlockKind.Notes) { Text = "Say the total first." },
        };
        if (image is not null) blocks.Add(new DocBlock(BlockKind.Image) { Text = "photo.png", ImagePath = image });
        return new DocumentSpec(format, "Trip report", "Goa trip", blocks);
    }

    string Photo()
    {
        var path = _temp.File("photo.png");
        using var bitmap = new SKBitmap(400, 300);
        using (var canvas = new SKCanvas(bitmap)) canvas.Clear(SKColors.CornflowerBlue);
        using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    [Fact]
    public void APdfHasItsTextAndEmbedsTheHindiFont()
    {
        var made = DocumentMaker.Make(Sample(DocFormat.Pdf, image: Photo()), _files);
        Assert.Equal("Trip report.pdf", made.Name);
        Assert.Matches("^[12] pages?$", made.What);
        var bytes = File.ReadAllBytes(made.Path);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(bytes, 0, 4));
        var text = DocumentText.Pdf(bytes);
        Assert.Contains("Goa trip", text);
        Assert.Contains("Item 3", text);
        Assert.Contains("NotoSansDevanagari", Encoding.Latin1.GetString(bytes));
    }

    [Fact]
    public void ALongPdfTableCarriesOnOverPages()
    {
        var made = DocumentMaker.Make(Sample(DocFormat.Pdf, rows: 120), _files);
        var pages = int.Parse(made.What.Split(' ')[0]);
        Assert.True(pages >= 3, made.What);
        var text = DocumentText.Pdf(File.ReadAllBytes(made.Path));
        Assert.Contains("Item 120", text);
        Assert.True(CountOf(text, "Rupees") >= pages - 1, "the header repeats on each page of the table");
    }

    static int CountOf(string text, string word) => (text.Length - text.Replace(word, "").Length) / word.Length;

    [Fact]
    public void AWordDocumentIsValidAndReadsBack()
    {
        var made = DocumentMaker.Make(Sample(DocFormat.Docx, image: Photo()), _files);
        using (var doc = WordprocessingDocument.Open(made.Path, false))
        {
            var errors = new OpenXmlValidator().Validate(doc).Select(e => $"{e.Path?.XPath}: {e.Description}").Distinct().ToList();
            Assert.True(errors.Count == 0, string.Join("\n", errors));
            Assert.Equal(2, doc.MainDocumentPart!.ImageParts.Count()); // the chart and the photo
            Assert.NotNull(doc.MainDocumentPart.NumberingDefinitionsPart);
        }
        var text = DocumentText.Word(made.Path);
        Assert.Contains("Goa trip", text);
        Assert.Contains("Summary", text);
        Assert.Contains("Train tickets", text);
        Assert.Contains("Item 4", text);
        Assert.Contains("यात्रा", text);
    }

    [Fact]
    public void ASpreadsheetKeepsNumbersAndFormulas()
    {
        var spec = new DocumentSpec(DocFormat.Xlsx, "Budget", null,
        [
            new DocBlock(BlockKind.Heading) { Text = "Spend: March/April" },
            new DocBlock(BlockKind.Table) { Columns = ["Item", "Cost"], Rows = [[new Cell("Fuel"), new Cell("40", 40)], [new Cell("Tolls"), new Cell("2", 2)], [new Cell("Total"), new Cell("=SUM(B2:B3)")]] },
            new DocBlock(BlockKind.Chart) { Chart = new ChartSpec("pie", null, ["Fuel", "Tolls"], [new ChartSeries("", [40, 2])]) },
        ]);
        var made = DocumentMaker.Make(spec, _files);
        using var book = new XLWorkbook(made.Path);
        var sheet = Assert.Single(book.Worksheets);
        Assert.Equal("Spend MarchApril", sheet.Name); // characters Excel refuses are dropped
        Assert.Equal(40, sheet.Cell(2, 2).GetDouble());
        Assert.Equal("SUM(B2:B3)", sheet.Cell(4, 2).FormulaA1);
        Assert.Equal(42, sheet.Cell(4, 2).GetDouble());
        Assert.Single(sheet.Pictures);
    }

    [Fact]
    public void ASpreadsheetPutsLooseTextOnANotesSheet()
    {
        var made = DocumentMaker.Make(Sample(DocFormat.Xlsx), _files);
        using var book = new XLWorkbook(made.Path);
        Assert.Equal(["Notes", "Costs"], book.Worksheets.Select(s => s.Name));
        Assert.Contains("Goa trip", DocumentText.Excel(made.Path));
    }

    [Fact]
    public void ADeckIsValidWithNotesAndReadsBack()
    {
        var made = DocumentMaker.Make(Sample(DocFormat.Pptx, image: Photo()), _files);
        using (var deck = PresentationDocument.Open(made.Path, false))
        {
            var errors = new OpenXmlValidator().Validate(deck).Select(e => $"{e.Path?.XPath}: {e.Description}").Distinct().ToList();
            Assert.True(errors.Count == 0, string.Join("\n", errors));
            var slides = deck.PresentationPart!.SlideParts.ToList();
            Assert.Equal(int.Parse(made.What.Split(' ')[0]), slides.Count);
            Assert.Contains(slides, s => s.NotesSlidePart is not null);
        }
        var text = DocumentText.PowerPoint(made.Path);
        Assert.Contains("Goa trip", text);
        Assert.Contains("Hotel booked", text);
        Assert.Contains("Item 2", text);
    }

    [Fact]
    public void SlidesCarryOnWhenTextOrTablesAreLong()
    {
        var spec = new DocumentSpec(DocFormat.Pptx, "Deck", "Plan",
        [
            new DocBlock(BlockKind.Paragraph) { Text = "A subtitle" },
            new DocBlock(BlockKind.Heading) { Text = "Steps" },
            new DocBlock(BlockKind.Bullets) { Items = [.. Enumerable.Range(1, 14).Select(i => $"Step {i}")] },
            new DocBlock(BlockKind.Heading) { Text = "Data" },
            new DocBlock(BlockKind.Table) { Columns = ["N"], Rows = [.. Enumerable.Range(1, 25).Select(i => (IReadOnlyList<Cell>)[new Cell(i.ToString(), i)])] },
        ]);
        var plan = PptxMaker.Plan(spec);
        Assert.Equal(["Plan", "Steps", "Steps (continued)", "Data", "Data (continued)", "Data (continued)"], plan.Select(p => p.Title));
        Assert.Equal("A subtitle", plan[0].Subtitle);
        Assert.Equal(PptxMakerLines, plan[1].Lines.Count);
        Assert.Equal(5, plan[5].Visual!.Rows.Count);
        Assert.True(plan[2].Lines[0].Numbered is false && plan[2].Lines[0].Level == 1);
    }

    const int PptxMakerLines = 9;

    [Fact]
    public void CsvAndMarkdownAreWritten()
    {
        var csv = DocumentMaker.Make(new DocumentSpec(DocFormat.Csv, "Data", null,
            [new DocBlock(BlockKind.Table) { Columns = ["Name", "Note"], Rows = [[new Cell("A"), new Cell("has, comma")]] }]), _files);
        Assert.Equal(["Name,Note", "A,\"has, comma\""], File.ReadAllLines(csv.Path));

        var md = DocumentMaker.Make(Sample(DocFormat.Markdown), _files);
        var text = File.ReadAllText(md.Path);
        Assert.StartsWith("# Goa trip", text);
        Assert.Contains("## Summary", text);
        Assert.Contains("| Item 1 | 100 |", text);
        Assert.Contains("1. First", text);
    }

    [Fact]
    public void ACsvNeedsATable()
    {
        Assert.Throws<MakeProblem>(() => DocumentMaker.Make(new DocumentSpec(DocFormat.Csv, "x", null, [new DocBlock(BlockKind.Paragraph) { Text = "a" }]), _files));
        Assert.Empty(Directory.GetFiles(_files.Folder)); // nothing half-made is left behind
    }

    [Fact]
    public void ChartsArePngs()
    {
        foreach (var kind in ChartSpec.Kinds)
        {
            var png = ChartDrawer.Png(new ChartSpec(kind, "Sales", ["Jan", "Feb", "Mar"], [new ChartSeries("A", [3, -1, 7]), new ChartSeries("B", [2, 4, 1])]));
            using var image = SKBitmap.Decode(png);
            Assert.Equal(1200, image.Width);
        }
    }

    [Theory]
    [InlineData(0, 7, 0, 8, 2)]
    [InlineData(-3, 7, -4, 8, 2)]
    [InlineData(0, 12345, 0, 15000, 5000)]
    [InlineData(5, 5, 5, 6, 0.2)]
    public void AxesUseRoundSteps(double low, double high, double wantLow, double wantHigh, double wantStep)
    {
        var (l, h, s) = ChartDrawer.NiceRange(low, high);
        Assert.Equal(wantLow, l, 6);
        Assert.Equal(wantHigh, h, 6);
        Assert.Equal(wantStep, s, 6);
    }

    [Fact]
    public void HindiAndEnglishAreSplitIntoRuns()
    {
        var runs = TextPainter.Runs("Call माँ at 5, then घर").ToList();
        Assert.Equal([("Call ", false), ("माँ ", true), ("at 5, then ", false), ("घर", true)], runs);
    }

    [Fact]
    public void LongWordsAreBrokenToFit()
    {
        using var painter = new TextPainter();
        var lines = painter.Wrap("see https://example.com/a/very/long/path/that/does/not/fit/anywhere/at/all", 11, false, 120);
        Assert.True(lines.Count > 2);
        Assert.All(lines, l => Assert.True(painter.Measure(l, 11) <= 120.5f, l));
    }
}

public class MadeFilesTests : IDisposable
{
    readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("Trip: Goa/Pune?", "Trip Goa Pune")]
    [InlineData("  ...  ", "Litos file")]
    [InlineData("बजट २०२७", "बजट २०२७")]
    public void NamesAreSafe(string name, string expected) => Assert.Equal(expected, MadeFiles.CleanName(name));

    [Fact]
    public void NamesDontOverwrite()
    {
        var files = new MadeFiles(_temp.Path);
        var first = files.NewPath("Report", ".pdf");
        File.WriteAllText(first, "x");
        Assert.EndsWith("Report (2).pdf", files.NewPath("Report", ".pdf"));
        Assert.Equal(first, files.Find("report"));
        Assert.Equal(first, files.Find("Report.pdf"));
    }

    [Fact]
    public async Task PublishingSaysWhereItWent()
    {
        MadeFile? seen = null;
        var files = new MadeFiles(_temp.Path, (f, _) => { seen = f; return Task.FromResult("It's in Downloads/Litos."); });
        var context = new MakingContext(files, () => [], new ImageGenerator(_ => null, () => null));
        var answer = await context.MakeAsync(new DocumentSpec(DocFormat.Text, "Note", null, [new DocBlock(BlockKind.Paragraph) { Text = "hi" }]), default);
        Assert.Equal("Made \"Note.txt\" (text file). It's in Downloads/Litos.", answer);
        Assert.Equal("Note.txt", seen!.Name);
    }

    [Fact]
    public async Task AFailedCopyStillSaysWhereTheFileIs()
    {
        var files = new MadeFiles(_temp.Path, (_, _) => throw new IOException("disk full"));
        var answer = await files.PublishAsync(new MadeFile("a.pdf", _temp.File("a.pdf"), "x"), default);
        Assert.Contains("disk full", answer);
        Assert.Contains("a.pdf", answer);
    }
}
