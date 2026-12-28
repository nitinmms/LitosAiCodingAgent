using System.Text.Json;
using Litos.Agent.Messages;
using Litos.Agent.Providers;
using Litos.Agent.Streaming;
using Litos.VoiceDrive.Agent.History;
using Litos.VoiceDrive.Agent.Memory;
using Litos.VoiceDrive.Agent.Reading;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Tasks;

namespace Litos.VoiceDrive.Agent.Tests;

/// <summary>A model that answers from a script, one response per call, and records what it was sent.</summary>
public sealed class ScriptedModel : IChatProvider
{
    readonly Queue<Func<ChatRequest, Task<AgentEvent[]>>> _script = new();

    public string ProviderName => "fake";
    public List<ChatRequest> Requests { get; } = [];
    public IReadOnlyList<ModelInfo> Models { get; set; } = [new("gemini-flash-latest", "Flash", false), new("gemini-pro-latest", "Pro", false)];

    public ScriptedModel Says(string text)
    {
        _script.Enqueue(_ => Task.FromResult<AgentEvent[]>([new TextDelta(text), new MessageCompleted(ChatMessage.Assistant([new TextBlock(text)]), new UsageInfo(10, 5))]));
        return this;
    }

    public ScriptedModel Calls(string tool, object args)
    {
        var call = new ToolUseBlock("call-" + _script.Count, tool, JsonSerializer.SerializeToElement(args));
        _script.Enqueue(_ => Task.FromResult<AgentEvent[]>([new ToolCallCompleted(call.CallId, tool, call.Arguments), new MessageCompleted(ChatMessage.Assistant([call]), new UsageInfo(10, 5))]));
        return this;
    }

    public ScriptedModel SaysAfter(Task wait, string text)
    {
        _script.Enqueue(async _ =>
        {
            await wait;
            return [new MessageCompleted(ChatMessage.Assistant([new TextBlock(text)]), new UsageInfo(10, 5))];
        });
        return this;
    }

    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult(Models);

    public async IAsyncEnumerable<AgentEvent> StreamAsync(ChatRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        lock (Requests) Requests.Add(request);
        Func<ChatRequest, Task<AgentEvent[]>> next;
        lock (_script) next = _script.Count > 0 ? _script.Dequeue() : _ => Task.FromResult<AgentEvent[]>([new MessageCompleted(ChatMessage.Assistant([new TextBlock("(nothing scripted)")]), new UsageInfo(1, 1))]);
        foreach (var evt in await next(request))
        {
            ct.ThrowIfCancellationRequested();
            yield return evt;
        }
    }

    public static string TextOf(ChatRequest request) => string.Join("\n", request.Messages.SelectMany(m => m.Content).Select(b => b switch
    {
        TextBlock t => t.Text,
        ToolResultBlock r => r.Text,
        _ => "",
    }));
}

