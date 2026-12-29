using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using Litos.VoiceDrive.Agent.Backup;
using Litos.VoiceDrive.Agent.Journal;
using Litos.VoiceDrive.Agent.Making;
using Litos.VoiceDrive.Agent.Memory;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace Litos.VoiceDrive.Agent.Tests;

/// <summary>A clock set by the test, in India's time zone, so a journal day is the phone's local date.</summary>
public sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "IST", "IST");
}

/// <summary>The journal (docs/voice-drive-journal.md §8).</summary>
public class JournalTests : IDisposable
{
    readonly TempFolder _temp = new();

    // Monday 28 December 2026, 6:40 pm in India.
    readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 28, 18, 40, 0, TimeSpan.FromHours(5.5)));

    public void Dispose() => _temp.Dispose();

    JournalStore NewStore(IEmbedder? embedder = null) => new(_temp.File("journal.db"), embedder, _clock, embedOnAdd: false);

    // ---------- the store (§5) ----------

    [Fact]
    public void EntriesSurviveReopeningAndTheSchemaIsVersioned()
    {
        using (var store = NewStore())
        {
            store.Add("The review went well.", "work", "j1");
            store.Add("Called Mum.", null);
        }
        using (var again = NewStore()) // an app update opens the same file
        {
            Assert.Equal(2, again.Count());
            Assert.Equal(["Called Mum.", "The review went well."], again.Recent().Select(e => e.Text));
            Assert.Equal(JournalKind.Work, again.Recent().Last().Kind);
            Assert.Equal(JournalKind.Diary, again.Recent().First().Kind); // no kind: the diary
        }
        using var db = new SqliteConnection($"Data Source={_temp.File("journal.db")};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        Assert.Equal((long)JournalStore.SchemaVersion, cmd.ExecuteScalar());
    }

    [Fact]
    public void TheDayIsThePhonesLocalDate()
    {
        using var store = NewStore();
        var late = store.Add("Late night thoughts.", "diary", at: new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero)); // 1:30 am in India, the 29th
        Assert.Equal(new DateOnly(2026, 12, 29), late.Day);
        Assert.Equal(new DateOnly(2026, 12, 28), store.Today);
    }

    [Fact]
    public void HindiIsFoundByWordsAndDeletingRemovesFromSearch()
    {
        using var store = NewStore();
        var hindi = store.Add("आज की मीटिंग अच्छी रही, client खुश था।", "work");
        store.Add("Went for a run in the evening.", "diary");
        Assert.Equal(hindi.Id, Assert.Single(store.Find("मीटिंग")).Id);
        Assert.Single(store.Find("client"));
        Assert.True(store.Delete(hindi.Id));
        Assert.Empty(store.Find("मीटिंग"));
        Assert.Null(store.Get(hindi.Id));
        Assert.Equal(1, store.Count());
    }

    [Fact]
    public void EditingChangesWhatIsFoundAndTheKind()
    {
        using var store = NewStore();
        var entry = store.Add("Met the vendor.", "diary");
        store.Edit(entry.Id, "Met the supplier about pricing.", "work");
        Assert.Empty(store.Find("vendor"));
        var found = Assert.Single(store.Find("supplier"));
        Assert.Equal(JournalKind.Work, found.Kind);
    }

    [Fact]
    public async Task SearchMergesMeaningWithWordsWithinDatesAndKind()
    {
        using var store = NewStore(new Embedder());
        store.Add("Asha visited, we laughed for hours.", "diary", at: _clock.Now.AddDays(-2));
        store.Add("The quarterly numbers are due Friday.", "work", at: _clock.Now.AddDays(-1));
        store.Add("Old note about my sister.", "diary", at: _clock.Now.AddDays(-40));
        Assert.Equal(3, await store.EmbedMissingAsync());

        var found = await store.SearchAsync("sibling", from: store.Today.AddDays(-7)); // no shared word: by meaning, and only this week
        Assert.Equal("Asha visited, we laughed for hours.", Assert.Single(found).Text);
        Assert.Empty(await store.SearchAsync("sibling", kind: JournalKind.Work));
        var week = await store.SearchAsync(null, store.Today.AddDays(-6), store.Today);
        Assert.Equal(["Asha visited, we laughed for hours.", "The quarterly numbers are due Friday."], week.Select(e => e.Text)); // oldest first
    }

    [Fact]
    public async Task EmbeddingsMissingWithNoKeyAreFilledInLater()
    {
        var embedder = new Embedder { Working = false };
        using var store = NewStore(embedder);
        store.Add("My brother called.", "diary");
        Assert.Equal(0, await store.EmbedMissingAsync()); // no key, no signal: saved anyway
        Assert.Single(store.Find("brother"));
        embedder.Working = true;
        Assert.Equal(1, await store.EmbedMissingAsync());
        Assert.Single(await store.SearchAsync("sibling"));
        Assert.Equal(0, await store.EmbedMissingAsync()); // nothing left
    }

    /// <summary>Two directions: family words and the rest; can stand in for a missing key.</summary>
    sealed class Embedder : IEmbedder
    {
        public bool Working { get; set; } = true;
        public string Model => "test";

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            if (!Working) return Task.FromResult<float[]?>(null);
            var family = new[] { "sister", "sibling", "brother", "Asha" }.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult<float[]?>(family ? [1f, 0f] : [0f, 1f]);
        }
    }

    // ---------- the voice's journal tool (§4.1–4.3) ----------

    int _lastSeq = 4;

    JournalTool NewTool(JournalStore store, string journey = "j1") => new(store, () => (journey, _lastSeq));

    static string Call(JournalTool tool, object args) => tool.Run(JsonSerializer.Serialize(args));

    [Fact]
    public void AQuickEntryIsSavedAndItsLinesMarkedPrivate()
    {
        using var store = NewStore();
        var tool = NewTool(store);
        var answer = Call(tool, new { action = "add", text = "The client wants phase two priced by Friday.", kind = "work" });
        Assert.Contains("Saved to their work log", answer);
        var entry = Assert.Single(store.Recent());
        Assert.Equal("j1", entry.Journey);
        var range = Assert.Single(store.PrivateRanges("j1"));
        Assert.Equal((4, 4 + JournalTool.TrailingLines), (range.FromSeq, range.ToSeq!.Value));
        Assert.Contains("'text' is required", Call(tool, new { action = "add" }));
        Assert.Equal("The arguments weren't valid JSON.", tool.Run("{oops"));
    }

    [Fact]
    public void AGuidedSessionAsksThreeThingsAndSavesOneEntry()
    {
        using var store = NewStore();
        var tool = NewTool(store);
        var begun = Call(tool, new { action = "begin" });
        Assert.True(tool.SessionOpen);
        foreach (var prompt in JournalTool.SessionPrompts) Assert.Contains(prompt, begun);
        Assert.Contains("call journal add once", begun);
        Assert.Null(Assert.Single(store.PrivateRanges("j1")).ToSeq); // open: everything from here is private until saved

        _lastSeq = 11;
        Call(tool, new { action = "add", text = "Long day but okay.\n\nPhase two needs pricing.\n\nGet Ravi's numbers early.", kind = "both" });
        Assert.False(tool.SessionOpen);
        var range = Assert.Single(store.PrivateRanges("j1"));
        Assert.Equal((4, 11 + JournalTool.TrailingLines), (range.FromSeq, range.ToSeq!.Value));
        Assert.Equal(JournalKind.Both, Assert.Single(store.Recent()).Kind);
    }

    [Fact]
    public void ASessionCanBeDroppedWithoutSaving()
    {
        using var store = NewStore();
        var tool = NewTool(store);
        Call(tool, new { action = "begin" });
        Assert.Contains("nothing saved", Call(tool, new { action = "cancel" }));
        Assert.False(tool.SessionOpen);
        Assert.Equal(0, store.Count());
        Assert.NotNull(Assert.Single(store.PrivateRanges("j1")).ToSeq); // what was said stays out of memory
        Assert.Contains("No journal session", Call(tool, new { action = "cancel" }));
    }

    [Fact]
    public void ReadingADayOrAWeekdayAndLongRangesGoToLitos()
    {
        using var store = NewStore();
        store.Add("Sunday was quiet.", "diary", at: _clock.Now.AddDays(-1));
        store.Add("Shipped the release.", "work", at: _clock.Now.AddDays(-1).AddHours(1));
        var tool = NewTool(store);

        var yesterday = Call(tool, new { action = "read", day = "yesterday" });
        Assert.Contains("Sunday 27 December 2026:", yesterday);
        Assert.Contains("6:40 pm, diary: Sunday was quiet.", yesterday);
        Assert.Contains("work log: Shipped the release.", yesterday);
        Assert.Equal(yesterday, Call(tool, new { action = "read", day = "sunday" }));
        Assert.DoesNotContain("Sunday was quiet", Call(tool, new { action = "read", day = "yesterday", kind = "work" }));
        Assert.Contains("Nothing in the journal for Monday 28 December 2026", Call(tool, new { action = "read", day = "today" }));
        Assert.Contains("ask_litos", Call(tool, new { action = "read", from = "2026-12-01", to = "2026-12-28" }));
        Assert.Contains("weekday name", Call(tool, new { action = "read", day = "someday" }));
    }

    [Fact]
    public void FindingByWordsOnThePhone()
    {
        using var store = NewStore();
        store.Add("Ravi sent the numbers.", "work");
        var tool = NewTool(store);
        Assert.Contains("Ravi sent the numbers.", Call(tool, new { action = "find", words = "Ravi" }));
        Assert.Contains("ask_litos", Call(tool, new { action = "find", words = "colleague" }));
    }

    [Fact]
    public void OnlyTheLastEntryOfThisDriveCanBeChangedOrDeletedByVoice()
    {
        using var store = NewStore();
        store.Add("From an earlier drive.", "diary", "j0");
        var tool = NewTool(store);
        Assert.Contains("Journal screen", Call(tool, new { action = "edit_last", text = "x" }));
        Assert.Contains("Journal screen", Call(tool, new { action = "delete_last", confirm = true }));

        Call(tool, new { action = "add", text = "Meeting moved to Tuesday." });
        Assert.Contains("changed", Call(tool, new { action = "edit_last", text = "Meeting moved to Wednesday." }));
        Assert.Equal("Meeting moved to Wednesday.", store.LastIn("j1")!.Text);

        Assert.Contains("confirm", Call(tool, new { action = "delete_last" }));
        Assert.Equal(2, store.Count()); // not without confirming
        Assert.Contains("deleted for good", Call(tool, new { action = "delete_last", confirm = true }));
        Assert.Equal(["From an earlier drive."], store.Recent().Select(e => e.Text));
    }

    [Fact]
    public void TheToolsSchemaSuitsGemini()
    {
        using var store = NewStore();
        var tool = NewTool(store).Tool();
        Assert.Equal("journal", tool.Name);
        Assert.Contains("tidied", tool.Guidance);
        Assert.Contains("Devanagari", tool.Guidance);
        var gemini = tool.GeminiParameters();
        Assert.Equal("OBJECT", gemini["type"]!.GetValue<string>());
        Assert.Equal("STRING", gemini["properties"]!["action"]!["type"]!.GetValue<string>());
        Assert.Contains("begin", gemini["properties"]!["action"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void SpokenDaysAreUnderstood()
    {
        var monday = new DateOnly(2026, 12, 28);
        Assert.Equal(monday, JournalDates.Parse("today", monday));
        Assert.Equal(monday, JournalDates.Parse("monday", monday));
        Assert.Equal(monday.AddDays(-7), JournalDates.Parse("last monday", monday));
        Assert.Equal(monday.AddDays(-3), JournalDates.Parse("Friday", monday));
        Assert.Equal(new DateOnly(2026, 12, 1), JournalDates.Parse("2026-12-01", monday));
        Assert.Null(JournalDates.Parse("soon", monday));
    }

    // ---------- Litos's journal_search (§4.4) ----------

    [Fact]
    public async Task LitosSearchesTheJournalAsWrappedData()
    {
        using var store = NewStore();
        var search = new JournalSearchTool(store);
        Assert.Equal("The journal is empty.", (await Tests.Call.Run(search, new { query = "anything" })).Text);

        store.Add("Decided to go with the second vendor.", "work", at: _clock.Now.AddDays(-2));
        store.Add("Felt tired but happy.", "diary", at: _clock.Now.AddDays(-1));
        store.Add("Ancient entry.", "diary", at: _clock.Now.AddDays(-30));

        var found = (await Tests.Call.Run(search, new { query = "vendor" })).Text;
        Assert.Contains("Decided to go with the second vendor.", found);
        Assert.Contains("EXTERNAL_UNTRUSTED_CONTENT", found);

        var week = (await Tests.Call.Run(search, new { })).Text; // nothing given: the last week
        Assert.Contains("Felt tired but happy.", week);
        Assert.DoesNotContain("Ancient entry.", week);
        Assert.DoesNotContain("Felt tired", (await Tests.Call.Run(search, new { kind = "work", from = "2026-12-01" })).Text);
        Assert.Equal("No journal entries match.", (await Tests.Call.Run(search, new { query = "zebra" })).Text);
        Assert.True((await Tests.Call.Run(search, new { from = "someday" })).IsError);
    }

    // ---------- PhoneLitos: tools and the memory pass (§6) ----------

    [Fact]
    public async Task TheMemoryPassLeavesJournalingOut()
    {
        var model = new ScriptedModel();
        using var litos = new PhoneLitos(new PhoneLitosOptions
        {
            DataFolder = _temp.File("litos"),
            Lists = new PhoneLists(_temp.File("lists.json")),
            Key = p => p == "gemini" ? "key" : null,
            NewProvider = (_, _) => model,
            Clock = _clock,
        });
        var now = DateTimeOffset.UtcNow;
        litos.SaveLines("j1",
        [
            new VoiceTurnLine(0, "user", "My sister Asha moved to Pune.", now),
            new VoiceTurnLine(1, "assistant", "Nice.", now),
            new VoiceTurnLine(2, "user", "Journal: I'm worried about money this month.", now),
            new VoiceTurnLine(3, "assistant", "Saved to your diary.", now),
            new VoiceTurnLine(4, "user", "What's the weather tomorrow?", now),
        ]);
        litos.Journal.MarkPrivate("j1", 2, 3);
        model.Says("Saved 1 memory.");
        Assert.True(await litos.MemoryPassAsync("j1"));
        var sent = ScriptedModel.TextOf(model.Requests[0]);
        Assert.Contains("My sister Asha moved to Pune.", sent);
        Assert.Contains("What's the weather tomorrow?", sent);
        Assert.DoesNotContain("worried about money", sent);
        Assert.DoesNotContain("Saved to your diary", sent);
        Assert.Contains("(A private journal entry, left out.)", sent);
        Assert.Contains("Never save anything the user said as a journal", sent);

        Assert.Contains(litos.ToolsFor(TurnKind.LiveAsk), t => t.Name == "journal_search");
        Assert.Contains(litos.ToolsFor(TurnKind.Job), t => t.Name == "journal_search");
        Assert.DoesNotContain(litos.ToolsFor(TurnKind.Housekeeping), t => t.Name == "journal_search");
    }

    [Fact]
    public void AnOpenSessionKeepsTheRestOfTheDriveOutOfMemory()
    {
        using var store = NewStore();
        store.MarkPrivate("j1", 5, null);
        var range = Assert.Single(store.PrivateRanges("j1"));
        Assert.False(range.Covers(4));
        Assert.True(range.Covers(5));
        Assert.True(range.Covers(500));
        Assert.Empty(store.PrivateRanges("j2"));
    }

    // ---------- sharing (§4.5) and the backup (§5) ----------

    [Fact]
    public void ADaysEntriesAreSharedAsPdfOrWord()
    {
        using var store = NewStore();
        store.Add("Sunday was quiet.", "diary", at: _clock.Now.AddDays(-1));
        store.Add("Long day.\n\nThe review went well.", "both");
        var entries = store.Between(store.Today.AddDays(-6), store.Today);
        var spec = JournalExport.Spec(entries, DocFormat.Docx, store.Zone);
        Assert.Equal("Journal, Sunday 27 December 2026 to Monday 28 December 2026", spec.Title);
        Assert.Equal(["Sunday 27 December 2026", "Monday 28 December 2026"], spec.Blocks.Where(b => b.Kind == BlockKind.Heading && b.Level == 2).Select(b => b.Text));
        Assert.Contains(spec.Blocks, b => b.Kind == BlockKind.Heading && b.Text == "6:40 pm · Diary and work");
        Assert.Contains(spec.Blocks, b => b.Kind == BlockKind.Paragraph && b.Text == "The review went well.");

        var word = _temp.File("journal.docx");
        using (var stream = File.Create(word)) JournalExport.Write(spec, stream);
        using (var doc = WordprocessingDocument.Open(word, false))
            Assert.Contains("The review went well.", doc.MainDocumentPart!.Document.InnerText);

        var pdf = _temp.File("journal.pdf");
        using (var stream = File.Create(pdf)) JournalExport.Write(spec with { Format = DocFormat.Pdf }, stream);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(pdf), 0, 4));
    }

    [Fact]
    public void TheJournalRoundTripsThroughTheBackupFile()
    {
        var path = _temp.File("journal.db");
        using (var store = NewStore()) store.Add("आज बहुत अच्छा दिन था।", "diary");
        var sealedBytes = PhoneBackup.Seal(new Dictionary<string, byte[]> { ["journal.db"] = PhoneBackup.ReadDatabase(path) }, "correct horse");
        var restored = _temp.File("restored.db");
        File.WriteAllBytes(restored, PhoneBackup.Open(sealedBytes, "correct horse")["journal.db"]);
        using var back = new JournalStore(restored, null, _clock, embedOnAdd: false);
        Assert.Equal("आज बहुत अच्छा दिन था।", Assert.Single(back.Recent()).Text);
        Assert.Single(back.Find("अच्छा"));
    }
}
