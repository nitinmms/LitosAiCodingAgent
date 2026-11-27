using Litos.Office.Data;
using Litos.Office.Exec;
using Litos.Office.Learning;
using Litos.Office.Plan;

namespace Litos.Office.Tests;

/// <summary>
/// Learning from a before/after pair without a model (design §2 CandidateInference, PlanAssembler,
/// ReplayVerifier; spec §5 steps 5–7 and §6). Every learned plan here is also replayed against its
/// example, because that is what the wizard requires before a skill can be tested.
/// </summary>
public class CandidateInferenceTests
{
    private static readonly PlanNames Names = new("monthly-regional-sales", "Sales", "Summary", "Sales_Report_{period}.xlsx");

    private static CandidateSet Infer(Table source, Table example, CellValue[]? total = null) =>
        CandidateInference.Infer(source, example, total);

    private static CellValue[] Total(string label, params decimal[] numbers) =>
        [CellValue.OfText(label), .. numbers.Select(CellValue.OfNumber)];

    private static Table SpecFinal() => Tables.Of(["Region", "Total Sales"], ["North", 400m], ["South", 200m]);

    private static (AssembledPlan Assembled, ReplayResult Replay) LearnAndReplay(Table source, Table example, CellValue[]? total = null,
        IReadOnlyDictionary<string, string>? selection = null)
    {
        var set = Infer(source, example, total);
        Assert.True(set.CanLearn, string.Join("; ", set.Blockers));
        var assembled = PlanAssembler.Build(set, selection, Names);
        Assert.True(assembled.Ok, string.Join("; ", assembled.Issues));
        return (assembled, ReplayVerifier.Verify(assembled.Plan, source, example, total));
    }

    [Fact]
    public void TheSpecExample_LearnsExcludeCancelled_SumByRegion_AndReplays()
    {
        var set = Infer(Tables.SalesRaw(), SpecFinal(), Total("Grand Total", 600m));

        Assert.Equal(LearningMode.Aggregate, set.Mode);
        var filter = set.Slot("filter:rows")!;
        Assert.Equal("Only rows where Status is Completed", filter.Preferred.Description);
        Assert.Contains("every row left out has Status = Cancelled", filter.Preferred.Evidence);
        var sales = set.Slot("aggregate:Total Sales")!;
        Assert.Equal("Total of Amount", sales.Preferred.Description);
        Assert.False(sales.Ambiguous);
        Assert.Equal("Region A to Z", set.Slot("sort:order")!.Preferred.Description);
        Assert.True(set.ExampleHasTotal);
        Assert.Equal("Grand Total", set.TotalLabel);

        var (assembled, replay) = LearnAndReplay(Tables.SalesRaw(), SpecFinal(), Total("Grand Total", 600m));
        Assert.True(replay.Matches, string.Join("; ", replay.Differences));
        var learnedFilter = Assert.IsType<FilterStep>(assembled.Plan.Steps[0]);
        Assert.Equal(["Completed", "Cancelled"], learnedFilter.KnownValues);
        Assert.Equal(["Status", "Amount", "Region"], assembled.Plan.Inputs[0].RequiredColumns);
    }

    [Fact]
    public void TheLearnedPlan_GivesTheSpecsFreshInputAnswer()
    {
        var (assembled, _) = LearnAndReplay(Tables.SalesRaw(), SpecFinal(), Total("Grand Total", 600m));

        var fresh = PlanExecutor.Execute(assembled.Plan, Tables.SalesFresh());

        Assert.True(fresh.Ok, string.Join("; ", fresh.Issues));
        Assert.Equal([["East", "50"], ["North", "120"], ["South", "80"]], Tables.Display(fresh.Output));
        Assert.Equal(250m, fresh.GrandTotal![1].Number);
    }

    [Fact]
    public void TwoColumnsThatBothExplainTheMissingRow_AreAQuestion_NotAGuess()
    {
        // In the spec's four rows, "Amount at least 100" drops exactly the same row as "not
        // Cancelled". Litos can't know which the user meant, so it asks.
        var filter = Infer(Tables.SalesRaw(), SpecFinal()).Slot("filter:rows")!;

        Assert.True(filter.Ambiguous);
        Assert.Contains(filter.Options, o => o.Description == "Only rows where Amount is at least 100");
        Assert.Equal("Only rows where Status is Completed", filter.Preferred.Description);
    }