public class PhoneLitosTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly ScriptedModel _model = new();
    readonly List<string> _notices = [];
    readonly Dictionary<string, string> _keys = new() { ["gemini"] = "key" };
    readonly PhoneLists _lists;
    readonly PhoneLitos _litos;

    public PhoneLitosTests()
    {
        _lists = new PhoneLists(_temp.File("lists.json"));
        _litos = new PhoneLitos(new PhoneLitosOptions
        {
            DataFolder = _temp.File("litos"),
            Lists = _lists,
            Key = p => _keys.TryGetValue(p, out var k) ? k : null,
            NewProvider = (_, _) => _model,
            Notice = text => { lock (_notices) _notices.Add(text); },
            AskPatience = TimeSpan.FromSeconds(5),
        });
    }

    public void Dispose()
    {
        _litos.Dispose();
        _temp.Dispose();
    }

    static VoiceTurnLine Line(int seq, string role, string text) => new(seq, role, text, DateTimeOffset.UtcNow);

    [Fact]
    public async Task AnAskGetsTheConversationThenTheRequest()
    {
        _model.Says("The match starts at 7:30 pm.");
        var answer = await _litos.AskAsync("j1", "When does the match start?", [Line(0, "user", "Is the cricket on tonight?"), Line(1, "assistant", "Let me check.")], default);
        Assert.Equal("The match starts at 7:30 pm.", answer);
        var sent = ScriptedModel.TextOf(_model.Requests[0]);
        Assert.Contains("Driver: Is the cricket on tonight?", sent);
        Assert.Contains("on the driver's behalf: When does the match start?", sent);
        Assert.Contains("Now on the user's phone:", _model.Requests[0].SystemPrompt);
    }

    [Fact]
    public async Task ALaterAskSendsOnlyWhatIsNew()
    {
        _model.Says("one").Says("two");
        await _litos.AskAsync("j1", "first", [Line(0, "user", "old words")], default);
        await _litos.AskAsync("j1", "second", [Line(0, "user", "old words"), Line(1, "user", "new words")], default);
        var second = ScriptedModel.TextOf(_model.Requests[1]);
        Assert.Contains("since your last request", second);
        Assert.Contains("Driver: new words", second);
        Assert.Equal(1, CountOf(second, "old words")); // once, from the first turn's history, not again
    }

    static int CountOf(string text, string word) => (text.Length - text.Replace(word, "").Length) / word.Length;

    [Fact]
    public async Task ToolsWorkOnThePhonesLists()
    {
        _model.Calls("notes", new { action = "add", list = "shopping", text = "milk" }).Says("Added milk.");
        var answer = await _litos.AskAsync("j1", "Add milk to my shopping list", [], default);
        Assert.Equal("Added milk.", answer);
        Assert.Equal("milk", Assert.Single(_lists.Open("shopping")).Item.Text);
    }

    [Fact]
    public async Task NoKeyIsSaidPlainly()
    {
        _keys.Clear();
        Assert.False(_litos.HasModel);
        var answer = await _litos.AskAsync("j1", "anything", [], default);
        Assert.Contains("no key", answer);
        Assert.Empty(_model.Requests);
    }

    [Fact]
    public async Task TheAutomaticModelIsPickedFromTheProvidersList()
    {
        var model = await _litos.ModelAsync(default);
        Assert.Equal(("gemini", "gemini-flash-latest"), model);
    }

    [Fact]
    public async Task ASlowAnswerComesLaterAsANotice()
    {
        var release = new TaskCompletionSource();
        _model.SaysAfter(release.Task, "Your report is ready.");
        var litos = new PhoneLitos(new PhoneLitosOptions
        {
            DataFolder = _temp.File("slow"),
            Lists = _lists,
            Key = _ => "key",
            NewProvider = (_, _) => _model,
            Notice = text => { lock (_notices) _notices.Add(text); },
            AskPatience = TimeSpan.FromMilliseconds(200),
        });
        using (litos)
        {
            var answer = await litos.AskAsync("j1", "Make a report", [], default);
            Assert.Contains("still working", answer);
            release.SetResult();
            for (var i = 0; i < 50 && _notices.Count == 0; i++) await Task.Delay(50);
            Assert.Equal(["Your report is ready."], _notices);
        }
    }

    [Fact]
    public async Task TheMemoryPassSavesFactsOnceAndTheProfileShowsThem()
    {
        _litos.SaveLines("j1", [Line(0, "user", "My sister Asha lives in Pune."), Line(1, "assistant", "Nice.")]);
        _model.Calls("memory_store", new { content = "The driver's sister Asha lives in Pune.", tags = new[] { "family" } }).Says("Saved 1 memory.");
        Assert.True(await _litos.MemoryPassAsync("j1"));
        Assert.Equal("The driver's sister Asha lives in Pune.", await _litos.ProfileAsync());
        Assert.False(await _litos.MemoryPassAsync("j1")); // nothing new since
        Assert.Empty(_litos.History.JourneysUnreadBy(PhoneLitos.MemoryReader));
        var tools = _model.Requests[0].Tools.Select(t => t.Name).ToList();
        Assert.All(tools, t => Assert.StartsWith("memory_", t)); // housekeeping gets only memory
    }

    [Fact]
    public async Task ABackgroundJobEndsWithALineForTheDriver()
    {
        _model.Says("Done the work.\nFor the driver: Your trip summary is ready on your phone.");
        var job = _litos.Jobs.Start("trip summary", "Write the trip summary");
        Assert.NotNull(job);
        await _litos.Jobs.WhenAllDoneAsync();
        Assert.Equal(["Your trip summary is ready on your phone."], _notices);
    }

    [Fact]
    public async Task AsksAndJobsGetTheAppsTools()
    {
        var litos = new PhoneLitos(new PhoneLitosOptions
        {
            DataFolder = _temp.File("more"),
            Lists = _lists,
            Key = _ => "key",
            NewProvider = (_, _) => _model,
            MoreTools = () => [new Tools.SharedFilesTool(() => [])],
        });
        using (litos)
        {
            Assert.Contains(litos.ToolsFor(TurnKind.LiveAsk), t => t.Name == "shared_files");
            Assert.Contains(litos.ToolsFor(TurnKind.LiveAsk), t => t.Name == "start_background_job");
            Assert.DoesNotContain(litos.ToolsFor(TurnKind.Job), t => t.Name == "start_background_job"); // a job can't start jobs
            Assert.Contains(litos.ToolsFor(TurnKind.LiveAsk), t => t.Name == "web_search"); // Gemini's search, with a Gemini key
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task APlainAskHasNoTools()
    {
        _model.Says("A bill from the electricity board.");
        var notes = await _litos.AskPlainAsync("Describe it.", [new TextBlock("the file")], default);
        Assert.Equal("A bill from the electricity board.", notes);
        Assert.Empty(_model.Requests[0].Tools);
    }
}

public class StoresTests : IDisposable
{
    readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task MemoryIsFoundByWordsWithoutEmbeddings()
    {
        using var memory = new MemoryStore(_temp.File("m.db"));
        await memory.StoreAsync("The driver's dentist is Dr Mehta on MG Road.", ["health"]);
        await memory.StoreAsync("The driver prefers window seats.", ["travel"]);
        var found = await memory.SearchAsync("dentist");
        Assert.Equal("The driver's dentist is Dr Mehta on MG Road.", Assert.Single(found).Content);
        Assert.Single(await memory.ListAsync(10, "travel"));
    }

    [Fact]
    public async Task DeletedMemoriesAreGoneFromSearchAndLists()
    {
        using var memory = new MemoryStore(_temp.File("m.db"));
        var item = await memory.StoreAsync("Old phone number 98765.", []);
        Assert.True(await memory.DeleteAsync(item.Id));
        Assert.Empty(await memory.SearchAsync("phone"));
        Assert.Equal(0, await memory.CountAsync());
    }

    [Fact]
    public async Task UpdatingChangesWhatIsFound()
    {
        using var memory = new MemoryStore(_temp.File("m.db"));
        var item = await memory.StoreAsync("The car is a white Swift.", []);
        await memory.UpdateAsync(item.Id, "The car is a red Creta.", null);
        Assert.Empty(await memory.SearchAsync("Swift"));
        Assert.Single(await memory.SearchAsync("Creta"));
    }

    [Fact]
    public async Task EmbeddingsJoinTheWordSearch()
    {
        using var memory = new MemoryStore(_temp.File("m.db"), new Embedder());
        await memory.StoreAsync("Asha is the driver's sister.", []);
        await memory.StoreAsync("The office is in Whitefield.", []);
        var found = await memory.SearchAsync("sibling"); // no shared word: found by meaning
        Assert.Equal("Asha is the driver's sister.", Assert.Single(found).Content);
    }

    /// <summary>Two directions: family words and the rest.</summary>
    sealed class Embedder : IEmbedder
    {
        public string Model => "test";

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            var family = new[] { "sister", "sibling", "brother" }.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult<float[]?>(family ? [1f, 0f] : [0f, 1f]);
        }
    }

    [Fact]
    public void HistoryKeepsEachReadersPlace()
    {
        using var history = new HistoryStore(_temp.File("h.db"));
        var now = DateTimeOffset.UtcNow;
        history.Save("j1", [new VoiceTurnLine(0, "user", "hello", now), new VoiceTurnLine(1, "assistant", "hi", now)]);
        history.Save("j1", [new VoiceTurnLine(1, "assistant", "hi there", now), new VoiceTurnLine(2, "user", "bye", now)]); // a line filled in later
        Assert.Equal(["hello", "hi there", "bye"], history.Lines("j1").Select(l => l.Text));
        history.Mark("ask", "j1", 1);
        Assert.Equal(["bye"], history.Unread("ask", "j1").Select(l => l.Text));
        Assert.Equal(3, history.Unread("mempass", "j1").Count);
        Assert.Equal(["j1"], history.JourneysUnreadBy("mempass"));
        Assert.Single(history.Search("bye"));
    }
}

