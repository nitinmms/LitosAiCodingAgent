using System.Text.Json;
using ClosedXML.Excel;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Backup;
using Litos.VoiceDrive.Agent.Making;
using Litos.VoiceDrive.Agent.Tools;
using Litos.VoiceDrive.Core.Link;

namespace Litos.VoiceDrive.Agent.Tests;

static class Call
{
    public static Task<ToolResult> Run(ITool tool, object args) => tool.InvokeAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);
}

public class RunScriptTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly List<SharedFile> _shared = [];
    readonly MakingContext _context;
    readonly List<string> _published = [];

    public RunScriptTests()
    {
        _context = new MakingContext(new MadeFiles(_temp.File("made"), (f, _) => { _published.Add(f.Name); return Task.FromResult("It's in Downloads."); }),
            () => _shared, new ImageGenerator(_ => null, () => null));
    }

    public void Dispose() => _temp.Dispose();

    void Share(string name, string path) => _shared.Add(new SharedFile { FileId = name, Name = name, LocalPath = path, Status = SharedFileStatus.Ready, AddedAt = DateTimeOffset.UtcNow });

    Task<ToolResult> Script(string script) => Call.Run(new RunScriptTool(_context), new { script });

    [Fact]
    public async Task WorksOnASharedCsv()
    {
        var csv = _temp.File("fuel.csv");
        File.WriteAllText(csv, "Date,Litres,Cost\n2026-12-01,30,3150\n2026-12-15,\"28\",2940\n");
        Share("fuel.csv", csv);
        var result = await Script("""
            var rows = readTable('fuel.csv');
            var total = rows.slice(1).reduce(function (s, r) { return s + r[2]; }, 0);
            print('Total', total);
            """);
        Assert.False(result.IsError, result.Text);
        Assert.Equal("Total 6090", result.Text);
    }

    [Fact]
    public async Task ReadsASharedSpreadsheetAndMakesADocument()
    {
        var xlsx = _temp.File("sales.xlsx");
        using (var book = new XLWorkbook())
        {
            var sheet = book.Worksheets.Add("Q4");
            sheet.Cell(1, 1).Value = "Region"; sheet.Cell(1, 2).Value = "Sales";
            sheet.Cell(2, 1).Value = "North"; sheet.Cell(2, 2).Value = 120;
            sheet.Cell(3, 1).Value = "South"; sheet.Cell(3, 2).Value = 80;
            book.SaveAs(xlsx);
        }
        Share("sales.xlsx", xlsx);
        var result = await Script("""
            var rows = readTable('sales', 'Q4').slice(1);
            var chart = makeChart({ chart_type: 'bar', title: 'Sales by region', labels: rows.map(r => r[0]), series: [{ name: 'Sales', values: rows.map(r => r[1]) }] });
            var name = makeDocument({ format: 'pdf', file_name: 'Sales', title: 'Q4 sales', blocks: [
              { type: 'table', columns: ['Region', 'Sales'], rows: rows },
              { type: 'image', file: chart } ] });
            print(name);
            """);
        Assert.False(result.IsError, result.Text);
        Assert.Contains("Sales.pdf", result.Text);
        Assert.Contains("Made \"Sales by region.png\" (chart). It's in Downloads.", result.Text);
        Assert.Equal(["Sales by region.png", "Sales.pdf"], _published);
    }

    [Fact]
    public async Task AnEndlessLoopIsStopped()
    {
        var result = await Script("while (true) {}");
        Assert.True(result.IsError);
        Assert.Contains("stopped", result.Text);
    }

    [Fact]
    public async Task MistakesComeBackToTheModel()
    {
        var syntax = await Script("var x = ;");
        Assert.True(syntax.IsError);
        var thrown = await Script("throw new Error('no data')");
        Assert.True(thrown.IsError);
        Assert.Contains("no data", thrown.Text);
        var missing = await Script("readTable('nothing.csv')");
        Assert.True(missing.IsError);
        Assert.Contains("nothing.csv", missing.Text);
    }

    [Fact]
    public async Task AHelpersProblemCanBeCaughtByTheScript()
    {
        var result = await Script("try { readTable('nothing.csv') } catch (e) { print('caught') }");
        Assert.Equal("caught", result.Text);
    }

    [Fact]
    public async Task TheScriptCantReachDotNet()
    {
        var result = await Script("print(typeof System, typeof importNamespace, typeof require, typeof fetch)");
        Assert.Equal("undefined undefined undefined undefined", result.Text);
    }

    [Fact]
    public async Task AValueIsReturnedWhenNothingIsPrinted()
    {
        var result = await Script("({ a: 1, b: [2, 3] })");
        Assert.Equal("""{"a":1,"b":[2,3]}""", result.Text);
    }

    [Fact]
    public void CsvHandlesQuotesAndSemicolons()
    {
        var rows = TableReader.Csv("a;b\n\"x;y\";\"say \"\"hi\"\"\"\r\n1,5;2\n");
        Assert.Equal(3, rows.Count);
        Assert.Equal(["x;y", "say \"hi\""], rows[1]);
        Assert.Equal("1,5", rows[2][0]); // not a number with ; as the separator
        Assert.Equal(2.0, rows[2][1]);
    }
}