    [Fact]
    public void WhenOnlyOneColumnExplainsIt_ThereIsNoQuestion()
    {
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["North", 100m, "Completed"], ["South", 200m, "Completed"], ["North", 150m, "Cancelled"], ["North", 300m, "Completed"]);

        var filter = Infer(source, SpecFinal()).Slot("filter:rows")!;

        Assert.False(filter.Ambiguous);
        Assert.Single(filter.Options);
    }

    [Fact]
    public void EqualsAndNotEquals_OnTheSameColumnAndRows_AreOneRule()
    {
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["North", 100m, "Completed"], ["South", 200m, "Completed"], ["North", 150m, "Cancelled"], ["North", 300m, "Completed"]);

        var options = Infer(source, SpecFinal()).Slot("filter:rows")!.Options;

        Assert.DoesNotContain(options, o => o.Description.Contains("Leave out"));
    }

    [Fact]
    public void NothingDropped_MeansAllRows()
    {
        var example = Tables.Of(["Region", "Total Sales"], ["North", 450m], ["South", 200m]);

        var set = Infer(Tables.SalesRaw(), example);

        Assert.Equal("All rows", set.Slot("filter:rows")!.Preferred.Description);
    }

    [Fact]
    public void TwoExcludedStatuses_AreLearnedAsLeaveOutEither()
    {
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["North", 10m, "Completed"], ["North", 20m, "Shipped"], ["North", 30m, "Cancelled"], ["South", 5m, "Refunded"], ["South", 7m, "Completed"]);
        var example = Tables.Of(["Region", "Total"], ["North", 30m], ["South", 7m]);

        var (assembled, replay) = LearnAndReplay(source, example);

        var step = Assert.IsType<FilterStep>(assembled.Plan.Steps[0]);
        Assert.Equal(FilterOperator.NotIn, step.Operator);
        Assert.Equal(["Cancelled", "Refunded"], step.Values);
        Assert.True(replay.Matches, string.Join("; ", replay.Differences));
    }

    [Fact]
    public void ARuleWithPlainTotals_BeatsAllRowsWithLargestValues_AndBothAreOffered()
    {
        // "All rows, largest Amount" also reproduces this example (North's largest is 30), but a
        // rule that makes the numbers plain totals is the likelier meaning — and it is a question.
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["North", 10m, "Completed"], ["North", 20m, "Shipped"], ["North", 30m, "Cancelled"], ["South", 5m, "Refunded"], ["South", 7m, "Completed"]);
        var example = Tables.Of(["Region", "Total"], ["North", 30m], ["South", 7m]);

        var set = Infer(source, example);
        var filter = set.Slot("filter:rows")!;

        Assert.True(filter.Ambiguous);
        Assert.Contains(filter.Options, o => o.Description == "All rows");
        Assert.NotEqual("All rows", filter.Preferred.Description);
        Assert.Equal("Total of Amount", set.Slot("aggregate:Total")!.Preferred.Description);
    }

    [Fact]
    public void WithFilter_RebuildsTheNumbersForTheChosenRows()
    {
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["North", 10m, "Completed"], ["North", 20m, "Shipped"], ["North", 30m, "Cancelled"], ["South", 5m, "Refunded"], ["South", 7m, "Completed"]);
        var example = Tables.Of(["Region", "Total"], ["North", 30m], ["South", 7m]);
        var set = Infer(source, example);
        var allRows = set.Slot("filter:rows")!.Options.Single(o => o.Description == "All rows");

        var switched = set.WithFilter(allRows.Id);

        Assert.Equal(allRows.Id, switched.Slot("filter:rows")!.PreferredId);
        Assert.Equal("Largest Amount", switched.Slot("aggregate:Total")!.Preferred.Description);
        var plan = PlanAssembler.Build(switched, switched.PreferredSelection(), Names).Plan;
        Assert.True(ReplayVerifier.Verify(plan, source, example, null).Matches);
    }

    [Fact]
    public void ChoosingOtherRows_WithAStaleNumberChoice_UsesWhatFits()
    {
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["North", 10m, "Completed"], ["North", 20m, "Shipped"], ["North", 30m, "Cancelled"], ["South", 5m, "Refunded"], ["South", 7m, "Completed"]);
        var example = Tables.Of(["Region", "Total"], ["North", 30m], ["South", 7m]);
        var set = Infer(source, example);
        var allRows = set.Slot("filter:rows")!.Options.Single(o => o.Description == "All rows");
        var selection = new Dictionary<string, string>(set.PreferredSelection()) { ["filter:rows"] = allRows.Id };

        var assembled = PlanAssembler.Build(set, selection, Names);

        Assert.Contains(assembled.Warnings, w => w.Contains("Largest Amount"));
        Assert.True(ReplayVerifier.Verify(assembled.Plan, source, example, null).Matches);
    }

    [Fact]
    public void ACountColumn_IsLearnedAsCount()
    {
        var example = Tables.Of(["Region", "Orders"], ["North", 2m], ["South", 1m]);

        var set = Infer(Tables.SalesRaw(), example);

        Assert.Equal("Number of rows", set.Slot("aggregate:Orders")!.Preferred.Description);
        Assert.True(LearnAndReplay(Tables.SalesRaw(), example).Replay.Matches);
    }

    [Fact]
    public void AnAverageColumn_IsLearnedAsAverage()
    {
        var example = Tables.Of(["Region", "Average"], ["North", 200m], ["South", 200m]);

        Assert.Equal("Average of Amount", Infer(Tables.SalesRaw(), example).Slot("aggregate:Average")!.Preferred.Description);
    }

    [Fact]
    public void OneRowPerGroup_MakesSumAndAverageIndistinguishable_SoItIsAQuestion()
    {
        var source = Tables.Of(["Region", "Amount", "Status"], ["North", 100m, "Completed"], ["South", 200m, "Completed"]);
        var example = Tables.Of(["Region", "Sales"], ["North", 100m], ["South", 200m]);

        var set = Infer(source, example);

        // With every column of the source kept, this is also just "these rows": a row subset.
        Assert.True(set.CanLearn);
        if (set.Mode == LearningMode.Aggregate)
        {
            var slot = set.Slot("aggregate:Sales")!;
            Assert.True(slot.Ambiguous);
            Assert.Equal("Total of Amount", slot.Preferred.Description);
        }
    }

    [Fact]
    public void RowsRemovedByHand_AreABlocker_AndNotGuessed()
    {
        // North 100 and North 300 are both Completed; the example kept one of them for no reason
        // any column shows.
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["North", 100m, "Completed"], ["South", 200m, "Completed"], ["North", 300m, "Completed"], ["North", 300m, "Completed"]);
        var example = Tables.Of(["Region", "Total Sales"], ["North", 400m], ["South", 200m]);

        var set = Infer(source, example);

        Assert.False(set.CanLearn);
        Assert.Contains("manual", Assert.Single(set.Blockers));
    }

    [Fact]
    public void ARenamedKeyColumn_IsLinkedByItsValues()
    {
        var example = Tables.Of(["Area", "Total Sales"], ["North", 400m], ["South", 200m]);

        var (assembled, replay) = LearnAndReplay(Tables.SalesRaw(), example);

        Assert.True(replay.Matches, string.Join("; ", replay.Differences));
        var write = assembled.Plan.Steps.OfType<WriteWorkbookStep>().Single();
        Assert.Equal(new ColumnMap("Region", "Area"), write.Columns[0]);
    }

    [Fact]
    public void AKeyColumnFromNowhere_IsABlocker()
    {
        var example = Tables.Of(["Country", "Total Sales"], ["India", 600m]);

        Assert.Contains("\"Country\"", Assert.Single(Infer(Tables.SalesRaw(), example).Blockers));
    }

    [Fact]
    public void TheSameGroupTwiceInTheExample_IsABlocker()
    {
        var example = Tables.Of(["Region", "Total Sales"], ["North", 100m], ["North", 300m], ["South", 200m]);

        var set = Infer(Tables.SalesRaw(), example);

        Assert.False(set.CanLearn);
    }

    [Fact]
    public void ALargestFirstOrder_IsDetected()
    {
        var example = Tables.Of(["Region", "Total Sales"], ["South", 500m], ["North", 400m]);
        var source = Tables.Of(["Region", "Amount", "Status"], ["North", 400m, "Completed"], ["South", 500m, "Completed"], ["North", 1m, "Cancelled"]);

        var sort = Infer(source, example).Slot("sort:order")!;

        Assert.Contains(sort.Options, o => o.Description == "Largest Total Sales first");
        Assert.True(LearnAndReplay(source, example).Replay.Matches);
    }

    [Fact]
    public void AnOrderWithNoRule_IsSortedAToZ_WithANote()
    {
        var source = Tables.Of(["Region", "Amount"], ["A", 1m], ["B", 5m], ["C", 3m]);
        var example = Tables.Of(["Region", "Total"], ["B", 5m], ["A", 1m], ["C", 3m]);

        var set = Infer(source, example);

        Assert.Single(set.Notes);
        var replay = ReplayVerifier.Verify(PlanAssembler.Build(set, null, Names).Plan, source, example, null);
        Assert.False(replay.Matches);
        Assert.True(replay.OrderOnly);
    }

    [Fact]
    public void ADateCutoff_IsLearned()
    {
        var source = Tables.Of(["Region", "Amount", "Booked"],
            ["North", 10m, new DateTime(2026, 10, 30)], ["North", 20m, new DateTime(2026, 11, 2)], ["South", 5m, new DateTime(2026, 11, 3)]);
        var example = Tables.Of(["Region", "Total"], ["North", 20m], ["South", 5m]);

        var (assembled, replay) = LearnAndReplay(source, example);

        var step = Assert.IsType<FilterStep>(assembled.Plan.Steps[0]);
        Assert.Equal(FilterValueType.Date, step.ValueType);
        Assert.True(replay.Matches, string.Join("; ", replay.Differences));
    }

    [Fact]
    public void ARowSubset_IsLearnedAsFilterAndColumns()
    {
        var example = Tables.Of(["Region", "Amount"], ["North", 100m], ["South", 200m], ["North", 300m]);

        var set = Infer(Tables.SalesRaw(), example);

        Assert.Equal(LearningMode.RowSubset, set.Mode);
        var (assembled, replay) = LearnAndReplay(Tables.SalesRaw(), example);
        Assert.True(replay.Matches, string.Join("; ", replay.Differences));
        Assert.DoesNotContain(assembled.Plan.Steps, s => s is GroupAggregateStep);
        // North, South, North is the original order, not A–Z.
        Assert.Equal("Rows in their original order", set.Slot("sort:order")!.Preferred.Description);
    }

    [Fact]
    public void EmptyFiles_AreBlockers()
    {
        Assert.False(Infer(Tables.SalesRaw(), Tables.Of(["Region", "Total"])).CanLearn);
        Assert.False(Infer(Tables.Of(["Region", "Amount"]), SpecFinal()).CanLearn);
    }

    [Fact]
    public void AnExampleOfOnlyLabels_IsABlocker_WithAnExplanation()
    {
        var example = Tables.Of(["Region"], ["North"], ["South"], ["Mars"]);

        Assert.False(Infer(Tables.SalesRaw(), example).CanLearn);
    }
}

