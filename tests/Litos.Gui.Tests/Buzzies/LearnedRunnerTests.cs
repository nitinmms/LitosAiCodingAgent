using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.Agent.Streaming;
using Litos.Agent.Tools;
using Litos.Gui.Buzzies;
using Litos.Gui.Buzzies.Learning;
using Litos.Gui.Buzzies.Routines;
using Litos.Gui.Buzzies.Workflows;
using Litos.Gui.Tests.Fakes;
using Litos.Host;
using Litos.Office.Learning;
using Litos.Tools.Shell;
using Microsoft.Data.Sqlite;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// A learned Excel routine run through <see cref="BuzzyRunExecutor"/> (design §3: the learned branch
/// comes before the model check, so a learned routine runs with no model and never reaches the
/// provider). Proves the "no LLM" claim by giving the executor a provider that throws if it is called.
/// </summary>
public sealed class LearnedRunnerTests : IDisposable
{
    private static readonly DateTimeOffset Now = Routines.Monday9;
    private readonly TempDir _temp = new();
    private readonly BuzzyStore _store;
    private readonly BuzzyProfile _buzzy;
    private readonly BuzzyDb _db;
    private readonly ThrowingChatProvider _provider = new(new InvalidOperationException("the model must not be called"));

    public LearnedRunnerTests()
    {
        _store = new BuzzyStore(_temp.Path);
        _buzzy = _store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        _db = new BuzzyDb(_store.DatabasePath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>A watched folder inside the Buzzy's workspace, which the guard allows with no grant.</summary>
    private string Inbox(string name = "inbox")
    {
        var folder = Path.Combine(_store.WorkspaceOf(_buzzy.Id), name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>A folder outside the workspace, which needs a grant.</summary>
    private string OutsideInbox(string name = "elsewhere")
    {
        var folder = Path.Combine(_temp.Path, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Teaches the skill from the fixture pair and saves it as version 1.</summary>
    private WorkflowVersion Teach(string name = "monthly-regional-sales")
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);
        var draft = LearningReply.Fallback(analysis.Candidates, "Sales_Final.xlsx");
        var (assembled, _) = SkillLearner.Assemble(analysis, draft.Selection,
            SkillLearner.DefaultNames(analysis, draft) with { SkillId = name });
        var learned = new LearnedSkillDraft(name, "Totals completed sales by region.", "Produce the monthly regional sales report.",
            ["Amounts are rupees."], assembled.Plan, assembled.Validation, analysis.Template, analysis.Layout,
            new LearnedFileFacts("Sales_Raw.xlsx", analysis.Source.Sha256, "Sales", ["Region", "Amount", "Status"], 4),
            new LearnedFileFacts("Sales_Final.xlsx", analysis.Example.Sha256, "Summary", ["Region", "Total Sales"], 3),
            "test-model", analysis.Prompt.SharedPayload, Now, "fresh-sha", "Report written");
        return new LearnedSkillStore(_store).Save(_buzzy.Id, learned, Now);
    }

    /// <summary>Teaches the Word report from its fixture, every question answered, and saves it.</summary>
    private WorkflowVersion TeachWord(string name = "monthly-sales-report")
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesReport(), null);
        var flow = TeachingFlow.From(analysis, LearningReply.Fallback(analysis.Candidates, "Sales Report.docx"), "test-model");
        flow.Choose("filter:rows", flow.Candidates.Slot("filter:rows")!.Options.Single(o => o.Description == "Only rows where Status is Completed").Id);
        flow.Choose("field:f1", "d1");
        flow.Choose("field:f3", "v1");
        flow.Rename(TeachingName.SkillName, name);
        flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(_temp.Path, "teach-out"), Now, default).GetAwaiter().GetResult();
        flow.OutputChecked = true;
        return flow.Save(new LearnedSkillStore(_store), _buzzy.Id, Now);
    }

    [Fact]
    public async Task ALearnedWordRoutine_RunsWithNoModel_AndWritesTheReport()
    {
        TeachWord();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);

        var outcome = await Executor(model: "").RunAsync(Request(LearnedRoutine(inbox, "monthly-sales-report")), default);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Empty(_provider.Requests);
        var output = Assert.Single(outcome.Outputs);
        Assert.EndsWith(".docx", output);
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(Path.Combine(_store.WorkspaceOf(_buzzy.Id), output), false);
        var text = string.Join('\n', doc.MainDocumentPart!.Document!.Body!.Descendants<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().Select(p => p.InnerText));
        Assert.Contains("Completed sales came to ₹250.00 across 3 regions.", text);
        Assert.Contains("East", text);
        Assert.DoesNotContain("₹40.00", text);
    }

