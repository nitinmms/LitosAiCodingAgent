using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using Litos.Agent.Messages;
using Litos.VoiceDrive.Agent.Grill;
using Litos.VoiceDrive.Agent.Making;
using Litos.VoiceDrive.Agent.Reading;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Tasks;

namespace Litos.VoiceDrive.Agent.Tests;

/// <summary>Grill me (docs/voice-drive-grillme.md §8).</summary>
public class GrillTests : IDisposable
{
    readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    // ---------- chart values (§4.1) ----------

    const string ChartXml =
        """
        <c:chartSpace xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><c:chart>
        <c:title><c:tx><c:rich><a:bodyPr/><a:p><a:r><a:t>Revenue by quarter</a:t></a:r></a:p></c:rich></c:tx></c:title>
        <c:plotArea><c:barChart><c:barDir val="col"/><c:grouping val="clustered"/>
        <c:ser><c:idx val="0"/><c:order val="0"/>
        <c:cat><c:strRef><c:f>S!A2:A4</c:f><c:strCache><c:ptCount val="3"/><c:pt idx="0"><c:v>Q1</c:v></c:pt><c:pt idx="1"><c:v>Q2</c:v></c:pt><c:pt idx="2"><c:v>Q3</c:v></c:pt></c:strCache></c:strRef></c:cat>
        <c:val><c:numRef><c:f>S!B2:B4</c:f><c:numCache><c:ptCount val="3"/><c:pt idx="0"><c:v>12</c:v></c:pt><c:pt idx="1"><c:v>14.000000000000002</c:v></c:pt><c:pt idx="2"><c:v>11.5</c:v></c:pt></c:numCache></c:numRef></c:val>
        </c:ser></c:barChart></c:plotArea></c:chart></c:chartSpace>
        """;

    [Fact]
    public void ADecksChartNumbersAreRead()
    {
        var path = _temp.File("deck.pptx");
        using (var stream = File.Create(path))
            PptxMaker.Write(new DocumentSpec(DocFormat.Pptx, "Deck", "Q4 review",
                [new DocBlock(BlockKind.Heading) { Text = "Revenue" }, new DocBlock(BlockKind.Paragraph) { Text = "Up on last year." }]), stream);
        using (var doc = PresentationDocument.Open(path, true))
        {
            var slide = doc.PresentationPart!.SlideParts.Last();
            var chart = slide.AddNewPart<ChartPart>();
            using var xml = new MemoryStream(Encoding.UTF8.GetBytes(ChartXml));
            chart.FeedData(xml);
        }
        var text = DocumentText.PowerPoint(path);
        Assert.Contains("Chart \"Revenue by quarter\": Q1 12, Q2 14, Q3 11.5", text);
    }

    // ---------- the phone's own sum checks (§4.2) ----------

    const string PlantedDeck =
        """
        ## Slide 1
        Q4 review
        ## Slide 7
        The pilot pays back in 8 months.
        ## Slide 8
        Costs by team
        Sales: 120
        Support: 80
        Engineering: 150
        Total: 300
        ## Slide 9
        Licence savings: ₹4 lakh a year
        Pilot cost: ₹6 lakh
        """;

    [Fact]
    public void APaybackTheFiguresDontSupportIsQuestioned()
    {
        var problems = GrillChecks.Check(GrillChecks.Slides(PlantedDeck));
        var payback = Assert.Single(problems, p => p.Question.Contains("pays back"));
        Assert.Equal(7, payback.Slide);
        Assert.Contains("18 months", payback.Question);
        Assert.Contains("slide 9", payback.Question);
        Assert.True(payback.Checked);
    }

    [Fact]
    public void ATotalThatIsntTheSumIsQuestioned()
    {
        var total = Assert.Single(GrillChecks.Check(GrillChecks.Slides(PlantedDeck)), p => p.Question.Contains("total"));
        Assert.Equal(8, total.Slide);
        Assert.Contains("350", total.Question);
    }

    [Fact]
    public void RightSumsAndYearsAndQuartersRaiseNothing()
    {
        var deck = "## Slide 1\nIn 2025, Q1 to Q4\nA: 10\nB: 20\nTotal: 30\n## Slide 2\nPays back in 18 months\nSavings 4 lakh per year\nCost 6 lakh";
        Assert.Empty(GrillChecks.Check(GrillChecks.Slides(deck)));
        Assert.Equal([400000.0], GrillChecks.Amounts("Savings ₹4 lakh a year"));
        Assert.Empty(GrillChecks.Amounts("Up 12% in Q3 2025"));
        Assert.Equal(18, GrillChecks.PaybackMonths("It pays back in eighteen months"));
        Assert.Equal(18, GrillChecks.PaybackMonths("Payback: 1.5 years"));
    }