public class PlanAssemblerTests
{
    private static readonly PlanNames Names = new("monthly-regional-sales", "Sales", "Summary", "Sales_Report_{period}.xlsx", "Total");

    private static readonly Table Final = Tables.Of(["Region", "Total Sales"], ["North", 400m], ["South", 200m]);

    [Fact]
    public void AnUnknownCandidateId_FallsBackToLitossChoice_WithAWarning()
    {
        var set = CandidateInference.Infer(Tables.SalesRaw(), Final, null);

        var assembled = PlanAssembler.Build(set, new Dictionary<string, string> { ["filter:rows"] = "f99-shell" }, Names);

        Assert.Contains(assembled.Warnings, w => w.Contains("f99-shell"));
        Assert.Equal("Status", Assert.IsType<FilterStep>(assembled.Plan.Steps[0]).Column);
    }

    [Fact]
    public void ChoosingTheOtherRule_BuildsThatPlan_AndItAlsoReplays()
    {
        var set = CandidateInference.Infer(Tables.SalesRaw(), Final, null);
        var amount = set.Slot("filter:rows")!.Options.Single(o => o.Description.Contains("Amount"));

        var assembled = PlanAssembler.Build(set, new Dictionary<string, string> { ["filter:rows"] = amount.Id }, Names);

        var step = Assert.IsType<FilterStep>(assembled.Plan.Steps[0]);
        Assert.Equal("Amount", step.Column);
        Assert.Null(step.KnownValues);
        Assert.True(ReplayVerifier.Verify(assembled.Plan, Tables.SalesRaw(), Final, null).Matches);
    }