public class MakeImageTests : IDisposable
{
    readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task AChartImageIsSavedUnderItsTitle()
    {
        var context = new MakingContext(new MadeFiles(_temp.Path), () => [], new ImageGenerator(_ => null, () => null));
        var result = await Call.Run(new MakeImageTool(context), new { kind = "chart", chart_type = "line", title = "Weight", labels = new[] { "Mon", "Tue" }, series = new[] { new { name = "kg", values = new[] { 71.2, 70.8 } } } });
        Assert.False(result.IsError, result.Text);
        Assert.Contains("Weight.png", result.Text);
        Assert.NotNull(context.ImagePath("Weight"));
    }

    [Fact]
    public async Task APictureNeedsAKey()
    {
        var context = new MakingContext(new MadeFiles(_temp.Path), () => [], new ImageGenerator(_ => null, () => null));
        var result = await Call.Run(new MakeImageTool(context), new { kind = "picture", prompt = "a red car" });
        Assert.True(result.IsError);
        Assert.Contains("key", result.Text);
    }

    [Fact]
    public async Task APictureComesFromTheProviderLitosUses()
    {
        var png = Convert.ToBase64String(ChartDrawer.Png(new ChartSpec("bar", null, ["a"], [new ChartSeries("", [1])]), 60, 40));
        var handler = new Answering(request => request.RequestUri!.Host.Contains("openrouter")
            ? $$"""{ "choices": [ { "message": { "content": "", "images": [ { "image_url": { "url": "data:image/png;base64,{{png}}" } } ] } } ] }"""
            : throw new InvalidOperationException("asked the wrong provider"));
        var images = new ImageGenerator(p => p is "openrouter" or "gemini" ? "key" : null, () => "openrouter", handler);
        var bytes = await images.DrawAsync("a red car", default);
        Assert.Equal(0x89, bytes[0]);
        Assert.Single(handler.Asked);
    }

    sealed class Answering(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(answer(request)) });
        }
    }
}

