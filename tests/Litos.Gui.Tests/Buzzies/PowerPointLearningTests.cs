using Litos.Gui.Buzzies;
using Litos.Gui.Buzzies.Learning;
using Litos.Office;
using Litos.Office.Learning;
using Litos.Office.Plan;
using Litos.Office.Pptx;
using Litos.Office.Reports;
using Litos.Office.Tests;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// Teaching from a PowerPoint deck (PowerPoint design §4): the Word path's shape with a deck
/// reader, saved as an office-powerpoint skill that loads, describes itself and runs, with the
/// layout checks in its test report.
/// </summary>
public class PowerPointLearningTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    internal static LoadedInput SalesDeck() => LoadedInput.FromBytes("Review.pptx", PptxFixtures.SalesDeck().Build());

    private static LearningAnalysis Analysis() => SkillLearner.Analyze(LearningFiles.SalesRaw(), SalesDeck(), null);

    /// <summary>Every question answered: completed rows, last month, the count of regions.</summary>
    internal static TeachingFlow Answered(LearningAnalysis? analysis = null)
    {
        analysis ??= Analysis();
        var flow = TeachingFlow.From(analysis, LearningReply.Fallback(analysis.Candidates, "Review.pptx"), "test-model");
        flow.Choose("filter:rows", flow.Candidates.Slot("filter:rows")!.Options.Single(o => o.Description == "Only rows where Status is Completed").Id);
        foreach (var question in flow.Questions.Where(q => !q.Answered))
            flow.Choose(question.SlotId, flow.ChosenId(flow.Candidates.Slot(question.SlotId)!));
        return flow;
    }

    [Fact]
    public void ADeck_IsAnalysedAsAPowerPointReport()
    {
        var analysis = Analysis();

        Assert.Equal(ReportFormat.PowerPoint, analysis.Kind);
        Assert.True(analysis.CanLearn, string.Join("; ", analysis.Candidates.Blockers));
        Assert.Null(analysis.Layout);
        Assert.Equal("slide 3, table 1", analysis.ExampleSheet.Style.SheetName);
        Assert.Equal(["field:f1", "field:f2", "field:f3"], analysis.Candidates.Slots.Where(s => s.Kind == SlotKind.Field).Select(s => s.SlotId));
        Assert.EndsWith(".pptx", SkillLearner.DefaultNames(analysis, LearningReply.Fallback(analysis.Candidates, "x.pptx")).FileNamePattern);
        Assert.NotEmpty(analysis.Template);
    }

    [Fact]
    public void FormatOf_AndExtensionOf_CoverEveryReport()
    {
        Assert.Equal(ReportFormat.PowerPoint, SkillLearner.FormatOf("Review.PPTX"));
        Assert.Equal(ReportFormat.Word, SkillLearner.FormatOf("a.docx"));
        Assert.Equal(ReportFormat.Excel, SkillLearner.FormatOf("a.xlsx"));
        Assert.Null(SkillLearner.FormatOf("a.pptm"));
        Assert.Equal(".pptx", SkillLearner.ExtensionOf(ReportFormat.PowerPoint));
    }

    [Fact]
    public void ADeckWithAChart_IsRefusedBeforeAnythingIsLearned()
    {
        var deck = LoadedInput.FromBytes("Review.pptx", PptxFixtures.SalesDeck().Raw(PptxFixtures.ChartFrame).Build());

        var ex = Assert.Throws<OfficeFileException>(() => SkillLearner.Analyze(LearningFiles.SalesRaw(), deck, null));

        Assert.Equal("charts", ex.Code);
    }

    [Fact]
    public void TheAssembledPlan_WritesAPresentation_AndReplays()
    {
        var flow = Answered();

        Assert.True(flow.Plan!.Ok, string.Join("; ", flow.Plan.Issues));
        Assert.IsType<WritePresentationStep>(flow.Plan.Plan.Steps[^1]);
        Assert.True(flow.Replay!.Matches, string.Join("; ", flow.Replay.Differences));
        Assert.Equal(TeachingState.ReplayPassed, flow.State);
    }

    [Fact]
    public async Task TestSaveAndLoad_APowerPointSkill()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(temp.Path);
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        var flow = Answered();

        var test = await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);
        Assert.True(test.Passed, test.Result.Summary);
        Assert.EndsWith(".pptx", test.Result.OutputPath);
        Assert.Contains(test.Result.Report.Items, i => i.Id == PptReportCheck.LayoutFits && i.Level == Litos.Office.Exec.ValidationLevel.Pass);
        flow.OutputChecked = true;
        var saved = flow.Save(new LearnedSkillStore(store), profile.Id, Now);

        var learned = new LearnedSkillStore(store);
        var loaded = learned.Load(profile.Id, saved.Name, saved.Version);
        Assert.Null(loaded.Error);
        Assert.Equal(LearnedManifest.PowerPointKind, loaded.Skill!.Manifest.Kind);
        Assert.True(File.Exists(Path.Combine(learned.SidecarOf(profile.Id, saved.Name, saved.Version), PlanValidator.PresentationTemplateFileName)));
        var skillMd = File.ReadAllText(Path.Combine(store.SkillsOf(profile.Id), saved.Name, "SKILL.md"));
        Assert.Contains("Write the PowerPoint deck", skillMd);
        Assert.Contains("f2 is the total of \"Total Sales\"", skillMd);
    }

    [Fact]
    public async Task ADeckSkillRelabelledAsWord_IsRefused()
    {
        using var temp = new TempDir();
        var store = new BuzzyStore(temp.Path);
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        var flow = Answered();
        await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);
        flow.OutputChecked = true;
        var saved = flow.Save(new LearnedSkillStore(store), profile.Id, Now);
        var learned = new LearnedSkillStore(store);
        var manifest = Path.Combine(learned.SidecarOf(profile.Id, saved.Name, saved.Version), LearnedSkillStore.ManifestFile);

        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(LearnedManifest.PowerPointKind, LearnedManifest.WordKind, StringComparison.Ordinal));

        Assert.Contains("can't run", learned.Load(profile.Id, saved.Name, saved.Version).Error);
    }

    [Fact]
    public async Task ATestWhoseTableRunsOffTheSlide_IsNotLearnedYet()
    {
        using var temp = new TempDir();
        var top = PptxBuilder.SlideHeight - 4 * PptxBuilder.RowHeight; // heading, two rows, totals
        var deck = LoadedInput.FromBytes("Review.pptx", PptxFixtures.New()
            .Slide().Text(["Regional sales: ", "November 2026"])
            .Slide().TableAt(top, ["Region", "Total Sales"], ["North", "₹400.00"], ["South", "₹200.00"], ["Grand Total", "₹600.00"])
            .Build());
        var flow = Answered(SkillLearner.Analyze(LearningFiles.SalesRaw(), deck, null));

        // Three regions in the fresh file, room for two.
        var test = await flow.TestAsync(LearningFiles.SalesFresh(), Path.Combine(temp.Path, "out"), Now, default);

        Assert.False(test.Passed);
        Assert.Contains("room for 2 row(s)", test.Result.Summary);
        Assert.Equal(TeachingState.TestFailed, flow.State);
    }
}
