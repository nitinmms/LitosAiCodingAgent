using Litos.Office.Plan;

namespace Litos.Office.Tests;

/// <summary>The spec's §6 plan, and small variations of it, for tests.</summary>
internal static class TestPlans
{
    public static WorkflowPlan Sales(params StepSpec[] steps) => new(
        WorkflowPlan.CurrentSchemaVersion,
        "monthly-regional-sales",
        1,
        [new PlanInput("sales", "xlsx", "Sales", ["Region", "Amount", "Status"])],
        steps.Length > 0 ? steps : SalesSteps(),
        new PlanOutput("xlsx", "Sales_Report_{period}.xlsx", false),
        PlanPolicies.Strict);

    public static StepSpec[] SalesSteps() =>
    [
        new FilterStep("Status", FilterOperator.Equals, FilterValueType.Text, Value: "Completed", KnownValues: ["Completed", "Cancelled"]),
        new GroupAggregateStep(["Region"], [new AggregateSpec(AggregateFunction.Sum, "Total Sales", "Amount")]),
        new SortStep([new SortKey("Region", SortDirection.Ascending)]),
        Write(("Region", "Region"), ("Total Sales", "Total Sales")),
    ];

    public static readonly Data.NumberFormat Rupees = new(2, Data.Grouping.Indian, "₹");

    /// <summary>The same sales rules, written as a Word report with a total and a month field.</summary>
    public static WorkflowPlan SalesDocument(params DocumentField[] fields) => Sales() with
    {
        Steps = [.. SalesSteps()[..^1], WriteDocument(fields)],
        Output = new PlanOutput("docx", "Sales Report {date}.docx", false),
    };

    public static WriteDocumentStep WriteDocument(params DocumentField[] fields) =>
        new(PlanValidator.DocumentTemplateFileName,
            [new ColumnMap("Region", "Region"), new ColumnMap("Total Sales", "Total Sales", Number: Rupees)],
            true,
            fields.Length > 0
                ? fields
                : [new DocumentField("f1", new ScalarSource(ScalarKind.GrandTotal, "Total Sales"), Number: Rupees),
                   new DocumentField("f2", new ScalarSource(ScalarKind.PreviousMonth), Date: new Data.DateFormat("MMMM yyyy"))],
            "Total");

    public static WriteWorkbookStep Write(params (string From, string As)[] columns) =>
        new(PlanValidator.TemplateFileName, "Summary", columns.Select(c => new ColumnMap(c.From, c.As)).ToList(), true, "Grand Total");
}