public class SharedFilesToolTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly List<SharedFile> _files = [];

    public void Dispose() => _temp.Dispose();

    SharedFilesTool Tool() => new(() => _files);

    void Add(string name, string text, SharedFileStatus status = SharedFileStatus.Ready)
    {
        var readable = _temp.File(name + ".md");
        File.WriteAllText(readable, text);
        _files.Insert(0, new SharedFile { FileId = name, Name = name, Status = status, ReadablePath = readable, AddedAt = DateTimeOffset.UtcNow });
    }

    [Fact]
    public async Task ListsWhatWasShared()
    {
        Add("lease.pdf", "[Page 1]\nThe rent is 30,000.\n[Page 2]\nNotice is two months.");
        Add("photo.jpg", "", SharedFileStatus.Reading);
        var result = await Call.Run(Tool(), new { action = "list" });
        Assert.Contains("\"lease.pdf\"", result.Text);
        Assert.Contains("4 lines", result.Text);
        Assert.Contains("still being read", result.Text);
    }

    [Fact]
    public async Task SearchFindsTheLinesAndTheirPage()
    {
        Add("lease.pdf", "[Page 1]\nThe rent is 30,000.\nPaid monthly.\nMore words.\nAnd more.\nStill more.\nYet more.\n[Page 2]\nNotice is two months.\nSigned.");
        var result = await Call.Run(Tool(), new { action = "search", file = "lease", words = "notice period" });
        Assert.False(result.IsError, result.Text);
        Assert.Contains("1 matching lines", result.Text);
        Assert.Contains("[Page 2]", result.Text);
        Assert.Contains("9: Notice is two months.", result.Text);
        Assert.DoesNotContain("rent", result.Text);
    }

    [Fact]
    public async Task ReadGoesOnFromALine()
    {
        Add("notes.txt", string.Join("\n", Enumerable.Range(1, 2000).Select(i => $"Line number {i} of the notes")));
        var result = await Call.Run(Tool(), new { action = "read", from_line = 100 });
        Assert.Contains("100: Line number 100", result.Text);
        Assert.Contains("(More from line", result.Text);
        Assert.DoesNotContain("Line number 99 ", result.Text);
    }

    [Fact]
    public async Task NothingSharedIsSaidPlainly()
    {
        var result = await Call.Run(Tool(), new { action = "search", words = "x" });
        Assert.True(result.IsError);
        Assert.Contains("hasn't shared", result.Text);
    }
}

public class PhoneBackupTests : IDisposable
{
    readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ASealedBackupOpensWithItsPassphrase()
    {
        var entries = new Dictionary<string, byte[]> { ["keys.json"] = "{\"gemini\":\"secret-key\"}"u8.ToArray(), ["lists/lists.json"] = [1, 2, 3] };
        var sealedBytes = PhoneBackup.Seal(entries, "correct horse");
        Assert.DoesNotContain("secret-key", System.Text.Encoding.Latin1.GetString(sealedBytes));
        var opened = PhoneBackup.Open(sealedBytes, "correct horse");
        Assert.Equal(entries.Keys.Order(), opened.Keys.Order());
        Assert.Equal(entries["lists/lists.json"], opened["lists/lists.json"]);
    }

    [Fact]
    public void TheWrongPassphraseOrFileIsSaidPlainly()
    {
        var sealedBytes = PhoneBackup.Seal(new Dictionary<string, byte[]> { ["a"] = [1] }, "correct horse");
        Assert.Contains("passphrase is wrong", Assert.Throws<BackupProblem>(() => PhoneBackup.Open(sealedBytes, "wrong horse")).Message);
        sealedBytes[^1] ^= 1;
        Assert.Throws<BackupProblem>(() => PhoneBackup.Open(sealedBytes, "correct horse"));
        Assert.Contains("isn't a Litos backup", Assert.Throws<BackupProblem>(() => PhoneBackup.Open("hello there, not a backup at all"u8.ToArray(), "x")).Message);
        Assert.Throws<BackupProblem>(() => PhoneBackup.Seal(new Dictionary<string, byte[]>(), "short"));
    }

    [Fact]
    public async Task ADatabaseInUseIsCopiedWhole()
    {
        var path = _temp.File("memory.db");
        using (var memory = new Memory.MemoryStore(path))
        {
            await memory.StoreAsync("The driver's sister is Asha.", ["family"]);
            var copy = PhoneBackup.ReadDatabase(path);
            var restored = _temp.File("restored.db");
            File.WriteAllBytes(restored, copy);
            using var back = new Memory.MemoryStore(restored);
            Assert.Equal("The driver's sister is Asha.", Assert.Single(await back.ListAsync(10)).Content);
        }
        Assert.Empty(PhoneBackup.ReadDatabase(_temp.File("none.db")));
    }
}
