using Litos.Gui.Buzzies;
using Litos.Gui.Buzzies.Learning;
using Litos.Gui.Buzzies.Workflows;
using Litos.Office.Learning;
using Litos.Office.Plan;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// Learned skills on disk (design §3 LearnedSkillStore): an ordinary versioned workflow skill plus a
/// per-version sidecar; loading refuses anything changed after approval; nothing half-saved is ever
/// selectable.
/// </summary>
public class LearnedSkillStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);

    private static (BuzzyStore Store, string BuzzyId) NewBuzzy(TempDir temp)
    {
        var store = new BuzzyStore(temp.Path);
        var profile = store.Create(BuzzyTemplates.Buddy, "Penny", "#FFC21A", Now, [], soul: "test");
        return (store, profile.Id);
    }

    private static LearnedSkillDraft Draft(string name = "monthly-regional-sales")
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);
        var draft = LearningReply.Fallback(analysis.Candidates, "Sales_Final.xlsx");
        var (assembled, _) = SkillLearner.Assemble(analysis, draft.Selection, SkillLearner.DefaultNames(analysis, draft) with { SkillId = name });
        return new LearnedSkillDraft(name, "Totals completed sales by region.", "Produce the monthly regional sales report.", ["Amounts are rupees."],
            assembled.Plan, assembled.Validation, analysis.Template, analysis.Layout,
            new LearnedFileFacts("Sales_Raw.xlsx", analysis.Source.Sha256, "Sales", ["Region", "Amount", "Status"], 4),
            new LearnedFileFacts("Sales_Final.xlsx", analysis.Example.Sha256, "Summary", ["Region", "Total Sales"], 3),
            "test-model", analysis.Prompt.SharedPayload, Now, "fresh-sha", "Report written: 3 row(s)");
    }

    [Fact]
    public void Save_WritesTheSkillAndItsSidecar()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);

        var saved = learned.Save(id, Draft(), Now);

        Assert.Equal(1, saved.Version);
        var sidecar = learned.SidecarOf(id, "monthly-regional-sales", 1);
        foreach (var file in new[] { LearnedSkillStore.PlanFile, LearnedSkillStore.ValidationFile, LearnedSkillStore.ManifestFile, LearnedSkillStore.SharedFile, PlanValidator.TemplateFileName })
            Assert.True(File.Exists(Path.Combine(sidecar, file)), file);
        var skillMd = File.ReadAllText(Path.Combine(store.SkillsOf(id), "monthly-regional-sales", "SKILL.md"));
        Assert.Contains("name: monthly-regional-sales", skillMd);
        Assert.Contains("Keep only rows where \"Status\" is \"Completed\".", skillMd);
        Assert.Contains("Amounts are rupees.", skillMd);
    }

    [Fact]
    public void TheSidecar_IsInvisibleToWorkflowVersioning_AndTheSkillIsDiscoverable()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        new LearnedSkillStore(store).Save(id, Draft(), Now);
        var workflows = new WorkflowStore(store);

        Assert.Equal(1, workflows.LatestVersion(id, "monthly-regional-sales"));
        Assert.Equal(["monthly-regional-sales"], workflows.List(id).Select(w => w.Name));
        Assert.NotNull(workflows.Read(id, "monthly-regional-sales", 1));
    }

    [Fact]
    public void ASecondSave_IsVersionTwo_AndVersionOneStillLoads()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);

        learned.Save(id, Draft(), Now);
        var second = learned.Save(id, Draft(), Now.AddDays(1));

        Assert.Equal(2, second.Version);
        Assert.Equal(1, learned.Load(id, "monthly-regional-sales", 1).Skill!.Plan.Version);
        Assert.Equal(2, learned.Load(id, "monthly-regional-sales", 2).Skill!.Plan.Version);
        Assert.Equal(2, learned.LatestLearnedVersion(id, "monthly-regional-sales"));
    }

    [Fact]
    public void Load_ReturnsAVerifiedSkill()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        learned.Save(id, Draft(), Now);

        var load = learned.Load(id, "monthly-regional-sales", 1);

        Assert.Null(load.Error);
        var skill = load.Skill!;
        Assert.Equal("monthly-regional-sales", skill.Plan.SkillId);
        Assert.Equal("Summary", skill.Layout.SheetName);
        Assert.Equal(LearnedManifest.ApprovedState, skill.Manifest.Approval.State);
        Assert.Equal("test-model", skill.Manifest.Model);
        Assert.NotEmpty(skill.Template);
    }

    [Theory]
    [InlineData(LearnedSkillStore.PlanFile)]
    [InlineData(LearnedSkillStore.ValidationFile)]
    [InlineData(PlanValidator.TemplateFileName)]
    public void EditingAnyExecutedFile_AfterApproval_IsRefused(string file)
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        learned.Save(id, Draft(), Now);
        var path = Path.Combine(learned.SidecarOf(id, "monthly-regional-sales", 1), file);
        File.AppendAllText(path, " ");

        var load = learned.Load(id, "monthly-regional-sales", 1);

        Assert.Null(load.Skill);
        Assert.Contains("changed after it was approved", load.Error);
    }

    [Fact]
    public void AnUnapprovedManifest_IsRefused()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        learned.Save(id, Draft(), Now);
        var manifest = Path.Combine(learned.SidecarOf(id, "monthly-regional-sales", 1), LearnedSkillStore.ManifestFile);
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"Approved\"", "\"Draft\""));

        Assert.Contains("never approved", learned.Load(id, "monthly-regional-sales", 1).Error);
    }

    [Fact]
    public void AMissingFile_IsRefused()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        learned.Save(id, Draft(), Now);
        File.Delete(Path.Combine(learned.SidecarOf(id, "monthly-regional-sales", 1), LearnedSkillStore.ManifestFile));

        Assert.Contains("missing", learned.Load(id, "monthly-regional-sales", 1).Error);
    }

    [Fact]
    public void ListLearned_IsEmpty_ForABuzzyWithNoSkills()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);

        Assert.Empty(new LearnedSkillStore(store).ListLearned(id));
    }

    [Fact]
    public void ListLearned_SkipsOrdinaryWorkflows_AndNamesTheNewestLearnedVersion()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        var workflows = new WorkflowStore(store);
        workflows.Save(id, "weekly-report", "d", "## Steps\n1. x", Now);
        learned.Save(id, Draft(), Now);
        learned.Save(id, Draft(), Now);
        // A later ordinary save of the same name doesn't hide the learned version beneath it.
        learned.Save(id, Draft("quarterly-sales"), Now);
        workflows.Save(id, "quarterly-sales", "d", "## Steps\n1. x", Now);

        var list = learned.ListLearned(id);

        Assert.Equal(["monthly-regional-sales", "quarterly-sales"], list.Select(s => s.Name));
        Assert.Equal(2, list[0].LatestVersion);
        Assert.Equal(1, list[1].LatestVersion);
        Assert.Equal("Totals completed sales by region.", list[0].Description);
    }

    [Fact]
    public void ListLearned_DropsAForgottenSkill()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        learned.Save(id, Draft(), Now);

        learned.Delete(id, "monthly-regional-sales");

        Assert.Empty(learned.ListLearned(id));
    }

    [Fact]
    public void AnOrdinaryWorkflowSkill_IsNotLearned()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        new WorkflowStore(store).Save(id, "weekly-report", "d", "## Steps\n1. x", Now);
        var learned = new LearnedSkillStore(store);

        Assert.False(learned.IsLearned(id, "weekly-report", 1));
        Assert.Same(LearnedSkillLoad.NotLearned, learned.Load(id, "weekly-report", 1));
        Assert.Null(learned.LatestLearnedVersion(id, "weekly-report"));
    }

    [Fact]
    public void AnInvalidPlan_IsNotSaved_AndLeavesNoVersion()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        var draft = Draft();
        var broken = draft with { Plan = draft.Plan with { Output = draft.Plan.Output with { Overwrite = true } } };

        Assert.Throws<InvalidOperationException>(() => learned.Save(id, broken, Now));

        Assert.Equal(0, new WorkflowStore(store).LatestVersion(id, "monthly-regional-sales"));
        Assert.False(Directory.Exists(learned.SidecarOf(id, "monthly-regional-sales", 1)));
    }

    [Fact]
    public void AnInvalidName_IsRefused()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);

        Assert.Throws<ArgumentException>(() => new LearnedSkillStore(store).Save(id, Draft() with { Name = "../escape" }, Now));
    }

    [Fact]
    public void NoExampleOrSourceData_IsStored()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        learned.Save(id, Draft(), Now);
        var folder = Path.Combine(store.SkillsOf(id), "monthly-regional-sales");

        // The original's regions are data, not rules (the filter is on Status), so they can only be in
        // these files if data was copied. Only the bounded summary shared with the model holds cell
        // text, and it is the user-visible record of what was sent. (Not amounts: a hash can
        // contain "300" by chance.)
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".xlsx") && !f.EndsWith(LearnedSkillStore.SharedFile)))
        {
            Assert.DoesNotContain("North", File.ReadAllText(file), StringComparison.Ordinal);
            Assert.DoesNotContain("South", File.ReadAllText(file), StringComparison.Ordinal);
        }
        using (var template = new ClosedXML.Excel.XLWorkbook(Path.Combine(folder, "versions", "v1", PlanValidator.TemplateFileName)))
            Assert.DoesNotContain(template.Worksheets.Single().CellsUsed(ClosedXML.Excel.XLCellsUsedOptions.Contents), c => c.GetText() is "North" or "South");
        Assert.Empty(Directory.EnumerateFiles(folder, "*Sales_Raw*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Delete_ForgetsTheWholeSkill()
    {
        using var temp = new TempDir();
        var (store, id) = NewBuzzy(temp);
        var learned = new LearnedSkillStore(store);
        learned.Save(id, Draft(), Now);

        learned.Delete(id, "monthly-regional-sales");

        Assert.False(Directory.Exists(Path.Combine(store.SkillsOf(id), "monthly-regional-sales")));
        learned.Delete(id, "../nothing");
    }

    [Fact]
    public void SkillMarkdown_DescribesEveryStepInPlainWords()
    {
        var plan = Draft().Plan;

        var md = SkillMarkdown.For(plan, "Objective.", []);

        Assert.Contains("## Rules", md);
        Assert.Contains("Group by \"Region\" and work out \"Total Sales\" = the total of \"Amount\".", md);
        Assert.Contains("Sort by \"Region\" ascending.", md);
        Assert.Contains("with a \"Grand Total\" row", md);
        Assert.DoesNotContain("## Assumptions", md);
    }
}