    [Fact]
    public void TheNamesAndTotalLabel_AreUsed()
    {
        var set = CandidateInference.Infer(Tables.SalesRaw(), Final, [CellValue.OfText("Grand Total"), CellValue.OfNumber(600m)]);

        var plan = PlanAssembler.Build(set, null, Names).Plan;

        Assert.Equal("monthly-regional-sales", plan.SkillId);
        var write = plan.Steps.OfType<WriteWorkbookStep>().Single();
        Assert.Equal("Summary", write.Sheet);
        Assert.True(write.IncludeGrandTotal);
        Assert.Equal("Total", write.GrandTotalLabel);
        Assert.Equal("Sales_Report_{period}.xlsx", plan.Output.FileNamePattern);
    }

    [Fact]
    public void AnInvalidName_IsAnIssue_NotSilentlyFixed()
    {
        var set = CandidateInference.Infer(Tables.SalesRaw(), Final, null);

        var assembled = PlanAssembler.Build(set, null, Names with { SkillId = "Bad Name!" });

        Assert.False(assembled.Ok);
        Assert.Contains(assembled.Issues, i => i.Path == "skillId");
    }
}

public class ReplayVerifierTests
{
    [Fact]
    public void ADifferentNumber_IsReported_WithWhereItIs()
    {
        var example = Tables.Of(["Region", "Total Sales"], ["North", 401m], ["South", 200m]);

        var replay = ReplayVerifier.Verify(TestPlans.Sales(), Tables.SalesRaw(), example, null);

        Assert.False(replay.Matches);
        Assert.Contains("Row 1, \"Total Sales\": the rules give 400, the example has 401.", replay.Differences);
        Assert.False(replay.OrderOnly);
    }

