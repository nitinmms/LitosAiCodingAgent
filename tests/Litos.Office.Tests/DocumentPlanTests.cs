using Litos.Office.Data;
using Litos.Office.Exec;
using Litos.Office.Plan;
using static Litos.Office.Tests.TestPlans;

namespace Litos.Office.Tests;

/// <summary>
/// The writeDocument step (Word design §3 Plan/): strict JSON like every other step, validator
/// rules for its formats and fields, and ScalarValues, which computes what each field says.
/// </summary>
public class DocumentPlanTests
{
    private static IReadOnlyList<PlanIssue> Issues(WorkflowPlan plan) => PlanValidator.Validate(plan);

    private static WorkflowPlan WithFields(params DocumentField[] fields) => SalesDocument(fields);

    private static WorkflowPlan WithWrite(WriteDocumentStep write) => SalesDocument() with { Steps = [.. SalesSteps()[..^1], write] };

    private static void AssertIssue(WorkflowPlan plan, string path, string? text = null)
    {
        var issues = Issues(plan);
        Assert.Contains(issues, i => i.Path.StartsWith(path, StringComparison.Ordinal) && (text is null || i.Message.Contains(text, StringComparison.Ordinal)));
    }

    // ---- JSON --------------------------------------------------------------------------------

    [Fact]
    public void ADocumentPlan_RoundTrips()
    {
        var plan = SalesDocument();

        var json = PlanJson.Serialize(plan);
        Assert.True(PlanJson.TryParse(json, out WorkflowPlan? parsed, out var error), error);
        Assert.Equal(json, PlanJson.Serialize(parsed!));
        var write = Assert.IsType<WriteDocumentStep>(parsed!.Steps[^1]);
        Assert.Equal(Rupees, write.Columns[1].Number);
        Assert.Equal("MMMM yyyy", write.Fields[1].Date!.Pattern);
    }

