using Litos.Gui.Buzzies;
using Litos.Gui.Buzzies.Learning;
using Litos.Office;
using Litos.Office.Learning;
using Litos.Office.Plan;
using Litos.Office.Reports;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// Teaching from a Word report (Word design §4): the same wizard rules as Excel, with the report's
/// table learned like a sheet, the values in its text asked about as fields, and the skill saved as
/// an office-word skill that loads, describes itself in SKILL.md and runs with no model.
/// </summary>
public class WordLearningTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    private static LearningAnalysis Analysis() => SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesReport(), null);

    private static TeachingFlow Flow()
    {
        var analysis = Analysis();
        return TeachingFlow.From(analysis, LearningReply.Fallback(analysis.Candidates, "Sales Report.docx"), "test-model");
    }

    /// <summary>Every question answered: completed rows, last month, the count of regions.</summary>
    private static TeachingFlow Answered()
    {
        var flow = Flow();
        flow.Choose("filter:rows", flow.Candidates.Slot("filter:rows")!.Options.Single(o => o.Description == "Only rows where Status is Completed").Id);
        flow.Choose("field:f1", "d1");
        flow.Choose("field:f3", "v1");
        return flow;
    }

    // ---- SkillLearner ------------------------------------------------------------------------

    [Fact]
    public void AWordExample_IsAnalysedAsAWordReport()
    {
        var analysis = Analysis();

        Assert.Equal(ReportFormat.Word, analysis.Kind);
        Assert.True(analysis.CanLearn, string.Join("; ", analysis.Candidates.Blockers));
        Assert.Null(analysis.Layout);
        Assert.Equal(["Region", "Total Sales"], analysis.ExampleSheet.Table.ColumnNames);
        Assert.Equal("table 1", analysis.ExampleSheet.Style.SheetName);
        Assert.Equal(["field:f1", "field:f2", "field:f3"], analysis.Candidates.Slots.Where(s => s.Kind == SlotKind.Field).Select(s => s.SlotId));
        Assert.Contains("Decision field:f2", analysis.Prompt.SharedPayload);
        Assert.NotEmpty(analysis.Template);
    }

    [Fact]
    public void TheTemplate_HoldsPlaceholders_AndNoExampleData()
    {
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(new MemoryStream(Analysis().Template), false);
        var text = doc.MainDocumentPart!.Document!.Body!.InnerText;

        Assert.Contains("{{f1}}", text);
        Assert.Contains("{{c0}}", text);
        Assert.DoesNotContain("North", text);
        Assert.DoesNotContain("600", text);
    }

    [Fact]
    public void TheDefaultReportName_IsADocx()
    {
        var analysis = Analysis();

        Assert.EndsWith(".docx", SkillLearner.DefaultNames(analysis, LearningReply.Fallback(analysis.Candidates, "x.docx")).FileNamePattern);
    }

    [Fact]
    public void AssemblingWritesADocument_AndReplaysTableAndFields()
    {
        var flow = Answered();

        Assert.True(flow.Plan!.Ok, string.Join("; ", flow.Plan.Issues));
        Assert.IsType<WriteDocumentStep>(flow.Plan.Plan.Steps[^1]);
        Assert.True(flow.Replay!.Matches, string.Join("; ", flow.Replay.Differences));
        Assert.Equal(TeachingState.ReplayPassed, flow.State);
    }

    [Fact]
    public void AReportWithNoMatchingTable_CantBeLearned_AndNothingIsSent()
    {
        var example = LearningFiles.SalesReport(table: [["Site", "Faults"], ["Pune", "3"]]);

        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), example, null);

        Assert.False(analysis.CanLearn);
        Assert.Contains(analysis.Candidates.Blockers, b => b.Contains("No table in Sales Report.docx"));
        Assert.Empty(analysis.Template);
        Assert.Null(analysis.Report!.Table);
    }

    [Fact]
    public async Task ABlockedWordExample_NeverReachesTheModel()
    {
        var provider = new ThrowingChatProvider(new InvalidOperationException("must not be called"));
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesReport(table: [["Site"], ["Pune"]]), null);

        var flow = await TeachingFlow.LearnAsync(analysis, provider, "m", default);

        Assert.Empty(provider.Requests);
        Assert.Equal(TeachingState.Unsupported, flow.State);
    }

    [Fact]
    public void ARefusedWordFile_Throws_WithTheGatesMessage()
    {
        var hostile = LoadedInput.FromBytes("Sales Report.docx", LearningFiles.Docx(["Total {{x}}"], [["Region"], ["North"]]));

        var ex = Assert.Throws<OfficeFileException>(() => SkillLearner.Analyze(LearningFiles.SalesRaw(), hostile, null));
        Assert.Equal("placeholder_text", ex.Code);
    }

    // ---- TeachingFlow ------------------------------------------------------------------------

    [Fact]
    public void TheDateAndTheCount_AreQuestions_TheUniqueTotalIsNot()
    {
        var flow = Flow();

        var asked = flow.Questions.Select(q => q.SlotId).ToList();
        Assert.Contains("field:f1", asked);
        Assert.Contains("field:f3", asked);
        Assert.DoesNotContain("field:f2", asked);
        Assert.Equal(TeachingState.NeedsClarification, flow.State);
        Assert.Contains("₹600.00", flow.Questions.Single(q => q.SlotId == "field:f3").Text + flow.Candidates.Slot("field:f3")!.Title);
    }

    [Fact]
    public void AFieldQuestion_BlocksTesting_UntilAnswered()
    {
        var flow = Flow();
        flow.Choose("filter:rows", flow.Candidates.Slot("filter:rows")!.Options.Single(o => o.Description == "Only rows where Status is Completed").Id);
        flow.Choose("field:f1", "d1");

        Assert.False(flow.CanTest);
        flow.Choose("field:f3", "v1");
        Assert.True(flow.CanTest);
    }

    [Fact]
    public void TheSheetName_IsNotAWordReportsConcern()
    {
        var flow = Answered();

        flow.Rename(TeachingName.OutputSheet, "[bad]");

        Assert.Null(flow.NameErrors.GetValueOrDefault(TeachingName.OutputSheet));
        Assert.Null(flow.NameErrors.GetValueOrDefault(TeachingName.FileNamePattern));
    }

    [Fact]
    public void AReportNameMustStayADocx()
    {
        var flow = Answered();

        flow.Rename(TeachingName.FileNamePattern, "Report {date}.xlsx");

        Assert.Contains(".docx", flow.NameErrors.GetValueOrDefault(TeachingName.FileNamePattern));
        Assert.False(flow.CanTest);
    }

    [Fact]
    public async Task TestSaveAndLoad_AWordSkill()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(temp.Path);
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        var flow = Answered();

        var test = await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);
        Assert.True(test.Passed, test.Result.Summary);
        Assert.EndsWith(".docx", test.Result.OutputPath);
        flow.OutputChecked = true;
        var saved = flow.Save(new LearnedSkillStore(store), profile.Id, Now);

        var learned = new LearnedSkillStore(store);
        var loaded = learned.Load(profile.Id, saved.Name, saved.Version);
        Assert.Null(loaded.Error);
        Assert.Equal(LearnedManifest.WordKind, loaded.Skill!.Manifest.Kind);
        Assert.Null(loaded.Skill.Layout);
        Assert.True(File.Exists(Path.Combine(learned.SidecarOf(profile.Id, saved.Name, saved.Version), PlanValidator.DocumentTemplateFileName)));
        Assert.False(File.Exists(Path.Combine(learned.SidecarOf(profile.Id, saved.Name, saved.Version), PlanValidator.TemplateFileName)));
        var skillMd = File.ReadAllText(Path.Combine(store.SkillsOf(profile.Id), saved.Name, "SKILL.md"));
        Assert.Contains("Write the Word report", skillMd);
        Assert.Contains("f2 is the total of \"Total Sales\"", skillMd);
        Assert.Contains("f1 is the month before the report is made", skillMd);
        Assert.Contains(learned.ListLearned(profile.Id), s => s.Name == saved.Name);
    }

    [Fact]
    public async Task AWordSkillWhosePlanWasSwappedForAWorkbookPlan_IsRefused()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(temp.Path);
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        var flow = Answered();
        await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);
        flow.OutputChecked = true;
        var saved = flow.Save(new LearnedSkillStore(store), profile.Id, Now);
        var learned = new LearnedSkillStore(store);
        var manifestPath = Path.Combine(learned.SidecarOf(profile.Id, saved.Name, saved.Version), LearnedSkillStore.ManifestFile);

        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace(LearnedManifest.WordKind, LearnedManifest.ExcelKind, StringComparison.Ordinal));

        Assert.Contains("can't run", learned.Load(profile.Id, saved.Name, saved.Version).Error);
    }

    [Fact]
    public async Task ATamperedWordTemplate_IsRefused()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(temp.Path);
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        var flow = Answered();
        await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);
        flow.OutputChecked = true;
        var saved = flow.Save(new LearnedSkillStore(store), profile.Id, Now);
        var learned = new LearnedSkillStore(store);

        File.WriteAllBytes(Path.Combine(learned.SidecarOf(profile.Id, saved.Name, saved.Version), PlanValidator.DocumentTemplateFileName),
            LearningFiles.Docx(["changed"], [["Region"], ["{{c0}}"]]));

        Assert.Contains("files were changed after it was approved", learned.Load(profile.Id, saved.Name, saved.Version).Error);
    }

    [Fact]
    public void SavingAnExcelSkillWithoutALayout_IsRefused()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(temp.Path);
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);
        var draft = LearningReply.Fallback(analysis.Candidates, "Sales_Final.xlsx");
        var (assembled, _) = SkillLearner.Assemble(analysis, draft.Selection, SkillLearner.DefaultNames(analysis, draft));
        var learned = new LearnedSkillDraft("monthly", "d", "o", [], assembled.Plan, assembled.Validation, analysis.Template, null,
            new LearnedFileFacts("a.xlsx", "s", "Sales", [], 0), new LearnedFileFacts("b.xlsx", "s", "Summary", [], 0), "m", "", Now, "x", "ok");

        Assert.Throws<InvalidOperationException>(() => new LearnedSkillStore(store).Save(profile.Id, learned, Now));
    }
}