    [Fact]
    public async Task ALearnedWordRoutine_OnAnUnknownStatus_PublishesNothing()
    {
        TeachWord();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"),
            LearningFiles.Sheet("Sales", ["Region", "Amount", "Status"], ["North", 1m, "Completed"], ["North", 2m, "Refunded"]));

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(inbox, "monthly-sales-report")), default);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Empty(outcome.Outputs);
        Assert.Contains("Refunded", outcome.Error);
    }

    [Fact]
    public async Task ALearnedDeckRoutine_RunsWithNoModel_AndWritesTheDeck()
    {
        var flow = PowerPointLearningTests.Answered();
        flow.Rename(TeachingName.SkillName, "monthly-review");
        await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(_temp.Path, "teach-out"), Now, default);
        flow.OutputChecked = true;
        flow.Save(new LearnedSkillStore(_store), _buzzy.Id, Now);
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);

        var outcome = await Executor(model: "").RunAsync(Request(LearnedRoutine(inbox, "monthly-review")), default);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Empty(_provider.Requests);
        var output = Assert.Single(outcome.Outputs);
        Assert.EndsWith(".pptx", output);
        using var deck = DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(Path.Combine(_store.WorkspaceOf(_buzzy.Id), output), false);
        var text = string.Join(' ', deck.PresentationPart!.SlideParts.SelectMany(s => s.Slide!.Descendants<DocumentFormat.OpenXml.Drawing.Paragraph>()).Select(p => p.InnerText));
        Assert.Contains("Completed sales came to ₹250.00 across 3 regions.", text);
    }

    private Routine LearnedRoutine(string folder, string name = "monthly-regional-sales", int version = 1) =>
        Routines.Manual(_buzzy.Id, Now, "Monthly sales") with
        {
            SkillName = name,
            SkillVersion = version,
            InputFolder = folder,
            InputPattern = "*.xlsx",
            OnlyUnprocessed = true,
        };

    private RunRequest Request(Routine routine) => new(_buzzy, routine, Guid.NewGuid().ToString("n"), Now);

    private BuzzyRunExecutor Executor(string model = "") => new(_ => Task.FromResult(new BuzzyRunEnvironment(
        new AgentLoopFactory(new FakeTranscriptStore(), new ContextAccountant(), new NoopPrompt(), new Compactor(new CompactionSettings())),
        new ToolRegistry([]), _provider, model, 200_000, new FakeTranscriptStore(),
        new BuzzyToolContext(_store, new PendingApprovalStore()))), _db);

    private sealed class NoopPrompt : ISystemPromptProvider
    {
        public Task<SystemPromptSections?> BuildAsync(ToolRegistry tools, string? workingDirectory, CancellationToken ct) =>
            Task.FromResult<SystemPromptSections?>(new SystemPromptSections("id", "tools", "rules", null, [], "footer"));
    }

    [Fact]
    public async Task ALearnedRoutine_RunsWithNoModelAndWritesTheReport()
    {
        Teach();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);

        var outcome = await Executor(model: "").RunAsync(Request(LearnedRoutine(inbox)), default);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
        Assert.Empty(_provider.Requests); // the provider throws if called, and was never called
        Assert.Null(outcome.Error);
        var output = Assert.Single(outcome.Outputs);
        Assert.StartsWith("reports/", output);
        Assert.True(File.Exists(Path.Combine(_store.WorkspaceOf(_buzzy.Id), output)));
        Assert.Equal(0, outcome.InputTokens + outcome.OutputTokens);
        Assert.Contains("3 row(s)", outcome.Summary);
    }

    [Fact]
    public async Task TheWrittenReport_HoldsTheLearnedNumbers()
    {
        Teach();
        var inbox = Inbox();
        // East 50, North 120, South 80 completed; the South 40 is Cancelled and must not appear.
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(inbox)), default);

        var path = Path.Combine(_store.WorkspaceOf(_buzzy.Id), Assert.Single(outcome.Outputs));
        using var workbook = new ClosedXML.Excel.XLWorkbook(path);
        var sheet = workbook.Worksheets.Single();
        var body = sheet.CellsUsed().Select(c => c.GetFormattedString()).ToList();
        Assert.Contains("East", body);
        Assert.Contains("50", body);
        Assert.Contains("120", body);
        Assert.Contains("80", body);
        Assert.DoesNotContain("40", body);
    }

    [Fact]
    public async Task ASuccessfulRun_MarksTheFileProcessed_SoTheNextRunHasNothingToDo()
    {
        Teach();
        var inbox = Inbox();
        var file = Path.Combine(inbox, "Sales_Dec.xlsx");
        File.WriteAllBytes(file, LearningFiles.SalesFresh().Bytes);
        var routine = LearnedRoutine(inbox);

        var first = await Executor().RunAsync(Request(routine), default);
        var second = await Executor().RunAsync(Request(routine), default);

        Assert.Equal(RunStatus.Succeeded, first.Status);
        Assert.Equal(RunStatus.Skipped, second.Status);
        Assert.Contains("No new file", second.Error);
        Assert.True(_db.IsProcessed(routine.Id, Litos.Gui.Buzzies.Learning.LoadedInput.FromPath(file).Sha256));
    }

    [Fact]
    public async Task AnEmptyInbox_IsSkipped_NotFailed()
    {
        Teach();

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(Inbox())), default);

        Assert.Equal(RunStatus.Skipped, outcome.Status);
        Assert.Contains("No new file", outcome.Error);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task TwoCandidateFiles_Fail_AndNameThem()
    {
        Teach();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Nov.xlsx"), LearningFiles.SalesFresh().Bytes);
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(inbox)), default);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Contains("Sales_Dec.xlsx", outcome.Error);
        Assert.Contains("Sales_Nov.xlsx", outcome.Error);
        Assert.Contains("Move or delete the extras", outcome.Error);
    }

    [Fact]
    public async Task ChangedColumns_Fail_WithALayoutMessage()
    {
        Teach();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"),
            LearningFiles.Sheet("Sales", ["Region", "Value", "Status"], ["North", 100m, "Completed"]));

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(inbox)), default);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Contains("layout changed", outcome.Error);
        // A failure never marks the file, so fixing it and re-running works.
        var routine = LearnedRoutine(inbox);
        Assert.False(_db.IsProcessed(routine.Id, Litos.Gui.Buzzies.Learning.LoadedInput.FromPath(
            Path.Combine(inbox, "Sales_Dec.xlsx")).Sha256));
    }

    [Fact]
    public async Task AnUnknownStatusValue_Fails_AndPublishesNothing()
    {
        Teach();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"),
            LearningFiles.Sheet("Sales", ["Region", "Amount", "Status"], ["North", 100m, "Awaited"]));

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(inbox)), default);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Contains("Awaited", outcome.Error);
    }

    [Fact]
    public async Task AWatchFolderOutsideTheWorkspaceOrGrants_IsRefused()
    {
        Teach();
        var outside = OutsideInbox();

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(outside)), default);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Contains("refused", outcome.Error);
    }

    [Fact]
    public async Task AGrantedFolder_IsAccepted()
    {
        Teach();
        var outside = OutsideInbox();
        File.WriteAllBytes(Path.Combine(outside, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);
        _store.Grant(_buzzy.Id, outside, canWrite: false);
        var buzzy = _store.Get(_buzzy.Id)!;

        var outcome = await Executor().RunAsync(new RunRequest(buzzy, LearnedRoutine(outside), Guid.NewGuid().ToString("n"), Now), default);

        Assert.Equal(RunStatus.Succeeded, outcome.Status);
    }

    [Fact]
    public async Task ATamperedWorkflow_RefusesToRun()
    {
        Teach();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);
        var planPath = Path.Combine(new LearnedSkillStore(_store).SidecarOf(_buzzy.Id, "monthly-regional-sales", 1),
            LearnedSkillStore.PlanFile);
        File.AppendAllText(planPath, " ");

        var outcome = await Executor().RunAsync(Request(LearnedRoutine(inbox)), default);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Contains("changed after it was approved", outcome.Error);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task ALearnedRoutine_NeedsTheDatabase_AndSaysSo()
    {
        Teach();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);
        var executor = new BuzzyRunExecutor(_ => Task.FromResult(new BuzzyRunEnvironment(
            new AgentLoopFactory(new FakeTranscriptStore(), new ContextAccountant(), new NoopPrompt(), new Compactor(new CompactionSettings())),
            new ToolRegistry([]), _provider, "", 200_000, new FakeTranscriptStore(),
            new BuzzyToolContext(_store, new PendingApprovalStore()))), database: null);

        var outcome = await executor.RunAsync(Request(LearnedRoutine(inbox)), default);

        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Contains("routines database", outcome.Error);
    }

    [Fact]
    public async Task ANonLearnedPinnedWorkflow_StillTakesTheModelPath()
    {
        new WorkflowStore(_store).Save(_buzzy.Id, "notes", "d", "## Steps\n1. Do the thing.", Now);
        var routine = Routines.Manual(_buzzy.Id, Now) with { SkillName = "notes", SkillVersion = 1 };

        var outcome = await Executor(model: "model").RunAsync(Request(routine), default);

        // The provider throws, which is exactly what proves the learned branch did not take it over.
        Assert.Equal(RunStatus.Failed, outcome.Status);
        Assert.Equal("the model must not be called", outcome.Error);
    }

    [Fact]
    public async Task ALearnedRoutine_WorksWithNoModelSelected_ButAnOrdinaryOneDoesNot()
    {
        Teach();
        var inbox = Inbox();
        File.WriteAllBytes(Path.Combine(inbox, "Sales_Dec.xlsx"), LearningFiles.SalesFresh().Bytes);

        var learned = await Executor(model: "").RunAsync(Request(LearnedRoutine(inbox)), default);
        var ordinary = await Executor(model: "").RunAsync(Request(Routines.Manual(_buzzy.Id, Now)), default);

        Assert.Equal(RunStatus.Succeeded, learned.Status);
        Assert.Equal(RunStatus.Failed, ordinary.Status);
        Assert.Contains("/model", ordinary.Error);
    }

    [Fact]
    public void ARoutineThatWatchesAFolder_ReportsItsInputSpec()
    {
        var routine = LearnedRoutine("/tmp/inbox");

        Assert.True(routine.UsesInputFolder);
        Assert.Equal("*.xlsx", routine.Input.EffectivePattern);
        Assert.True(routine.Input.OnlyUnprocessed);
    }

    [Fact]
    public void RepeatDraft_ForALearnedWorkflow_StartsAsALearnedRoutine()
    {
        var saved = Teach();

        var draft = Litos.Gui.MainWindow.RepeatDraft(_buzzy, "summarise sales", saved, Now, _store);

        Assert.Equal("Run the learned workflow", draft.Prompt);
        Assert.Equal("*.xlsx", draft.InputPattern);
        Assert.True(draft.OnlyUnprocessed);
        Assert.True(draft.FollowsWorkflow);
    }

    [Fact]
    public void RepeatDraft_ForAnOrdinaryWorkflow_KeepsTheRequest()
    {
        var saved = new WorkflowStore(_store).Save(_buzzy.Id, "notes", "d", "## Steps\n1. x", Now);

        var draft = Litos.Gui.MainWindow.RepeatDraft(_buzzy, "summarise notes", saved, Now, _store);

        Assert.Equal("summarise notes", draft.Prompt);
        Assert.Null(draft.InputPattern);
    }

}