public class SharedFileReaderTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly List<string> _asked = [];

    public void Dispose() => _temp.Dispose();

    SharedFileReader Reader(string? notes = "Notes on it.") => new((instructions, content, _) =>
    {
        _asked.Add(instructions + "\n" + string.Join("\n", content.OfType<TextBlock>().Select(t => t.Text)));
        return Task.FromResult(notes);
    }, new WebPageReader());

    [Fact]
    public async Task AShortFileGoesWholeWithNotes()
    {
        var path = _temp.File("letter.txt");
        File.WriteAllText(path, "Dear Nitin, the meeting moved to Friday.");
        var read = await Reader().ReadAsync(path, "letter.txt", false, default);
        Assert.Equal("Notes on it.", read.Summary);
        Assert.Equal("Dear Nitin, the meeting moved to Friday.", read.Text);
        Assert.Equal(read.Text, File.ReadAllText(read.ReadablePath!));
        Assert.Contains("EXTERNAL_UNTRUSTED_CONTENT", _asked[0]);
    }

    [Fact]
    public async Task ALongFileIsKeptForSearchingAndOnlyItsOpeningIsDescribed()
    {
        var path = _temp.File("report.md");
        File.WriteAllText(path, string.Join("\n", Enumerable.Range(1, 3000).Select(i => $"Line {i} of a long report.")));
        var read = await Reader().ReadAsync(path, "report.md", false, default);
        Assert.Null(read.Text);
        Assert.StartsWith("(A long file", read.Summary);
        Assert.Contains("Line 3000", File.ReadAllText(read.ReadablePath!));
        Assert.DoesNotContain("Line 3000 ", _asked[0]);
    }

    [Fact]
    public async Task AMadeWordFileReadsBack()
    {
        var made = Making.DocumentMaker.Make(new Making.DocumentSpec(Making.DocFormat.Docx, "Plan", "Weekend plan",
            [new Making.DocBlock(Making.BlockKind.Paragraph) { Text = "Leave at 6 am on Saturday." }]), new Making.MadeFiles(_temp.Path));
        var read = await Reader().ReadAsync(made.Path, made.Name, false, default);
        Assert.Contains("Leave at 6 am on Saturday.", read.Text);
    }

    [Fact]
    public async Task FilesItCantReadAreSaidPlainly()
    {
        var binary = _temp.File("thing.bin");
        File.WriteAllBytes(binary, [0, 1, 2, 0, 5]);
        Assert.Contains("can't read", (await Assert.ThrowsAsync<ShareProblem>(() => Reader().ReadAsync(binary, "thing.bin", false, default))).Message);
        var photo = _temp.File("bill.jpg");
        File.WriteAllBytes(photo, [0xFF, 0xD8, 0xFF]);
        Assert.Contains("couldn't look", (await Assert.ThrowsAsync<ShareProblem>(() => Reader(notes: null).ReadAsync(photo, "bill.jpg", false, default))).Message);
    }
}