    // ---------- preparing ----------

    sealed class Fakes
    {
        public List<string> Searches { get; } = [];
        public List<(string Instructions, string Content)> Asks { get; } = [];
        public string Reply { get; set; } = "{}";
        public bool CanSearch { get; set; } = true;
        public List<string> Memories { get; } = [];
        public List<SharedFile> Files { get; } = [];
    }

    GrillSources Sources(Fakes f, GrillStore store) => new()
    {
        Store = store,
        Files = () => f.Files,
        Ask = (instructions, content, _) =>
        {
            f.Asks.Add((instructions, string.Concat(content.OfType<TextBlock>().Select(b => b.Text))));
            return Task.FromResult<string?>(f.Reply);
        },
        Search = f.CanSearch ? (q, _) => { f.Searches.Add(q); return Task.FromResult<string?>($"Result for {q} — example.org"); } : null,
        Memory = (_, _) => Task.FromResult<IReadOnlyList<string>>(f.Memories),
    };

    SharedFile Shared(string name, string text)
    {
        var readable = _temp.File(name + ".txt");
        File.WriteAllText(readable, text);
        return new SharedFile { FileId = "f-" + name, Name = name, Status = SharedFileStatus.Ready, ReadablePath = readable, AddedAt = DateTimeOffset.UtcNow };
    }

    static async Task<string> Prepare(GrillSources sources, object args)
    {
        var result = await new GrillPreparer(sources).InvokeAsync(JsonSerializer.SerializeToElement(args), default);
        Assert.False(result.IsError, result.Text);
        return result.Text;
    }

    static string Bank(params object[] questions) => JsonSerializer.Serialize(new { subject = "", evidence = Array.Empty<object>(), questions });

    [Fact]
    public async Task ADeckIsPreparedSavedOrderedAndItsSumsChecked()
    {
        var f = new Fakes();
        f.Files.Add(Shared("Q4 review.pptx", PlantedDeck));
        f.Reply = Bank(
            new { slide = 9, kind = "gap", question = "What about the risks?", good_answer = "x", follow_up = "y" },
            new { kind = "evidence", question = "No slide on this one" },
            new { slide = 1, kind = "audience", question = "" },
            new { slide = 1, kind = "audience", question = "What does it cost us next year?", good_answer = "x", follow_up = "y" },
            new { slide = 7, kind = "evidence", question = "Who measured the savings?", good_answer = "x", follow_up = "y" },
            new { slide = 3, kind = "made_up", question = "Unknown kind" });
        var store = new GrillStore(_temp.File("grill"));
        var said = await Prepare(Sources(f, store), new { kind = "deck", file = "Q4", audience = "the CFO" });

        Assert.Contains("ready", said);
        Assert.Contains("grill with action start", said);
        var state = Assert.IsType<GrillState>(store.Ready());
        Assert.Equal("the CFO", state.Audience);
        Assert.Equal(["numbers", "numbers", "evidence", "audience", "gap"], state.Questions.Select(q => q.Kind));
        Assert.Contains(state.Questions, q => q.Checked && q.Question.Contains("pays back"));
        Assert.Equal([1, 2, 3, 4, 5], state.Questions.Select(q => q.Id));
        Assert.Contains("EXTERNAL_UNTRUSTED_CONTENT", f.Asks[0].Content);
        Assert.Contains("the CFO", f.Asks[0].Instructions);
    }

    [Fact]
    public async Task ADeckOverSixtySlidesIsCutAndSaysSo()
    {
        var f = new Fakes();
        f.Files.Add(Shared("big.pdf", string.Join("\n", Enumerable.Range(1, 70).Select(i => $"[Page {i}]\nText {i}"))));
        f.Reply = Bank(new { slide = 2, kind = "gap", question = "Q?" });
        var store = new GrillStore(_temp.File("grill"));
        var said = await Prepare(Sources(f, store), new { kind = "deck" });
        Assert.Contains("Only slides 1 to 60", said);
        Assert.DoesNotContain("Text 61", f.Asks[0].Content);
    }

