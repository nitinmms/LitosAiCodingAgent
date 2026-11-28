using Litos.Office.Data;
using Litos.Office.Exec;
using Litos.Office.Learning;
using Litos.Office.Plan;
using Litos.Office.Word;
using static Litos.Office.Tests.DocxFixtures;
using Litos.Office.Reports;

namespace Litos.Office.Tests;

/// <summary>
/// Learning a Word report's fields (Word design §3 FieldInference) and the plan it gives: one data
/// match is proposed, several or a bare count are asked, a date that isn't data is asked as the
/// run's date, and anything else stays fixed. Then the whole path in Office alone: learn, assemble,
/// extract the template, run on a fresh file.
/// </summary>
public sealed class FieldInferenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "litos-office-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private sealed record Learned(LoadedReport Report, ReportTable Table, CandidateSet Set, WordFields Fields);

    private static Learned Learn(byte[] example, Table source, InferenceLimits? limits = null)
    {
        var report = WordReader.Read(example, "Sales Final.docx");
        var (table, blocker) = ReportTables.ChooseDataTable(report, source.ColumnNames);
        Assert.Null(blocker);
        var (data, total) = ExampleTable.Split(table!.Table, table.HasTotalRow);
        var set = CandidateInference.Infer(source, data, total);
        Assert.True(set.CanLearn, string.Join("; ", set.Blockers));
        var fields = FieldInference.Infer(set, report, table, source, limits);
        return new Learned(report, table, set with { Slots = [.. set.Slots, .. fields.Slots], Notes = [.. set.Notes, .. fields.Notes] }, fields);
    }

    private static Learned LearnSales() => Learn(SalesWordExample.Final(), Tables.SalesRaw());

    private static FieldChoice Choice(CandidateSlot slot, string? id = null) => (FieldChoice)slot.Options.Single(o => o.Id == (id ?? slot.PreferredId)).Choice;

    [Fact]
    public void TheSalesReport_HasThreeFields_InTextOrder_OutsideTheTable()
    {
        var learned = LearnSales();

        Assert.Equal(["f1", "f2", "f3"], learned.Fields.Slots.Select(s => s.Key));
        Assert.Equal(["November 2026", "₹600.00", "2"], learned.Fields.Found.Select(f => f.Text));
        Assert.All(learned.Fields.Slots, s => Assert.Equal(SlotKind.Field, s.Kind));
        Assert.Equal("field:f2", learned.Fields.Slots[1].SlotId);
        Assert.Contains("came to ₹600.00 across", learned.Fields.Found[1].Context);
    }

    [Fact]
    public void AUniqueTotal_IsProposed_WithTheTablesGrouping()
    {
        var total = LearnSales().Fields.Slots[1];

        Assert.False(total.Ambiguous);
        var choice = Choice(total);
        Assert.Equal(new ScalarSource(ScalarKind.GrandTotal, "Total Sales"), choice.Source);
        // "₹600.00" shows no grouping; the rupee column it totals reads the Indian way.
        Assert.Equal(new NumberFormat(2, Grouping.Indian, "₹"), choice.Number);
        Assert.Contains(total.Options, o => o.Id == "keep");
    }

    [Fact]
    public void ADateThatIsntData_IsAsked_AsTheRunsMonth()
    {
        var month = LearnSales().Fields.Slots[0];

        Assert.True(month.Ambiguous);
        Assert.Equal(["d1", "d2", "keep"], month.Options.Select(o => o.Id));
        Assert.Equal(ScalarKind.PreviousMonth, Choice(month).Source.Kind);
        Assert.Equal(ScalarKind.RunMonth, Choice(month, "d2").Source.Kind);
        Assert.Equal("MMMM yyyy", Choice(month).Date!.Pattern);
        Assert.Equal(new ScalarSource(ScalarKind.Fixed, Text: "November 2026"), Choice(month, "keep").Source);
    }

    [Fact]
    public void ACount_IsAlwaysAsked()
    {
        var count = LearnSales().Fields.Slots[2];

        Assert.True(count.Ambiguous);
        Assert.Equal(ScalarKind.OutputRowCount, Choice(count).Source.Kind);
    }

    [Fact]
    public void AFullDateFromTheData_IsProposed_AndAnUnmatchedFullDate_IsAskedAsTheRunDay()
    {
        var source = Tables.Of(["Region", "Amount", "Status", "Inspected"],
            ["North", 100m, "Completed", new DateTime(2026, 11, 3)],
            ["North", 50m, "Completed", new DateTime(2026, 11, 12)]);
        var example = New()
            .P("Last inspection 12 Nov 2026, printed 28 Nov 2026.")
            .Table(["Region", "Total Sales"], ["North", "₹150.00"]).Build();

        var slots = Learn(example, source).Fields.Slots;

        Assert.Equal(new ScalarSource(ScalarKind.ColumnMax, "Inspected"), Choice(slots[0]).Source);
        Assert.False(slots[0].Ambiguous);
        Assert.Equal("d MMM yyyy", Choice(slots[0]).Date!.Pattern);
        Assert.True(slots[1].Ambiguous);
        Assert.Equal(["d1", "keep"], slots[1].Options.Select(o => o.Id));
        Assert.Equal(ScalarKind.RunDate, Choice(slots[1]).Source.Kind);
    }

    [Fact]
    public void AFigureTwoSourcesGive_IsAsked()
    {
        // The total of completed sales is also the largest amount.
        var source = Tables.Of(["Region", "Amount", "Status"], ["North", 400m, "Completed"], ["North", 50m, "Cancelled"]);
        var example = New().P("Sales: ₹400.00").Table(["Region", "Total Sales"], ["North", "₹400.00"]).Build();

        var slot = Learn(example, source).Fields.Slots.Single();

        Assert.True(slot.Ambiguous);
        Assert.Equal(ScalarKind.GrandTotal, Choice(slot, "v1").Source.Kind);
        Assert.Equal(new ScalarSource(ScalarKind.ColumnMax, "Amount"), Choice(slot, "v2").Source);
    }

    [Fact]
    public void NumbersThatArentData_StayFixed_AndAreNamedInTheNotes()
    {
        var example = SalesWordExample.Builder().P("Call 1800 or see section 4.2 of policy 7.").Build();

        var learned = Learn(example, Tables.SalesRaw());

        Assert.Equal(3, learned.Fields.Slots.Count);
        Assert.Contains(learned.Fields.Notes, n => n.Contains("\"1800\"") && n.Contains("\"4.2\"") && n.Contains("\"7\""));
    }

    [Fact]
    public void ValuesInsideTheDataTable_AreNotFields()
    {
        Assert.DoesNotContain(LearnSales().Fields.Found, f => f.Text is "₹400.00" or "₹200.00");
    }

    [Fact]
    public void TheFieldCap_KeepsTheRestFixed_WithANote()
    {
        var learned = Learn(SalesWordExample.Final(), Tables.SalesRaw(), new InferenceLimits(MaxFields: 1));

        Assert.Single(learned.Fields.Slots);
        Assert.Contains(learned.Fields.Notes, n => n.Contains("more than 1 values"));
    }

    [Fact]
    public void WithFilter_KeepsTheFieldSlots()
    {
        var set = LearnSales().Set;
        var filter = set.Slots.First(s => s.Kind == SlotKind.Filter);

        var changed = set.WithFilter(filter.Options[^1].Id);

        Assert.Equal(set.Slots.Where(s => s.Kind == SlotKind.Field), changed.Slots.Where(s => s.Kind == SlotKind.Field));
    }

    [Fact]
    public void ABlockedSet_HasNoFields()
    {
        var learned = LearnSales();

        Assert.Same(WordFields.None, FieldInference.Infer(CandidateSet.Blocked(["Region"], "no"), learned.Report, learned.Table, Tables.SalesRaw()));
    }

    // ---- assembling and running --------------------------------------------------------------

    private static AssembledPlan Assemble(Learned learned, IReadOnlyDictionary<string, string>? selection = null) =>
        PlanAssembler.Build(learned.Set, selection, new PlanNames("monthly-sales-report", "Sales", "Report", "Sales Report {date}.docx"), new ReportShape(ReportFormat.Word, learned.Table.Formats));

    [Fact]
    public void ThePreferredPlan_WritesADocument_WithEveryFieldSlot()
    {
        var assembled = Assemble(LearnSales());

        Assert.True(assembled.Ok, string.Join("; ", assembled.Issues));
        Assert.Equal("docx", assembled.Plan.Output.Format);
        var write = Assert.IsType<WriteDocumentStep>(assembled.Plan.Steps[^1]);
        Assert.Equal(["f1", "f2", "f3"], write.Fields.Select(f => f.Id));
        Assert.Equal(new NumberFormat(2, Grouping.Indian, "₹"), write.Columns[1].Number);
        Assert.Null(write.Columns[0].Number);
        Assert.True(write.IncludeGrandTotal);
        Assert.Equal("Grand Total", write.GrandTotalLabel);
    }

    [Fact]
    public void KeepingAFieldFixed_PutsTheExamplesTextInThePlan()
    {
        var assembled = Assemble(LearnSales(), new Dictionary<string, string> { ["field:f1"] = "keep" });

        Assert.True(assembled.Ok, string.Join("; ", assembled.Issues));
        var field = ((WriteDocumentStep)assembled.Plan.Steps[^1]).Fields[0];
        Assert.Equal(new ScalarSource(ScalarKind.Fixed, Text: "November 2026"), field.Source);
        Assert.Null(field.Date);
    }

    [Fact]
    public void Replay_PassesForTheLearnedPlan_AndCatchesAFieldTheRulesNoLongerGive()
    {
        var learned = LearnSales();
        var plan = Assemble(learned).Plan;

        Assert.Empty(FieldInference.Replay(plan, Tables.SalesRaw(), learned.Fields.Found));

        // Without the row rule, the total is 650, not the example's 600.
        var unfiltered = plan with { Steps = [.. plan.Steps.Skip(1)] };
        var differences = FieldInference.Replay(unfiltered, Tables.SalesRaw(), learned.Fields.Found);
        Assert.Contains(differences, d => d.Contains("\"₹600.00\"") && d.Contains("\"₹650.00\""));
    }

    [Fact]
    public void LearnAssembleExtractAndRun_OnAFreshFile()
    {
        var learned = LearnSales();
        var assembled = Assemble(learned);
        var example = SalesWordExample.Final();
        var template = WordTemplateExtractor.Extract(example, learned.Table, [.. learned.Fields.Found.Select(f => f.Span)]);
        var fresh = XlsxFixtures.Sheet("Sales", ["Region", "Amount", "Status"],
            ["North", 120m, "Completed"], ["South", 80m, "Completed"], ["South", 40m, "Cancelled"], ["East", 1234567m, "Completed"]);

        var result = OfficeWorkflowRunner.Run(new RunInputs(assembled.Plan, assembled.Validation, template, null, fresh, "Sales_Dec.xlsx", _dir,
            new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero)));

        Assert.True(result.Succeeded, result.Summary);
        var bytes = File.ReadAllBytes(result.OutputPath!);
        Assert.Equal([["Region", "Total Sales"], ["East", "₹12,34,567.00"], ["North", "₹120.00"], ["South", "₹80.00"], ["Grand Total", "₹12,34,767.00"]],
            SalesWordExample.TableTexts(bytes));
        var text = SalesWordExample.AllText(bytes);
        Assert.Contains("Regional sales: December 2026", text);
        Assert.Contains("Completed sales came to ₹12,34,767.00 across 3 regions.", text);
        Assert.EndsWith(".docx", result.OutputPath);
    }

    [Fact]
    public void ThePromptLists_TheFieldDecisions_WithTheirWordsQuotedAsUntrusted()
    {
        var learned = LearnSales();
        var summary = Excel.ExcelInspector.Summarize(Tables.SalesRaw(), new Excel.SheetStyle("Sales", 1, 1, [], [], null, [], 0, false, false));

        var built = LearningPrompt.Build(null, summary, summary, learned.Set);

        Assert.Contains("Decision field:f2", built.SharedPayload);
        Assert.Contains("The total of Total Sales", built.SharedPayload);
        Assert.Contains("field:", LearningPrompt.Instructions);
        var decisions = built.SharedPayload[built.SharedPayload.IndexOf("DECISIONS", StringComparison.Ordinal)..];
        Assert.Contains("<<<UNTRUSTED_CELL_TEXT", decisions);
    }

    [Fact]
    public void TheModelsReply_CanChooseAFieldOption_ButNotInventOne()
    {
        var set = LearnSales().Set;

        var draft = LearningReply.Parse("""{"skillName":"sales","title":"Sales","description":"d","objective":"o","selection":{"field:f1":"d2","field:f2":"nope"},"questions":[],"assumptions":[]}""", set, "x.docx");

        Assert.Equal("d2", draft.Selection["field:f1"]);
        Assert.NotEqual("nope", draft.Selection.GetValueOrDefault("field:f2"));
    }
}