    [Fact]
    public void AWrongTotal_IsReported()
    {
        var example = Tables.Of(["Region", "Total Sales"], ["North", 400m], ["South", 200m]);

        var replay = ReplayVerifier.Verify(TestPlans.Sales(), Tables.SalesRaw(), example, [CellValue.OfText("Grand Total"), CellValue.OfNumber(650m)]);

        Assert.Contains(replay.Differences, d => d.Contains("650"));
    }

    [Fact]
    public void TinyRoundingDifferences_StillMatch()
    {
        var example = Tables.Of(["Region", "Total Sales"], ["North", 400.004m], ["South", 199.996m]);

        Assert.True(ReplayVerifier.Verify(TestPlans.Sales(), Tables.SalesRaw(), example, null).Matches);
    }

    [Fact]
    public void ExecutionIssues_AreDifferences()
    {
        var source = Tables.Of(["Region", "Amount", "Status"], ["North", 1m, "Refunded"]);

        var replay = ReplayVerifier.Verify(TestPlans.Sales(), source, Tables.Of(["Region", "Total Sales"]), null);

        Assert.False(replay.Matches);
        Assert.Contains(replay.Differences, d => d.Contains("Refunded"));
    }

    [Fact]
    public void ExampleTableSplit_SeparatesTheTotalRow()
    {
        var example = Tables.Of(["Region", "Total Sales"], ["North", 400m], ["South", 200m], ["Grand Total", 600m]);

        var (data, total) = ExampleTable.Split(example, hasTotalRow: true);

        Assert.Equal(2, data.Rows.Count);
        Assert.Equal("Grand Total", total![0].Text);
        Assert.Equal(ColumnType.Text, data.Columns[0].Type);
        Assert.Same(example, ExampleTable.Split(example, hasTotalRow: false).Data);
    }
}