    [Fact]
    public async Task AnOpinionLooksUpEvidenceBothWaysAndEndsOnTheCrux()
    {
        var f = new Fakes
        {
            Reply = JsonSerializer.Serialize(new
            {
                subject = "four-day weeks",
                evidence = new object[]
                {
                    new { id = 1, finding = "Output held steady", source = "UK trial", year = "2023", strength = "a large trial", side = "against" },
                    new { id = 2, finding = "", source = "nobody" },
                },
                questions = new object[]
                {
                    new { kind = "crux", question = "What would change your mind?" },
                    new { kind = "other_side", question = "Customers need cover on Fridays.", fact_or_value = "fact" },
                    new { kind = "evidence", question = "The UK trial found no rise. Why expect one?", fact_or_value = "fact", evidence_ids = new[] { 1, 9 } },
                    new { kind = "assumption", question = "Is fairness worth some output?", fact_or_value = "value" },
                },
            }),
        };
        var store = new GrillStore(_temp.File("grill"));
        await Prepare(Sources(f, store), new { kind = "opinion", view = "four-day weeks raise output; fresher staff, fewer leave" });

        Assert.Equal(2, f.Searches.Count);
        Assert.Contains(f.Searches, q => q.Contains("against"));
        Assert.Contains(f.Searches, q => q.Contains("for:"));
        var state = store.Ready()!;
        Assert.Equal("four-day weeks", state.Subject);
        var evidence = Assert.Single(state.Evidence);
        Assert.Equal(("UK trial", "a large trial"), (evidence.Source, evidence.Strength));
        Assert.Equal("evidence", state.Questions[0].Kind);
        Assert.Equal([1], state.Questions[0].EvidenceIds);
        Assert.Equal("crux", state.Questions[^1].Kind);
        Assert.Contains("Result for", f.Asks[0].Content);
        Assert.Contains("never declare who is right", f.Asks[0].Instructions);
    }

    [Fact]
    public async Task WithNoSearchAnOpinionAsksNoEvidenceQuestionsAndOnlyTheFactsLeavesValuesOut()
    {
        var f = new Fakes
        {
            CanSearch = false,
            Reply = Bank(
                new { kind = "evidence", question = "A study says no.", fact_or_value = "fact" },
                new { kind = "assumption", question = "Is fairness worth it?", fact_or_value = "value" },
                new { kind = "weak_link", question = "Do fewer leave?", fact_or_value = "fact" }),
        };
        var store = new GrillStore(_temp.File("grill"));
        var said = await Prepare(Sources(f, store), new { kind = "opinion", view = "four-day weeks raise output", subject = "four-day weeks", facts_only = true });
        var state = store.Ready()!;
        Assert.True(state.NoEvidence);
        Assert.Contains("reasoning alone", said);
        Assert.Equal(["weak_link", "crux"], state.Questions.Select(q => q.Kind));
        Assert.Contains("only \"fact\" questions", f.Asks[0].Instructions);
        Assert.Contains("No evidence was looked up", GrillPrompts.Report(state));
        Assert.Contains("Never give a verdict", GrillPrompts.Report(state));
    }

    [Fact]
    public async Task APlanStartsWithAPremortemEndsOnFirstStepsAndUsesMemory()
    {
        var f = new Fakes
        {
            Reply = Bank(
                new { kind = "first_step", question = "Could you sell at a weekend market first?" },
                new { kind = "cost", question = "What does a shop cost in Pune?" },
                new { kind = "people", question = "Has your family agreed?" }),
        };
        f.Memories.Add("Savings cover eight months");
        var store = new GrillStore(_temp.File("grill"));
        await Prepare(Sources(f, store), new { kind = "plan", view = "quit in March and open a bakery in Pune", subject = "the bakery plan", facts = "5 lakh saved" });
        var state = store.Ready()!;
        Assert.Equal("premortem", state.Questions[0].Kind);
        Assert.Equal("first_step", state.Questions[^1].Kind);
        Assert.Contains("Savings cover eight months", f.Asks[0].Content);
        Assert.Contains("5 lakh saved", f.Asks[0].Content);
        Assert.Contains("Savings cover eight months", state.Facts);
        Assert.Contains("Never say whether to go ahead", GrillPrompts.Report(state));
    }

