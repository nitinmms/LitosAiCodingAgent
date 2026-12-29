using Litos.VoiceDrive.Agent.Briefing;
using Litos.VoiceDrive.Core.Tasks;

namespace Litos.VoiceDrive.Agent.Tests;

/// <summary>The drive-start briefing (docs/voice-drive-briefing.md §7).</summary>
public class BriefingTests : IDisposable
{
    readonly TempFolder _temp = new();

    // Monday 28 December 2026, 6:40 pm in India.
    readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 28, 18, 40, 0, TimeSpan.FromHours(5.5)));
    readonly PhoneLists _lists;
    readonly BriefingStore _store;

    public BriefingTests()
    {
        _lists = new PhoneLists(_temp.File("lists.json"), _clock);
        _store = new BriefingStore(_temp.File("briefing.json"));
    }

    public void Dispose() => _temp.Dispose();

    DriveBriefing? Build(string mode = BriefingMode.Offer, string? city = null, string? topics = null, bool memoryTopics = false) =>
        BriefingBuilder.Build(_store, _lists, new BriefingSettings(mode, city, BriefingSettings.TopicsFrom(topics), memoryTopics), _clock.GetUtcNow());

    void Said(DriveBriefing briefing) => _store.MarkSaid(DateOnly.FromDateTime(_clock.Now.DateTime), briefing.Keys);

    // ---------- the builder (step 1) ----------

    [Fact]
    public void NothingToSayOrOffMeansNoBriefing()
    {
        Assert.Null(Build());
        _lists.Add("notes", "car service");
        Assert.Null(Build(BriefingMode.Off));
        Assert.NotNull(Build());
    }

    [Fact]
    public void TheFirstDriveGetsTodaysRemindersTasksWeatherAndTopics()
    {
        _lists.Add("notes", "car service");
        _lists.Add("work", "renew the insurance");
        _lists.Remind("notes", "call the bank", new Reminder { Due = _clock.Now.AddHours(2) });          // 8:40 pm today
        _lists.Remind("notes", "dentist", new Reminder { Due = _clock.Now.AddDays(1) });                  // tomorrow
        _lists.Remind("notes", "buy flowers", new Reminder { NextDrive = true });                          // said by the drive itself

        var briefing = Build(city: "Pune", topics: "cricket, AI news, cricket");
        Assert.NotNull(briefing);
        Assert.True(briefing.FirstOfDay);
        var text = briefing.Instructions;
        Assert.Contains("ask once", text);
        Assert.Contains("A reminder today at 8:40 pm: call the bank.", text);
        Assert.DoesNotContain("dentist", text);     // tomorrow's
        Assert.DoesNotContain("buy flowers", text); // for the next drive: the drive says it itself
        Assert.Contains("4 open items on your lists; the oldest two are car service and renew the insurance.", text); // the bank call is said once, above
        Assert.Contains("weather in Pune", text);
        Assert.Contains("one headline each on: cricket; AI news.", text); // the repeat dropped
        Assert.Contains("use your search tool, or ask_litos", text);
        Assert.Contains("That's it.", text);
    }

    [Fact]
    public void ALaterDriveHearsOnlyWhatsNew()
    {
        _lists.Add("notes", "car service");
        _lists.Remind("notes", "call the bank", new Reminder { Due = _clock.Now.AddHours(3) });
        Said(Build(city: "Pune")!);

        _clock.Now = _clock.Now.AddMinutes(30);
        Assert.Null(Build(city: "Pune")); // nothing new: no chime at all

        _lists.Remind("notes", "pick up the cake", new Reminder { Due = _clock.Now.AddHours(1) });
        var later = Build(city: "Pune");
        Assert.NotNull(later);
        Assert.False(later.FirstOfDay);
        Assert.Contains("what's new since their last rundown", later.Instructions);
        Assert.Contains("pick up the cake", later.Instructions);
        Assert.DoesNotContain("call the bank", later.Instructions);
        Assert.DoesNotContain("open items", later.Instructions);
        Assert.DoesNotContain("weather", later.Instructions); // once a day
    }

    [Fact]
    public void ANewDayStartsAfresh()
    {
        _lists.Add("notes", "car service");
        Said(Build()!);
        Assert.Null(Build());
        _clock.Now = _clock.Now.AddDays(1);
        Assert.True(Build()!.FirstOfDay);
    }

    [Fact]
    public void PreparedItemsAreUsedOnlyWhileFresh()
    {
        _store.SavePrepared(["Ravi's numbers for phase two are due Friday."], _clock.GetUtcNow().AddHours(-2));
        Assert.Contains("Ravi's numbers for phase two are due Friday.", Build()!.Instructions);

        _store.SavePrepared(["Old thread."], _clock.GetUtcNow() - BriefingBuilder.PreparedFreshFor - TimeSpan.FromMinutes(1));
        Assert.Null(Build());
    }

    [Fact]
    public void StraightAwaySkipsTheQuestion()
    {
        _lists.Add("notes", "car service");
        var text = Build(BriefingMode.Now)!.Instructions;
        Assert.Contains("give the driver their rundown for today now", text);
        Assert.DoesNotContain("ask once", text);
    }

    [Fact]
    public void WeatherOrTopicsAloneMakeABriefing()
    {
        Assert.Contains("weather in Pune", Build(city: "Pune")!.Instructions);
        Assert.Contains("a topic the driver follows", BriefingBuilder.Build(new BriefingStore(_temp.File("b2.json")), _lists,
            new BriefingSettings(BriefingMode.Offer, MemoryTopics: true), _clock.GetUtcNow())!.Instructions);
    }

    [Fact]
    public void TheStoreKeepsItsMarksAcrossReopeningAndSurvivesABrokenFile()
    {
        var day = DateOnly.FromDateTime(_clock.Now.DateTime);
        _store.MarkSaid(day, ["a", "b"]);
        _store.SavePrepared(["One thing."], _clock.GetUtcNow());
        var again = new BriefingStore(_temp.File("briefing.json"));
        Assert.Equal(["a", "b"], again.SaidOn(day).Order());
        Assert.Empty(again.SaidOn(day.AddDays(1)));
        Assert.Equal(["One thing."], again.Prepared);

        File.WriteAllText(_temp.File("broken.json"), "{not json");
        Assert.Empty(new BriefingStore(_temp.File("broken.json")).Prepared);
    }

    [Fact]
    public void ModesAndTopicsAreReadTolerantly()
    {
        Assert.Equal(BriefingMode.Offer, BriefingMode.Of(null));
        Assert.Equal(BriefingMode.Now, BriefingMode.Of(" NOW "));
        Assert.Equal(BriefingMode.Off, BriefingMode.Of("off"));
        Assert.Equal(["a", "b", "c"], BriefingSettings.TopicsFrom(" a, b ,, c, d "));
    }

    // ---------- preparing ahead (step 2) ----------

    [Fact]
    public void ThePreparedAnswerIsReadLineByLine()
    {
        Assert.Equal(["Ravi's numbers are due Friday.", "Asha's birthday is Saturday."],
            BriefingPrompts.Parse("Here you go:\n- Ravi's numbers are due Friday.\n* Asha's birthday is Saturday.\n"));
        Assert.Empty(BriefingPrompts.Parse("none"));
        Assert.Empty(BriefingPrompts.Parse("- none"));
        Assert.Equal(BriefingPrompts.MaxPrepared, BriefingPrompts.Parse(string.Concat(Enumerable.Range(1, 9).Select(i => $"- item {i}\n"))).Count);
    }

    [Fact]
    public async Task LitosPreparesWithReadOnlyToolsAndTheBriefingUsesIt()
    {
        var model = new ScriptedModel();
        using var litos = NewLitos(model, withKey: true);
        litos.Journal.Add("Phase two needs pricing; waiting on Ravi's numbers by Friday.", "work");
        model.Says("- Ravi's numbers for phase two are due Friday.");

        Assert.True(await litos.PrepareBriefingAsync());
        var request = model.Requests.Single();
        Assert.Equal(["journal_search", "memory_list", "memory_search"], request.Tools.Select(t => t.Name).Order());
        var prompt = ScriptedModel.TextOf(request);
        Assert.Contains("Never use anything personal from the journal", prompt);
        Assert.Contains("Monday 28 December 2026", prompt);
        Assert.Equal(["Ravi's numbers for phase two are due Friday."], litos.Briefings.Prepared);

        var briefing = litos.StartBriefing(new BriefingSettings(BriefingMode.Offer));
        Assert.Contains("Ravi's numbers for phase two are due Friday.", briefing!.Instructions);
        Assert.Null(litos.StartBriefing(new BriefingSettings(BriefingMode.Offer))); // said: a second drive now hears nothing
        Assert.False(await litos.PrepareBriefingIfStaleAsync()); // made just now
    }

    [Fact]
    public async Task WithNoKeyNothingIsPrepared()
    {
        using var litos = NewLitos(new ScriptedModel(), withKey: false);
        Assert.False(await litos.PrepareBriefingAsync());
        Assert.Null(litos.Briefings.PreparedAt);
    }

    PhoneLitos NewLitos(ScriptedModel model, bool withKey) => new(new PhoneLitosOptions
    {
        DataFolder = _temp.File("litos"),
        Lists = _lists,
        Key = p => withKey && p == "gemini" ? "key" : null,
        NewProvider = (_, _) => model,
        Clock = _clock,
        BriefingPrepDelay = TimeSpan.FromHours(1), // a journal change mustn't start a second turn in the test
    });
}
