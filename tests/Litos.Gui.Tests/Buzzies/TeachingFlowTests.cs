using Litos.Agent.Streaming;
using Litos.Gui.Buzzies;
using Litos.Gui.Buzzies.Learning;
using Litos.Office;
using Litos.Office.Learning;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// The Teach Buzzy wizard's rules (design §3 TeachingFlow), with no window: questions only the user
/// can answer, a replay against the example, a test on a file the skill hasn't seen, the user's own
/// "I checked the output", and a change to anything throwing away a test of the old plan.
/// </summary>
public class TeachingFlowTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
    private const string Completed = "Only rows where Status is Completed";
    private const string AtLeast100 = "Only rows where Amount is at least 100";

    private static LearningAnalysis SpecAnalysis() => SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);

    /// <summary>The spec's four rows: "not Cancelled" and "Amount at least 100" both explain them,
    /// so the row rule is a question.</summary>
    private static TeachingFlow SpecFlow() =>
        TeachingFlow.From(SpecAnalysis(), LearningReply.Fallback(SpecAnalysis().Candidates, "Sales_Final.xlsx"), "test-model");

    private static TeachingFlow Answered(string rule = Completed)
    {
        var flow = SpecFlow();
        flow.Choose("filter:rows", OptionId(flow, rule));
        return flow;
    }

    private static string OptionId(TeachingFlow flow, string description) =>
        flow.Candidates.Slot("filter:rows")!.Options.Single(o => o.Description == description).Id;

    private static async Task<TeachingFlow> Tested(TempDir temp, LoadedInput? fresh = null)
    {
        var flow = Answered();
        await flow.TestAsync(fresh ?? LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);
        return flow;
    }

    [Fact]
    public void AnAmbiguousRule_IsAQuestion_AndBlocksTesting()
    {
        var flow = SpecFlow();

        Assert.Equal(TeachingState.NeedsClarification, flow.State);
        Assert.False(flow.CanTest);
        var question = Assert.Single(flow.Questions);
        Assert.Equal("filter:rows", question.SlotId);
        Assert.False(question.Answered);
        Assert.Contains(question.Options, o => o.Description == AtLeast100);
    }

    [Fact]
    public void TheModelsChoice_PreselectsAnOption_ButDoesNotAnswerTheQuestion()
    {
        var analysis = SpecAnalysis();
        var amountId = analysis.Candidates.Slot("filter:rows")!.Options.Single(o => o.Description == AtLeast100).Id;
        var reply = LearningReply.Parse(
            $$"""
            {"skillName":"monthly-sales","title":"Monthly sales","selection":{"filter:rows":"{{amountId}}"},
             "questions":[{"decision":"filter:rows","text":"Did you drop cancelled orders, or small ones?"}]}
            """,
            analysis.Candidates, "Sales_Final.xlsx");

        var flow = TeachingFlow.From(analysis, reply, "m");

        var question = Assert.Single(flow.Questions);
        Assert.Equal("Did you drop cancelled orders, or small ones?", question.Text);
        Assert.False(question.Answered);
        Assert.Equal(OptionId(flow, AtLeast100), flow.ChosenId(flow.Candidates.Slot("filter:rows")!));
        Assert.Equal(TeachingState.NeedsClarification, flow.State);
    }

    [Fact]
    public void AnsweringTheQuestion_ReplaysTheRules_AndAllowsATest()
    {
        var flow = Answered();

        Assert.True(Assert.Single(flow.Questions).Answered);
        Assert.True(flow.Replay!.Matches);
        Assert.Equal(TeachingState.ReplayPassed, flow.State);
        Assert.True(flow.CanTest);
        Assert.False(flow.CanSave);
    }

    [Fact]
    public void ChoosingAnotherRule_ReAssemblesThePlan()
    {
        var flow = Answered(Completed);
        var before = flow.Plan!.Plan;

        flow.Choose("filter:rows", OptionId(flow, AtLeast100));

        Assert.NotEqual(before, flow.Plan!.Plan);
        Assert.Contains(flow.Plan.Plan.Steps.OfType<Litos.Office.Plan.FilterStep>(), f => f.Column == "Amount");
        Assert.True(flow.Replay!.Matches);
    }

    [Fact]
    public void ChoosingSomethingThatIsntAnOption_IsRefused()
    {
        var flow = SpecFlow();

        Assert.Throws<ArgumentException>(() => flow.Choose("filter:rows", "f999"));
        Assert.Throws<ArgumentException>(() => flow.Choose("nonsense", "f1"));
    }

    [Theory]
    [InlineData(TeachingName.SkillName, "Monthly Sales!")]
    [InlineData(TeachingName.FileNamePattern, "report.csv")]
    [InlineData(TeachingName.FileNamePattern, "../outside {date}.xlsx")]
    [InlineData(TeachingName.OutputSheet, "a/b")]
    public void AnUnusableName_IsReported_AndBlocksTesting_UntilFixed(TeachingName field, string bad)
    {
        var flow = Answered();
        var good = flow.NameText(field);

        Assert.NotNull(flow.Rename(field, bad));
        Assert.Equal(bad, flow.NameText(field));
        Assert.False(flow.CanTest);

        Assert.Null(flow.Rename(field, good));
        Assert.True(flow.CanTest);
    }

    [Fact]
    public void AGoodName_GoesIntoThePlan()
    {
        var flow = Answered();

        Assert.Null(flow.Rename(TeachingName.SkillName, "monthly-sales"));
        Assert.Null(flow.Rename(TeachingName.FileNamePattern, "Sales {period}.xlsx"));
        Assert.Null(flow.Rename(TeachingName.OutputSheet, "By region"));

        Assert.Equal("monthly-sales", flow.Plan!.Plan.SkillId);
        Assert.Equal("Sales {period}.xlsx", flow.Plan.Plan.Output.FileNamePattern);
        Assert.Equal("By region", flow.Plan.Plan.Steps.OfType<Litos.Office.Plan.WriteWorkbookStep>().Single().Sheet);
        Assert.True(flow.Replay!.Matches);
    }

    [Fact]
    public async Task TheFileYouTaughtFrom_IsNotATest()
    {
        var flow = Answered();

        Assert.NotNull(flow.RefuseTestInput(flow.Analysis.Source));
        Assert.NotNull(flow.RefuseTestInput(flow.Analysis.Example with { FileName = "renamed.xlsx" }));
        var ex = await Assert.ThrowsAsync<OfficeFileException>(() => flow.TestAsync(flow.Analysis.Source, "unused", Now, default));
        Assert.Contains("taught from", ex.Message);
        Assert.Null(flow.Test);
    }

    [Fact]
    public async Task TestingBeforeTheQuestionIsAnswered_IsRefused()
    {
        var flow = SpecFlow();

        await Assert.ThrowsAsync<InvalidOperationException>(() => flow.TestAsync(LearningFiles.SalesFresh(), "unused", Now, default));
    }

    [Fact]
    public async Task APassingTest_StillNeedsTheUserToCheckTheOutput()
    {
        using var temp = new TempDir();
        var flow = Answered();
        flow.OutputChecked = true; // before a test: means nothing
        Assert.False(flow.OutputChecked);

        var test = await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);

        Assert.True(test.Passed);
        Assert.True(File.Exists(test.Result.OutputPath));
        Assert.Equal(TeachingState.TestPassed, flow.State);
        Assert.False(flow.CanSave);
        flow.OutputChecked = true;
        Assert.True(flow.CanSave);
    }

    [Fact]
    public async Task AFailingTest_IsNotLearnedYet_AndCantBeSaved()
    {
        using var temp = new TempDir();
        var unknown = LoadedInput.FromBytes("Sales_Jan.xlsx", LearningFiles.Sheet("Sales", ["Region", "Amount", "Status"],
            ["North", 10m, "Completed"], ["South", 20m, "Pending"]));

        var flow = await Tested(temp, unknown);

        Assert.False(flow.Test!.Passed);
        Assert.Null(flow.Test.Result.OutputPath);
        Assert.Equal(TeachingState.TestFailed, flow.State);
        flow.OutputChecked = true;
        Assert.False(flow.CanSave);
        Assert.True(flow.CanTest); // another file can still be tried
    }

    [Fact]
    public async Task AnyChangeAfterATest_ThrowsTheTestAway()
    {
        using var temp = new TempDir();
        var flow = await Tested(temp);
        flow.OutputChecked = true;

        flow.Choose("filter:rows", OptionId(flow, AtLeast100));

        Assert.Null(flow.Test);
        Assert.False(flow.OutputChecked);
        Assert.Equal(TeachingState.ReplayPassed, flow.State);

        flow = await Tested(temp);
        flow.OutputChecked = true;
        flow.Rename(TeachingName.SkillName, "other-name");
        Assert.Null(flow.Test);
        Assert.False(flow.CanSave);
    }

    [Fact]
    public async Task Save_WritesAnApprovedLearnedSkill_ThatLoads()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(Path.Combine(temp.Path, "buzzies"));
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        var flow = await Tested(temp);
        flow.Rename(TeachingName.SkillName, "monthly-sales");
        await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out2"), Now, default);
        flow.OutputChecked = true;

        var saved = flow.Save(new LearnedSkillStore(store), profile.Id, Now);

        Assert.Equal(("monthly-sales", 1), (saved.Name, saved.Version));
        Assert.Equal(TeachingState.Approved, flow.State);
        var loaded = new LearnedSkillStore(store).Load(profile.Id, "monthly-sales", 1);
        Assert.Null(loaded.Error);
        Assert.Equal(flow.Test!.InputSha256, loaded.Skill!.Manifest.Approval.TestInputSha256);
        Assert.Equal("test-model", loaded.Skill.Manifest.Model);
        Assert.Equal(flow.Analysis.Source.Sha256, loaded.Skill.Manifest.Input.Sha256);
        Assert.Throws<InvalidOperationException>(() => flow.Choose("filter:rows", OptionId(flow, Completed)));
    }

    [Fact]
    public void Save_BeforeAPassingCheckedTest_IsRefused()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(temp.Path);

        Assert.Throws<InvalidOperationException>(() => Answered().Save(new LearnedSkillStore(store), "nobody", Now));
    }

    [Fact]
    public async Task FilesLitosCantLearn_AreUnsupported_AndNeverReachTheModel()
    {
        var analysis = SpecAnalysis() with { Candidates = CandidateSet.Blocked(["Region"], "Some rows were left out by hand.") };
        var provider = new ThrowingChatProvider(new InvalidOperationException("must not be called"));

        var flow = await TeachingFlow.LearnAsync(analysis, provider, "m", default);

        Assert.Empty(provider.Requests);
        Assert.Equal(TeachingState.Unsupported, flow.State);
        Assert.Equal(["Some rows were left out by hand."], flow.Blockers);
        Assert.False(flow.CanTest);
        Assert.Null(flow.Plan);
    }

    [Fact]
    public async Task LearnAsync_AsksTheGivenModel_AndUsesItsNames()
    {
        var provider = new ScriptedChatProvider();
        provider.Enqueue(new TextDelta("""{"skillName":"monthly-regional-sales","title":"Monthly regional sales","objective":"Sales by region."}"""));

        var flow = await TeachingFlow.LearnAsync(SpecAnalysis(), provider, "buzzy-model", default);

        Assert.Equal("buzzy-model", Assert.Single(provider.Requests).Model);
        Assert.Equal("monthly-regional-sales", flow.Names.SkillId);
        Assert.Equal("buzzy-model", flow.Model);
    }

    [Fact]
    public async Task CancellingWhileLearning_Propagates()
    {
        var provider = new ScriptedChatProvider { Delay = TimeSpan.FromSeconds(10) };
        provider.Enqueue(new TextDelta("{}"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TeachingFlow.LearnAsync(SpecAnalysis(), provider, "m", cts.Token));
    }

    [Fact]
    public void TestOutput_GoesUnderTeachTests_NotReports()
    {
        var dir = TeachingFlow.TestOutputDir(Path.Combine("w"), Now);

        Assert.Equal("teach-tests", Path.GetFileName(Path.GetDirectoryName(dir)));
        Assert.Matches(@"^\d{8}-\d{6}$", Path.GetFileName(dir));
    }
}