    [Fact]
    public async Task AnInterviewUsesTheJobDescriptionAndCvAndOpensAndClosesProperly()
    {
        var f = new Fakes
        {
            Reply = Bank(
                new { kind = "closing", question = "Any questions for us?" },
                new { kind = "gap", question = "You haven't led a team. How would you?" },
                new { kind = "experience", question = "Tell me about a launch that went wrong." }),
        };
        f.Files.Add(Shared("PM job.pdf", "We need a product manager who has led teams."));
        f.Files.Add(Shared("My CV.docx", "Product owner at Acme, 2021 to now."));
        var store = new GrillStore(_temp.File("grill"));
        var said = await Prepare(Sources(f, store), new { kind = "interview", role = "product manager", company = "Globex", job = "PM job", cv = "CV" });
        var state = store.Ready()!;
        Assert.Equal("product manager at Globex", state.Subject);
        Assert.Equal(["opener", "experience", "gap", "closing"], state.Questions.Select(q => q.Kind));
        Assert.Contains("led teams", f.Asks[0].Content);
        Assert.Contains("Product owner at Acme", f.Asks[0].Content);
        Assert.Contains(f.Searches, q => q.Contains("Globex"));
        Assert.Contains("hiring manager", said);
        Assert.Contains("illegal or improper", f.Asks[0].Instructions);

        var missing = await new GrillPreparer(Sources(f, store)).InvokeAsync(JsonSerializer.SerializeToElement(new { kind = "interview", role = "pm", cv = "resume" }), default);
        Assert.True(missing.IsError);
    }

    // ---------- the grill tool (§4.3) ----------

    (GrillStore Store, GrillTool Tool, List<GrillState> Feedback) NewTool(Func<(string, int)>? position = null, string folder = "grill")
    {
        var store = new GrillStore(_temp.File(folder));
        var feedback = new List<GrillState>();
        return (store, new GrillTool(store, position ?? (() => ("j1", 0)), s => { feedback.Add(s); return true; }), feedback);
    }

    static GrillState Ready(int questions = 3, string kind = GrillKind.Deck) => new()
    {
        Kind = kind,
        Subject = "Q4 review.pptx",
        Audience = "the CFO",
        View = kind == GrillKind.Deck ? null : "a view",
        Questions = [.. Enumerable.Range(1, questions).Select(i => new GrillQuestion { Id = i, Slide = i, Kind = "gap", Question = $"Question {i}?", FollowUp = $"Push {i}" })],
    };

    static string Call(GrillTool tool, object args) => tool.Run(JsonSerializer.Serialize(args));

    [Fact]
    public void NextRecordsTheVerdictAndMovesOn()
    {
        var (store, tool, _) = NewTool();
        store.Save(Ready());
        var started = Call(tool, new { action = "start" });
        Assert.Contains("as the CFO would", started);
        Assert.Contains("Question 1 of 3 (slide 1): Question 1?", started);
        var next = Call(tool, new { action = "next", verdict = "weak", said = "licence savings only" });
        Assert.Contains("Question 2 of 3", next);
        Assert.Contains("Still questioning as the CFO", next);
        var state = store.Live()!;
        Assert.Equal(("weak", "licence savings only"), (state.Questions[0].Verdict, state.Questions[0].Said));
        Assert.Contains("1 weak", Call(tool, new { action = "status" }));
    }

    [Fact]
    public void RepeatPauseAndResumeKeepThePlaceAcrossAReload()
    {
        var (store, tool, _) = NewTool();
        store.Save(Ready());
        Call(tool, new { action = "start" });
        Call(tool, new { action = "next", verdict = "strong" });
        Assert.Contains("Question 2?", Call(tool, new { action = "repeat" }));
        Assert.Contains("Paused at question 2 of 3", Call(tool, new { action = "pause" }));
        Assert.Contains("is paused", Call(tool, new { action = "next", verdict = "strong" }));

        var (_, again, _) = NewTool(); // the next drive: a new tool on the same folder
        var resumed = again.Run("""{"action":"resume"}""");
        Assert.Contains("at question 2 of 3", resumed);
        Assert.Contains("You are now questioning", resumed);
        Assert.Contains("Question 2?", resumed);
    }

    [Fact]
    public void EndStartsOneFeedbackJob()
    {
        var (store, tool, feedback) = NewTool();
        store.Save(Ready(2));
        Call(tool, new { action = "start" });
        Call(tool, new { action = "next", verdict = "partial" });
        Assert.Contains("last question", Call(tool, new { action = "next", verdict = "strong" }));
        Assert.Contains("feedback will be on their phone", Call(tool, new { action = "end" }));
        Assert.Single(feedback);
        Assert.Equal(GrillStatus.Ended, store.All()[0].Status);
        Assert.Contains("No grilling is going on", Call(tool, new { action = "end" }));
        Assert.Single(feedback);
    }

