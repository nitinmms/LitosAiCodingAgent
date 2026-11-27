using Litos.Agent.Messages;
using Litos.Agent.Streaming;
using Litos.Gui.Buzzies.Learning;
using Litos.Office;
using Litos.Office.Exec;
using Litos.Office.Learning;

namespace Litos.Gui.Tests.Buzzies;

/// <summary>
/// The Gui side of learning (design §3 SkillLearner): analysis without a model, one tool-less
/// request to the Buzzy's model carrying only the shared payload, and a fallback for every model
/// failure.
/// </summary>
public class SkillLearnerTests
{
    private const string Reply = """
        {"skillName":"monthly-regional-sales","title":"Monthly regional sales","description":"Totals completed sales by region.",
         "objective":"Produce the monthly regional sales report.","selection":{"filter:rows":"f1"},"questions":[],"assumptions":["Amounts are rupees."]}
        """;

    [Fact]
    public void Analyze_LearnsTheSpecExample_WithoutAnyModel()
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), "Exclude cancelled orders");

        Assert.True(analysis.CanLearn);
        Assert.Equal("Only rows where Status is Completed", analysis.Candidates.Slot("filter:rows")!.Preferred.Description);
        Assert.NotNull(analysis.ExampleTotal);
        Assert.Equal(2, analysis.ExampleData.Rows.Count);
        Assert.Contains("Exclude cancelled orders", analysis.Prompt.SharedPayload);
        Assert.Equal("Summary", analysis.Layout.SheetName);
        Assert.NotEmpty(analysis.Template);
    }

    [Fact]
    public void Analyze_RefusesTheSameFileTwice()
    {
        // One instance: ClosedXML stamps each saved file, so two builds differ byte for byte.
        var raw = LearningFiles.SalesRaw();
        var ex = Assert.Throws<OfficeFileException>(() => SkillLearner.Analyze(raw, raw with { FileName = "copy.xlsx" }, null));

        Assert.Equal("same_file", ex.Code);
    }

    [Fact]
    public void Analyze_PassesFileRefusalsThrough()
    {
        var notExcel = LoadedInput.FromBytes("notes.csv", "a,b"u8.ToArray());

        Assert.Equal("not_xlsx", Assert.Throws<OfficeFileException>(() => SkillLearner.Analyze(notExcel, LearningFiles.SalesFinal(), null)).Code);
    }

    [Fact]
    public async Task Draft_SendsOneToollessRequest_ToTheGivenModel_WithOnlyThePrompt()
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);
        var provider = new ScriptedChatProvider();
        provider.Enqueue(new TextDelta(Reply));

        var draft = await SkillLearner.DraftAsync(analysis, provider, "buzzy-own-model", default);

        var request = Assert.Single(provider.Requests);
        Assert.Empty(request.Tools);
        Assert.Equal("buzzy-own-model", request.Model);
        var sent = string.Join("\n", request.Messages.SelectMany(m => m.Content).OfType<TextBlock>().Select(t => t.Text));
        Assert.Equal(analysis.Prompt.Prompt, sent);
        Assert.Equal("monthly-regional-sales", draft.SkillName);
        Assert.False(draft.UsedFallback);
    }

    [Fact]
    public async Task Draft_WhenTheModelFails_UsesLitossOwnDraft_WithANote()
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);

        var draft = await SkillLearner.DraftAsync(analysis, new ThrowingChatProvider(new HttpRequestException("offline")), "m", default);

        Assert.True(draft.UsedFallback);
        Assert.Contains("offline", Assert.Single(draft.Warnings));
        Assert.Equal("sales-final", draft.SkillName);
    }

    [Fact]
    public async Task Draft_Cancellation_Propagates()
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);
        var provider = new ScriptedChatProvider { Delay = TimeSpan.FromSeconds(30) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SkillLearner.DraftAsync(analysis, provider, "m", cts.Token));
    }

    [Fact]
    public async Task Draft_WithABlocker_CallsNoModel()
    {
        var rows = LoadedInput.FromBytes("raw.xlsx", LearningFiles.Sheet("S", ["Region", "Amount"], ["North", 1m]));
        var unrelated = LoadedInput.FromBytes("final.xlsx", LearningFiles.Sheet("S", ["Country", "Total"], ["India", 5m]));
        var analysis = SkillLearner.Analyze(rows, unrelated, null);
        var provider = new ScriptedChatProvider();

        var draft = await SkillLearner.DraftAsync(analysis, provider, "m", default);

        Assert.False(analysis.CanLearn);
        Assert.Empty(provider.Requests);
        Assert.True(draft.UsedFallback);
    }

    [Fact]
    public void Assemble_ReplaysTheChoices_AndTheResultRunsOnFreshData()
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);
        var draft = LearningReply.Fallback(analysis.Candidates, "Sales_Final.xlsx");

        var (assembled, replay) = SkillLearner.Assemble(analysis, draft.Selection, SkillLearner.DefaultNames(analysis, draft));

        Assert.True(assembled.Ok, string.Join("; ", assembled.Issues));
        Assert.True(replay.Matches, string.Join("; ", replay.Differences));
        var dir = Path.Combine(Path.GetTempPath(), "litos-learner-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var fresh = LearningFiles.SalesFresh();
            var run = OfficeWorkflowRunner.Run(new RunInputs(assembled.Plan, assembled.Validation, analysis.Template, analysis.Layout,
                fresh.Bytes, fresh.FileName, dir, DateTimeOffset.Now));
            Assert.True(run.Succeeded, run.Summary);
            Assert.Contains("Total Sales 250", run.Summary);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DefaultNames_GiveADatedReportName_WithoutUnsafeCharacters()
    {
        var analysis = SkillLearner.Analyze(LearningFiles.SalesRaw(), LearningFiles.SalesFinal(), null);
        var draft = LearningReply.Fallback(analysis.Candidates, "Sales_Final.xlsx") with { Title = "Sales: {weird} / report" };

        var names = SkillLearner.DefaultNames(analysis, draft);

        Assert.Equal("Sales", names.InputSheet);
        Assert.Equal("Summary", names.OutputSheet);
        Assert.EndsWith(" {date}.xlsx", names.FileNamePattern);
        Assert.DoesNotContain(":", names.FileNamePattern);
        Assert.DoesNotContain("{weird}", names.FileNamePattern);
    }

    [Fact]
    public void LoadedInput_FromPath_HashesWhatItRead_AndAllowsAnOpenFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"litos-loaded-{Guid.NewGuid():N}.xlsx");
        var raw = LearningFiles.SalesRaw();
        File.WriteAllBytes(path, raw.Bytes);
        try
        {
            using var heldOpen = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

            var loaded = LoadedInput.FromPath(path);

            Assert.Equal(raw.Sha256, loaded.Sha256);
            Assert.Equal(Path.GetFileName(path), loaded.FileName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadedInput_FromPath_ReportsAMissingFile_AsAFileProblem()
    {
        Assert.Equal("unreadable_file", Assert.Throws<OfficeFileException>(() => LoadedInput.FromPath(@"C:\nope\missing.xlsx")).Code);
    }

    [Fact]
    public void SkillNames_AgreeWithWorkflowStore()
    {
        foreach (var name in new[] { "ok-name", "a1", "1abc", "abc-", "Abc", "", new string('a', 49), "a--b" })
            Assert.Equal(Litos.Gui.Buzzies.Workflows.WorkflowStore.IsValidName(name), SkillNames.IsValid(name));
    }
}