    [Fact]
    public void TheJson_IsCamelCase_AndHasOneCopyOfEachProperty()
    {
        var json = PlanJson.Serialize(SalesDocument());

        Assert.Contains("\"op\": \"writeDocument\"", json);
        Assert.Contains("\"grouping\": \"indian\"", json);
        Assert.Contains("\"kind\": \"previousMonth\"", json);
        Assert.Contains("\"kind\": \"grandTotal\"", json);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "\"includeGrandTotal\""));
        Assert.DoesNotContain("monthOnly", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnExcelPlansJson_IsUnchangedByColumnFormats()
    {
        var json = PlanJson.Serialize(Sales());

        Assert.DoesNotContain("\"number\"", json);
        Assert.DoesNotContain("\"date\"", json);
        Assert.Contains("\"op\": \"writeWorkbook\"", json);
    }

    [Theory]
    [InlineData("\"kind\": \"grandTotal\"", "\"kind\": \"everything\"")]
    [InlineData("\"grouping\": \"indian\"", "\"grouping\": \"chinese\"")]
    [InlineData("\"id\": \"f1\",", "\"id\": \"f1\", \"script\": \"x\",")]
    [InlineData("\"pattern\": \"MMMM yyyy\"", "\"pattern\": \"MMMM yyyy\", \"culture\": \"fr\"")]
    public void UnknownValuesAndFields_InADocumentStep_AreRefused(string from, string to)
    {
        var json = PlanJson.Serialize(SalesDocument());
        Assert.Contains(from, json);

        Assert.False(PlanJson.TryParse(json.Replace(from, to, StringComparison.Ordinal), out WorkflowPlan? _, out var error));
        Assert.NotNull(error);
    }

    // ---- validator ---------------------------------------------------------------------------

    [Fact]
    public void TheSalesDocumentPlan_IsValid()
    {
        Assert.Empty(Issues(SalesDocument()));
    }

    [Fact]
    public void AnEmptyFieldList_IsValid()
    {
        Assert.Empty(Issues(WithWrite(WriteDocument() with { Fields = [] })));
    }

    [Fact]
    public void TheOutputFormat_MustMatchTheWriteStep()
    {
        AssertIssue(SalesDocument() with { Output = new PlanOutput("xlsx", "Sales {date}.xlsx", false) }, "output.format", "\"docx\"");
        AssertIssue(Sales() with { Output = new PlanOutput("docx", "Sales {date}.docx", false) }, "output.format", "\"xlsx\"");
        AssertIssue(SalesDocument() with { Output = new PlanOutput("docx", "Sales {date}.xlsx", false) }, "output.fileNamePattern", ".docx");
    }

    [Fact]
    public void TheTemplate_MustBeTheSkillsOwnDocx()
    {
        AssertIssue(WithWrite(WriteDocument() with { Template = PlanValidator.TemplateFileName }), "steps[3].template");
        AssertIssue(WithWrite(WriteDocument() with { Template = "../other.docx" }), "steps[3].template");
    }

    [Fact]
    public void OnlyTheLastStep_MayWriteTheReport_InEitherForm()
    {
        var plan = SalesDocument() with { Steps = [SalesSteps()[0], WriteDocument(), .. SalesSteps()[1..]] };

        AssertIssue(plan, "steps[1]", "Only the last step");
    }

    [Fact]
    public void AWorkbookColumn_MayNotHaveAFormat()
    {
        var write = Write(("Region", "Region"), ("Total Sales", "Total Sales"));
        write = write with { Columns = [write.Columns[0], write.Columns[1] with { Number = Rupees }] };

        AssertIssue(Sales(SalesSteps()[0], SalesSteps()[1], write), "steps[2].columns", "workbook");
    }

    [Theory]
    [InlineData("f0")]
    [InlineData("f")]
    [InlineData("F1")]
    [InlineData("g1")]
    [InlineData("f1000")]
    [InlineData("f01")]
    [InlineData("{{f1}}")]
    public void FieldIds_AreFAndANumber(string id)
    {
        AssertIssue(WithFields(new DocumentField(id, new ScalarSource(ScalarKind.OutputRowCount), Number: new NumberFormat(0, Grouping.None))), "steps[3].fields[0].id");
    }

    [Fact]
    public void DuplicateFieldIds_AreRefused()
    {
        var field = new DocumentField("f1", new ScalarSource(ScalarKind.OutputRowCount), Number: new NumberFormat(0, Grouping.None));

        AssertIssue(WithFields(field, field), "steps[3].fields[1].id", "Two fields");
    }

    [Fact]
    public void TooManyFields_AreRefused()
    {
        var fields = Enumerable.Range(1, PlanValidator.MaxFields + 1)
            .Select(i => new DocumentField($"f{i}", new ScalarSource(ScalarKind.SourceRows), Number: new NumberFormat(0, Grouping.None))).ToArray();

        AssertIssue(WithFields(fields), "steps[3].fields", "At most");
        Assert.Empty(Issues(WithFields(fields[..PlanValidator.MaxFields])));
    }

    [Fact]
    public void AGrandTotal_MustBeOfANumberColumnOfTheReport()
    {
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.GrandTotal, "Amount"), Number: Rupees)), "steps[3].fields[0].source.column", "isn't a column of the report");
        // Column types are only known against the real file.
        var context = new SchemaContext("Sales", new Dictionary<string, ColumnType> { ["Region"] = ColumnType.Text, ["Amount"] = ColumnType.Number, ["Status"] = ColumnType.Text });
        Assert.Contains(PlanValidator.Validate(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.GrandTotal, "Region"), Number: Rupees)), context),
            i => i.Path == "steps[3].fields[0].source.column" && i.Message.Contains("isn't a number column"));
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.GrandTotal), Number: Rupees)), "steps[3].fields[0].source.column");
    }

    [Fact]
    public void AMinOrMax_MustBeOfAnInputColumn_EvenOneTheGroupingDropped()
    {
        var ok = new DocumentField("f1", new ScalarSource(ScalarKind.ColumnMax, "Amount"), Number: Rupees);
        var missing = new DocumentField("f1", new ScalarSource(ScalarKind.ColumnMin, "Total Sales"), Number: Rupees);

        Assert.Empty(Issues(WithFields(ok)));
        AssertIssue(WithFields(missing), "steps[3].fields[0].source.column", "isn't a column of the input");
    }

    [Fact]
    public void AMinOrMaxOfATextColumn_IsRefused_OnTheRealFile()
    {
        var plan = WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.ColumnMax, "Region"), Number: Rupees));
        var context = new SchemaContext("Sales", new Dictionary<string, ColumnType> { ["Region"] = ColumnType.Text, ["Amount"] = ColumnType.Number, ["Status"] = ColumnType.Text });

        Assert.Contains(PlanValidator.Validate(plan, context), i => i.Path == "steps[3].fields[0].source.column" && i.Message.Contains("number or date"));
    }

    [Fact]
    public void KindsWithoutAColumn_RefuseOne()
    {
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.RunDate, "Amount"), Date: new DateFormat("d MMMM yyyy"))), "steps[3].fields[0].source.column", "doesn't take a column");
    }

    [Fact]
    public void AField_NeedsAFormatThatFitsItsValue()
    {
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.RunDate))), "steps[3].fields[0]", "Say how");
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.RunDate), Number: Rupees)), "steps[3].fields[0].number", "date");
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.SourceRows), Date: new DateFormat("MMMM yyyy"))), "steps[3].fields[0].date", "number");
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.SourceRows), Number: Rupees, Date: new DateFormat("MMMM yyyy"))), "steps[3].fields[0]", "not both");
    }

    [Theory]
    [InlineData("yyyy")]
    [InlineData("dddd, MMMM d")]
    [InlineData("MM/dd/yyyy")]
    [InlineData("")]
    public void DatePatterns_ComeFromTheFixedList(string pattern)
    {
        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.RunDate), Date: new DateFormat(pattern))), "steps[3].fields[0].date.pattern");
    }

    [Theory]
    [InlineData(-1, "", "")]
    [InlineData(7, "", "")]
    [InlineData(2, "{{f1}}", "")]
    [InlineData(2, "", "<w:t>")]
    [InlineData(2, "123456789", "")]
    [InlineData(2, "Rs1", "")]
    [InlineData(2, "a\nb", "")]
    public void NumberFormats_AreBounded(int decimals, string prefix, string suffix)
    {
        var format = new NumberFormat(decimals, Grouping.Western, prefix, suffix);

        AssertIssue(WithFields(new DocumentField("f1", new ScalarSource(ScalarKind.SourceRows), Number: format)), "steps[3].fields[0].number");
        AssertIssue(WithWrite(WriteDocument() with { Columns = [new ColumnMap("Region", "Region"), new ColumnMap("Total Sales", "Total Sales", Number: format)] }), "steps[3].columns[1].number");
    }

    [Fact]
    public void AColumnFormat_MustFitTheColumnsType()
    {
        var write = WriteDocument() with { Columns = [new ColumnMap("Region", "Region"), new ColumnMap("Total Sales", "Total Sales", Date: new DateFormat("MMMM yyyy"))] };

        AssertIssue(WithWrite(write), "steps[3].columns[1].date", "number");
    }

    [Fact]
    public void TheDocumentStep_KeepsTheWorkbookColumnRules()
    {
        var write = WriteDocument() with { Columns = [new ColumnMap("Region", "Region"), new ColumnMap("Total Sales", "Region")] };

        AssertIssue(WithWrite(write), "steps[3].columns[1].as", "Two report columns");
        AssertIssue(WithWrite(WriteDocument() with { Columns = [] }), "steps[3].columns");
    }

    // ---- ScalarValues ------------------------------------------------------------------------

    private static (Table Source, ExecResult Result) Run(WorkflowPlan plan)
    {
        var source = Tables.Of(["Region", "Amount", "Status"],
            ["East", 1250.50m, "Completed"],
            ["North", 1234567m, "Completed"],
            ["East", 100m, "Cancelled"],
            ["West", 99.995m, "Completed"]);
        return (source, PlanExecutor.Execute(plan, source));
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 30, 0, TimeSpan.FromHours(5.5));

    [Fact]
    public void ScalarValues_ComputeEachKind()
    {
        var number = new NumberFormat(0, Grouping.None);
        var day = new DateFormat("d MMMM yyyy");
        var plan = WithFields(
            new DocumentField("f1", new ScalarSource(ScalarKind.GrandTotal, "Total Sales"), Number: Rupees),
            new DocumentField("f2", new ScalarSource(ScalarKind.OutputRowCount), Number: number),
            new DocumentField("f3", new ScalarSource(ScalarKind.IncludedRows), Number: number),
            new DocumentField("f4", new ScalarSource(ScalarKind.ExcludedRows), Number: number),
            new DocumentField("f5", new ScalarSource(ScalarKind.SourceRows), Number: number),
            new DocumentField("f6", new ScalarSource(ScalarKind.ColumnMax, "Amount"), Number: new NumberFormat(2, Grouping.Western)),
            new DocumentField("f7", new ScalarSource(ScalarKind.ColumnMin, "Amount"), Number: new NumberFormat(2, Grouping.Western)),
            new DocumentField("f8", new ScalarSource(ScalarKind.RunDate), Date: day),
            new DocumentField("f9", new ScalarSource(ScalarKind.RunMonth), Date: new DateFormat("MMMM yyyy")),
            new DocumentField("f10", new ScalarSource(ScalarKind.PreviousMonth), Date: new DateFormat("MMM yyyy")));
        Assert.Empty(Issues(plan));
        var (source, result) = Run(plan);

        var values = ScalarValues.Compute((WriteDocumentStep)plan.Steps[^1], source, result, Now).ToDictionary(v => v.Id, v => v.Text);

        Assert.Equal("₹12,35,917.50", values["f1"]); // 1250.50 + 1234567 + 99.995 = 1235917.495, rounded half away
        Assert.Equal("3", values["f2"]);
        Assert.Equal("3", values["f3"]);
        Assert.Equal("1", values["f4"]);
        Assert.Equal("4", values["f5"]);
        Assert.Equal("1,234,567.00", values["f6"]);
        Assert.Equal("100.00", values["f7"]); // over all rows, including excluded ones
        Assert.Equal("3 December 2026", values["f8"]);
        Assert.Equal("December 2026", values["f9"]);
        Assert.Equal("Nov 2026", values["f10"]);
    }

    [Fact]
    public void PreviousMonth_CrossesTheYear()
    {
        var step = WriteDocument();
        var (source, result) = Run(SalesDocument());

        var value = ScalarValues.ValueOf(new ScalarSource(ScalarKind.PreviousMonth), step, source, result, new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal(CellValue.OfDate(new DateTime(2026, 12, 1)), value);
    }

    [Fact]
    public void AMinOfAColumnWithNoValues_IsEmpty()
    {
        var source = Tables.Of(["Region", "Amount", "Status"], ["East", null, "Completed"]);
        var result = PlanExecutor.Execute(SalesDocument(), source);

        Assert.True(ScalarValues.ValueOf(new ScalarSource(ScalarKind.ColumnMin, "Amount"), WriteDocument(), source, result, Now).IsEmpty);
        Assert.True(ScalarValues.ValueOf(new ScalarSource(ScalarKind.ColumnMin, "Nope"), WriteDocument(), source, result, Now).IsEmpty);
    }

    [Fact]
    public void Format_FallsBackToTheDisplay_WhenTheKindDoesntFit()
    {
        Assert.Equal("12.5", ScalarValues.Format(CellValue.OfNumber(12.5m), null, new DateFormat("MMMM yyyy")));
        Assert.Equal("", ScalarValues.Format(CellValue.Empty, Rupees, null));
    }

    [Fact]
    public void TheExecutor_RunsADocumentPlan_LikeAWorkbookPlan()
    {
        var (_, document) = Run(SalesDocument());
        var (_, workbook) = Run(Sales());

        Assert.True(document.Ok);
        Assert.Equal(workbook.Output.Rows.Select(r => string.Join("|", r.Select(c => c.ToDisplay()))),
            document.Output.Rows.Select(r => string.Join("|", r.Select(c => c.ToDisplay()))));
        Assert.Equal("Total", document.GrandTotal![0].Text);
    }
}