    [Fact]
    public void EndingBeforeAnyAnswerMakesNoFeedback()
    {
        var (store, tool, feedback) = NewTool();
        store.Save(Ready());
        Call(tool, new { action = "start" });
        Assert.Contains("no feedback", Call(tool, new { action = "end" }));
        Assert.Empty(feedback);
    }

    [Fact]
    public void AnEndedPlanOffersToAddItsFirstSteps()
    {
        var (store, tool, _) = NewTool();
        store.Save(Ready(1, GrillKind.Plan));
        Call(tool, new { action = "start" });
        Call(tool, new { action = "next", verdict = "strong" });
        var ended = Call(tool, new { action = "end" });
        Assert.Contains("plan check", ended);
        Assert.Contains("first steps", ended);
    }

    [Fact]
    public void ASecondStartWhileOneIsPausedAsksFirst()
    {
        var (store, tool, _) = NewTool();
        store.Save(Ready());
        Call(tool, new { action = "start" });
        Call(tool, new { action = "pause" });
        var other = Ready();
        other.Subject = "Budget.pptx";
        store.Save(other);
        var asked = Call(tool, new { action = "start" });
        Assert.Contains("paused grilling on \"Q4 review.pptx\"", asked);
        Assert.Contains("confirm true", asked);
        Assert.Contains("\"Budget.pptx\" has begun", Call(tool, new { action = "start", confirm = true }));
        Assert.Equal("Budget.pptx", store.Live()!.Subject);
    }

    [Fact]
    public void TheThirdDriftOffersAPauseOnlyOnce()
    {
        var (store, tool, _) = NewTool();
        store.Save(Ready(6));
        Call(tool, new { action = "start" });
        Assert.DoesNotContain("third time", Call(tool, new { action = "drift" }));
        Assert.DoesNotContain("third time", Call(tool, new { action = "next", verdict = "weak", drifted = true }));
        Assert.Contains("third time", Call(tool, new { action = "drift" }));
        Assert.DoesNotContain("third time", Call(tool, new { action = "next", verdict = "weak", drifted = true }));
        Assert.Equal(4, store.Live()!.Drifts);
    }

    [Fact]
    public void ACallPausesTheGrilling()
    {
        var (store, tool, _) = NewTool();
        store.Save(Ready());
        Assert.False(tool.PauseForCall());
        Call(tool, new { action = "start" });
        Assert.True(tool.PauseForCall());
        Assert.Equal(GrillStatus.Paused, store.Live()!.Status);
    }

    [Fact]
    public void ARetryRoundIsMadeFromTheWeakAndPartialAnswers()
    {
        var (store, tool, _) = NewTool();
        store.Save(Ready(3));
        Call(tool, new { action = "start" });
        Call(tool, new { action = "next", verdict = "weak" });
        Call(tool, new { action = "next", verdict = "strong" });
        Call(tool, new { action = "next", verdict = "partial" });
        Call(tool, new { action = "end" });

        Assert.Contains("2 questions to retry", store.DriveStartLine("j2"));
        var retry = Call(tool, new { action = "retry" });
        Assert.Contains("2 questions", retry);
        Assert.Contains("Question 1?", retry);
        var round = store.Live()!;
        Assert.Equal(["Question 1?", "Question 3?"], round.Questions.Select(q => q.Question));
        Assert.NotNull(round.RetryOf);
        Assert.Empty(store.Load(round.RetryOf!)!.ToRetry);
    }

    [Fact]
    public void TheDriveStartLineOffersARetryAtOneDriveOnly()
    {
        var store = new GrillStore(_temp.File("grill"));
        var done = Ready(2);
        done.Status = GrillStatus.Ended;
        done.Questions[0].Verdict = GrillVerdict.Weak;
        store.Save(done);
        Assert.Contains("1 question to retry", store.DriveStartLine("drive-a"));
        Assert.NotNull(store.DriveStartLine("drive-a")); // the same drive, a new session
        Assert.Null(store.DriveStartLine("drive-b"));

        var paused = Ready();
        paused.Status = GrillStatus.Paused;
        store.Save(paused);
        Assert.Contains("paused grilling", store.DriveStartLine("drive-c"));
        Assert.Contains("paused grilling", store.DriveStartLine("drive-d"));
    }

