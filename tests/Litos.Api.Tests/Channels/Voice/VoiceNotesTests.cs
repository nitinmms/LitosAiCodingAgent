using System.Text.Json;
using Litos.Agent.Tools;
using Litos.Api.Channels.Voice;

namespace Litos.Api.Tests.Channels.VoiceDrive;

/// <summary>Notes and to-do lists kept by voice (docs/ReadMe_VoiceDrive.md §13.11): the markdown store and the notes tool.</summary>
public sealed class VoiceNotesTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "litos-voice-notes", Guid.NewGuid().ToString("n"));
    private readonly VoiceNotes _notes;
    private readonly VoiceNotesTool _tool;

    public VoiceNotesTests()
    {
        Directory.CreateDirectory(_workspace);
        _notes = new VoiceNotes(_workspace);
        _tool = new VoiceNotesTool(_notes);
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);

    private string FileOf(string list) => Path.Combine(_workspace, VoiceNotes.FolderName, list + ".md");

    private Task<ToolResult> Call(object args) => _tool.InvokeAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);

    // ---------- list names ----------

    [Theory]
    [InlineData(null, "notes")]
    [InlineData("", "notes")]
    [InlineData("  ?? ", "notes")]
    [InlineData("Shopping", "shopping")]
    [InlineData("shopping list", "shopping")]
    [InlineData("Work Ideas", "work-ideas")]
    [InlineData("../../etc/passwd", "etc-passwd")]
    [InlineData("किराना", "किराना")]
    public void ListName_IsASafeFileNameFromWhatTheDriverSaid(string? spoken, string expected) =>
        Assert.Equal(expected, VoiceNotes.ListName(spoken));

    // ---------- add and list ----------

    [Fact]
    public async Task Add_WithNoList_GoesToTheDefaultNotesFile_AsAMarkdownChecklist()
    {
        var result = await Call(new { action = "add", text = "call the CA" });

        Assert.False(result.IsError);
        Assert.Equal("# Notes\n\n- [ ] call the CA\n", await File.ReadAllTextAsync(FileOf("notes")));
    }

    [Fact]
    public async Task Add_ToANamedList_CreatesIt()
    {
        await Call(new { action = "add", list = "Shopping list", text = "milk" });
        await Call(new { action = "add", list = "shopping", text = "eggs" });

        Assert.Equal("# Shopping\n\n- [ ] milk\n- [ ] eggs\n", await File.ReadAllTextAsync(FileOf("shopping")));
        Assert.Equal("Lists: shopping.", (await Call(new { action = "lists" })).Text);
    }

    [Fact]
    public async Task Add_KeepsHindiAsSpoken_AndPutsTheItemOnOneLine()
    {
        await Call(new { action = "add", text = "माँ को\nफ़ोन करना" });
        await Call(new { action = "add", text = "- [ ] book the service" });

        var items = await _notes.ItemsAsync("notes");
        Assert.Equal(["माँ को फ़ोन करना", "book the service"], items.Select(i => i.Text));
    }

    [Fact]
    public async Task Add_WithoutText_IsAnError()
    {
        Assert.True((await Call(new { action = "add", text = "  " })).IsError);
        Assert.False(File.Exists(FileOf("notes")));
    }

    [Fact]
    public async Task List_NumbersTheOpenItems_AndLeavesOutDoneOnes()
    {
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(_workspace, VoiceNotes.FolderName)).FullName, "notes.md"),
            "# My notes\nSome text I wrote myself.\n- [ ] call the CA\n- [x] renew insurance\n* [ ] book the service\n");

        var result = await Call(new { action = "list" });

        Assert.Equal("The notes list has 2 open: 1. call the CA; 2. book the service.", result.Text);
    }

    [Fact]
    public async Task List_OfAnEmptyOrMissingList_SaysSo()
    {
        Assert.Equal("The shopping list has nothing open.", (await Call(new { action = "list", list = "shopping" })).Text);
        Assert.Equal("There are no lists yet.", (await Call(new { action = "lists" })).Text);
    }

    // ---------- done and remove ----------

    [Fact]
    public async Task Done_ByNumber_TicksTheItemOff_AndKeepsTheUsersOwnLines()
    {
        Directory.CreateDirectory(Path.Combine(_workspace, VoiceNotes.FolderName));
        await File.WriteAllTextAsync(FileOf("notes"), "# My notes\nSome text I wrote myself.\n- [x] renew insurance\n- [ ] call the CA\n- [ ] book the service\n");

        var result = await Call(new { action = "done", item = "2" });

        Assert.Equal("Ticked off on the notes list: book the service. Open now, renumbered: 1. call the CA.", result.Text);
        Assert.Equal("# My notes\nSome text I wrote myself.\n- [x] renew insurance\n- [ ] call the CA\n- [x] book the service\n",
            await File.ReadAllTextAsync(FileOf("notes")));
    }

    [Fact]
    public async Task Done_ByWords_MatchesRegardlessOfCaseAndOrder()
    {
        await Call(new { action = "add", text = "Call the CA about GST" });
        await Call(new { action = "add", text = "buy flowers" });

        var result = await Call(new { action = "done", item = "gst ca" });

        Assert.False(result.IsError);
        Assert.Equal([true, false], (await _notes.ItemsAsync("notes")).Select(i => i.Done));
    }

    [Fact]
    public async Task Done_InHindi_MatchesHindiWords()
    {
        await Call(new { action = "add", text = "माँ को फ़ोन करना" });
        Assert.False((await Call(new { action = "done", item = "फ़ोन" })).IsError);
    }

    [Fact]
    public async Task Done_WhenSeveralMatch_ChangesNothing_AndListsThem()
    {
        await Call(new { action = "add", text = "call the CA" });
        await Call(new { action = "add", text = "call mum" });

        var result = await Call(new { action = "done", item = "call" });

        Assert.True(result.IsError);
        Assert.Contains("1. call the CA; 2. call mum", result.Text);
        Assert.All(await _notes.ItemsAsync("notes"), i => Assert.False(i.Done));
    }

    [Fact]
    public async Task Done_AnExactTextBeatsAPartialMatch()
    {
        await Call(new { action = "add", text = "call mum" });
        await Call(new { action = "add", text = "call mum back about Sunday" });

        Assert.StartsWith("Ticked off on the notes list: call mum.", (await Call(new { action = "done", item = "Call Mum" })).Text);
    }

    [Fact]
    public async Task Done_WhenNothingMatches_OrTheItemIsMissing_IsAnError()
    {
        await Call(new { action = "add", text = "call the CA" });

        Assert.Contains("Nothing open", (await Call(new { action = "done", item = "dentist" })).Text);
        Assert.Contains("Nothing open", (await Call(new { action = "done", item = "5" })).Text);
        Assert.True((await Call(new { action = "done" })).IsError);
    }

    [Fact]
    public async Task Done_DoesNotTickAnAlreadyDoneItemAgain()
    {
        await Call(new { action = "add", text = "call the CA" });
        await Call(new { action = "done", item = "1" });

        Assert.True((await Call(new { action = "done", item = "call the CA" })).IsError);
    }

    [Fact]
    public async Task Remove_DeletesTheLine()
    {
        await Call(new { action = "add", list = "shopping", text = "milk" });
        await Call(new { action = "add", list = "shopping", text = "eggs" });

        var result = await Call(new { action = "remove", list = "shopping", item = "milk" });

        Assert.Equal("Removed on the shopping list: milk. Open now, renumbered: 1. eggs.", result.Text);
        Assert.Equal("# Shopping\n\n- [ ] eggs\n", await File.ReadAllTextAsync(FileOf("shopping")));
    }

    [Fact]
    public async Task Done_SaysTheNewNumbers_SoASecondTickByNumberHitsTheRightItem()
    {
        await Call(new { action = "add", text = "milk" });
        await Call(new { action = "add", text = "call the CA" });
        await Call(new { action = "add", text = "petrol" });

        var first = await Call(new { action = "done", item = "1" });
        Assert.EndsWith("Open now, renumbered: 1. call the CA; 2. petrol.", first.Text);

        var last = await Call(new { action = "done", item = "2" });
        Assert.StartsWith("Ticked off on the notes list: petrol.", last.Text);
        Assert.EndsWith("Open now, renumbered: 1. call the CA.", last.Text);
        Assert.EndsWith("Nothing is left open.", (await Call(new { action = "done", item = "1" })).Text);
    }

    [Fact]
    public async Task UnknownAction_IsAnError() =>
        Assert.True((await Call(new { action = "sing" })).IsError);

    // ---------- safety ----------

    [Fact]
    public async Task ConcurrentAdds_AllLand()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => _notes.AddAsync("notes", $"item {i}")));

        Assert.Equal(20, (await _notes.ItemsAsync("notes")).Count);
        Assert.False(File.Exists(FileOf("notes") + ".tmp"));
    }

    [Fact]
    public async Task AListNameCannotLeaveTheNotesFolder()
    {
        await Call(new { action = "add", list = "../../outside", text = "x" });

        Assert.Equal(["outside"], _notes.Lists());
        Assert.False(File.Exists(Path.Combine(_workspace, "outside.md")));
    }

    // ---------- the drive-start heads-up ----------

    [Fact]
    public async Task OpenSummary_IsNull_WhenNothingIsOpen()
    {
        Assert.Null(await _notes.OpenSummaryAsync());
        await _notes.AddAsync("notes", "call the CA");
        await _notes.DoneAsync("notes", "1");
        Assert.Null(await _notes.OpenSummaryAsync());
    }

    [Fact]
    public async Task OpenSummary_GivesEachListsOpenItems_AFewPerList()
    {
        await _notes.AddAsync("notes", "call the CA");
        for (var i = 1; i <= VoiceNotes.SummaryItemsPerList + 2; i++)
            await _notes.AddAsync("shopping", $"thing {i}");

        var summary = await _notes.OpenSummaryAsync();

        Assert.NotNull(summary);
        Assert.Contains("notes list (1 open): call the CA", summary);
        Assert.Contains("shopping list (7 open): thing 1, thing 2, thing 3, thing 4, thing 5 and 2 more", summary);
        Assert.DoesNotContain("thing 6", summary);
        Assert.False(summary.EndsWith('.')); // the phone's profile note adds the full stop
    }

    [Fact]
    public async Task OpenSummary_IsCapped()
    {
        for (var i = 0; i < 12; i++)
            await _notes.AddAsync($"list{i}", new string('x', 80));

        Assert.True((await _notes.OpenSummaryAsync())!.Length <= VoiceNotes.MaxSummaryChars + 1);
    }
}