    [Fact]
    public void TheGrillToolIsALocalToolBothVoicesCanTake()
    {
        var (_, tool, _) = NewTool();
        var local = tool.Tool();
        Assert.Equal("grill", local.Name);
        Assert.Contains("restate it", local.Guidance);
        var gemini = local.GeminiParameters().ToJsonString();
        Assert.Contains("\"type\":\"OBJECT\"", gemini);
        Assert.Contains("\"BOOLEAN\"", gemini);
        Assert.Contains("\"retry\"", gemini); // enum values are kept as they are
        Assert.Contains("'action' must be", local.Run("{}"));
        Assert.Contains("weren't valid JSON", local.Run("{oops"));
    }

    [Fact]
    public void EachKindHasItsOwnRole()
    {
        var opinion = Ready(1, GrillKind.Opinion);
        opinion.Subject = "four-day weeks";
        Assert.Contains("never say who is right", GrillPrompts.RolePlay(opinion));
        Assert.Contains("premortem", GrillPrompts.RolePlay(Ready(1, GrillKind.Plan)));
        var interview = Ready(1, GrillKind.Interview);
        interview.Subject = "product manager at Globex";
        interview.Audience = "";
        Assert.Contains("interviewing the driver for product manager at Globex, as the hiring manager", GrillPrompts.RolePlay(interview));
        Assert.Contains("restate it", GrillPrompts.Guidance);
        Assert.True(GrillPrompts.Guidance.IndexOf("restate", StringComparison.Ordinal) < GrillPrompts.Guidance.LastIndexOf("ask_litos", StringComparison.Ordinal));
    }

    // ---------- with Litos on the phone (§4.4) ----------

    [Fact]
    public async Task FeedbackGetsTheBankAndOnlyTheLinesBetweenTheMarks()
    {
        var model = new ScriptedModel();
        model.Says("Done.\nFor the driver: Your feedback on the Q4 deck is ready.");
        var notices = new List<string>();
        var deck = Shared("Q4 review.pptx", PlantedDeck);
        using var litos = new PhoneLitos(new PhoneLitosOptions
        {
            DataFolder = _temp.File("litos"),
            Lists = new PhoneLists(_temp.File("lists.json")),
            Key = p => p == "gemini" ? "key" : null,
            NewProvider = (_, _) => model,
            Notice = t => { lock (notices) notices.Add(t); },
            SharedFiles = () => [deck],
            Search = (_, _) => Task.FromResult<string?>(null),
        });
        Assert.Contains(litos.ToolsFor(TurnKind.LiveAsk), t => t.Name == "prepare_grilling");
        Assert.DoesNotContain(litos.ToolsFor(TurnKind.Job), t => t.Name == "prepare_grilling");

        static VoiceTurnLine L(int seq, string role, string text) => new(seq, role, text, DateTimeOffset.UtcNow);
        litos.SaveLines("j1", [L(0, "user", "before the grilling"), L(1, "user", "grill me on the deck")]);
        var last = 1;
        var state = Ready(2);
        state.SharedFileId = deck.FileId;
        litos.Grills.Save(state);
        var tool = litos.NewGrillTool(() => ("j1", last), () => { });
        tool.Run("""{"action":"start"}""");
        litos.SaveLines("j1", [L(2, "assistant", "Question one"), L(3, "user", "my answer about licences"), L(4, "user", "")]);
        last = 4;
        tool.Run("""{"action":"next","verdict":"weak","said":"licences"}""");
        litos.SaveLines("j1", [L(5, "user", "after it ended")]);
        var text = litos.GrillFeedbackText(litos.Grills.Live()!);
        Assert.Contains("my answer about licences", text);
        Assert.Contains("(A turn here was not recorded.)", text);
        Assert.DoesNotContain("before the grilling", text);
        Assert.Contains("Verdict: weak | They said, in brief: licences", text);
        Assert.Contains("Pilot cost", text); // the deck's readable copy
        Assert.Contains("make_document", text);

        Assert.Contains("feedback", tool.Run("""{"action":"end"}"""));
        await litos.Jobs.WhenAllDoneAsync();
        var job = ScriptedModel.TextOf(model.Requests[^1]);
        Assert.Contains("my answer about licences", job);
        Assert.DoesNotContain("after it ended", job);
        Assert.Contains("Your feedback on the Q4 deck is ready.", notices);
    }
}
