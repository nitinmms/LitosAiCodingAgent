using System.Text.Json.Serialization;
using Litos.Office.Data;

namespace Litos.Office.Plan;

/// <summary>
/// The executable form of a learned skill (design §4, spec §6 "typed workflow plan"). It is data,
/// not code: a fixed list of operations that <see cref="Exec.PlanExecutor"/> knows how to run, and
/// nothing a model writes can add a new kind of step. Litos assembles a plan from candidates it
/// computed itself; the model only chooses among them.
/// </summary>
public sealed record WorkflowPlan(
    int SchemaVersion,
    string SkillId,
    int Version,
    IReadOnlyList<PlanInput> Inputs,
    IReadOnlyList<StepSpec> Steps,
    PlanOutput Output,
    PlanPolicies Policies)
{
    public const int CurrentSchemaVersion = 1;
}

public sealed record PlanInput(string Id, string Format, string? Sheet, IReadOnlyList<string> RequiredColumns);

[JsonPolymorphic(
    TypeDiscriminatorPropertyName = "op",
    UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization,
    IgnoreUnrecognizedTypeDiscriminators = false)]
[JsonDerivedType(typeof(FilterStep), "filter")]
[JsonDerivedType(typeof(GroupAggregateStep), "groupAggregate")]
[JsonDerivedType(typeof(SortStep), "sort")]
[JsonDerivedType(typeof(DerivedColumnStep), "derivedColumn")]
[JsonDerivedType(typeof(WriteWorkbookStep), "writeWorkbook")]
[JsonDerivedType(typeof(WriteDocumentStep), "writeDocument")]
[JsonDerivedType(typeof(WritePresentationStep), "writePresentation")]
public abstract record StepSpec;

public enum FilterOperator { Equals, NotEquals, In, NotIn, Gt, Gte, Lt, Lte }

public enum FilterValueType { Text, Number, Date }

/// <summary>Keeps the rows that match. <paramref name="Value"/> and <paramref name="Values"/> are
/// strings in JSON — numbers as invariant decimals ("120.50"), dates as yyyy-MM-dd — so nothing
/// round-trips through a float. <paramref name="KnownValues"/> are the values this column held when
/// the skill was learned: a run meeting a new one stops rather than guessing which side it falls on.</summary>
public sealed record FilterStep(
    string Column,
    FilterOperator Operator,
    FilterValueType ValueType,
    string? Value = null,
    IReadOnlyList<string>? Values = null,
    IReadOnlyList<string>? KnownValues = null) : StepSpec;

public enum AggregateFunction { Sum, Count, Avg, Min, Max }

public sealed record AggregateSpec(AggregateFunction Function, string As, string? Column = null);

public sealed record GroupAggregateStep(IReadOnlyList<string> GroupBy, IReadOnlyList<AggregateSpec> Aggregates) : StepSpec;

public enum SortDirection { Ascending, Descending }

public sealed record SortKey(string Column, SortDirection Direction);

public sealed record SortStep(IReadOnlyList<SortKey> Keys) : StepSpec;

public enum DerivedFunction { Add, Sub, Mul, Div, Round, Year, Month }

/// <summary>Exactly one of <paramref name="Column"/> or <paramref name="Number"/>.</summary>
public sealed record Operand(string? Column = null, string? Number = null);

public sealed record DerivedExpr(DerivedFunction Fn, IReadOnlyList<Operand> Args);

public sealed record DerivedColumnStep(string Name, DerivedExpr Expr) : StepSpec;

/// <summary>One report column. <paramref name="Number"/> and <paramref name="Date"/> say how a
/// Word report writes its values (at most one is set); an Excel report keeps the cell types and the
/// template's styles instead, so they are always null there.</summary>
public sealed record ColumnMap(string From, string As, NumberFormat? Number = null, DateFormat? Date = null);

/// <summary>The last step, always: which columns go into the report, in which order and under which
/// headings, with or without a grand-total row. What it is written into is the subclass's business.</summary>
public abstract record WriteStep : StepSpec
{
    public abstract string Template { get; init; }

    public abstract IReadOnlyList<ColumnMap> Columns { get; init; }

    public abstract bool IncludeGrandTotal { get; init; }

    public abstract string? GrandTotalLabel { get; init; }
}

/// <summary>Writes the report onto a sheet of the stored workbook template.</summary>
public sealed record WriteWorkbookStep(
    string Template,
    string Sheet,
    IReadOnlyList<ColumnMap> Columns,
    bool IncludeGrandTotal,
    string? GrandTotalLabel = null) : WriteStep;

/// <summary>A report written by filling a stored template (a Word report or a deck): its table
/// from the output rows, and each field's value where the example had it.</summary>
public abstract record WriteFilledStep : WriteStep
{
    public abstract IReadOnlyList<DocumentField> Fields { get; init; }
}

/// <summary>Writes the report into the stored Word template (Word design §3): one row of its data
/// table per output row, the totals row when asked for, and each field's value where the example
/// had it.</summary>
public sealed record WriteDocumentStep(
    string Template,
    IReadOnlyList<ColumnMap> Columns,
    bool IncludeGrandTotal,
    IReadOnlyList<DocumentField> Fields,
    string? GrandTotalLabel = null) : WriteFilledStep;

/// <summary>Writes the report into the stored deck (PowerPoint design §3): the same shape as a
/// Word report. Slides are never added, removed or reordered; only text and the data table's rows
/// change.</summary>
public sealed record WritePresentationStep(
    string Template,
    IReadOnlyList<ColumnMap> Columns,
    bool IncludeGrandTotal,
    IReadOnlyList<DocumentField> Fields,
    string? GrandTotalLabel = null) : WriteFilledStep;

public enum ScalarKind
{
    /// <summary>The grand total of an output column (whether or not the table shows a totals row).</summary>
    GrandTotal,
    OutputRowCount,
    IncludedRows,
    ExcludedRows,
    SourceRows,

    /// <summary>The smallest value of a source column (a number or a date).</summary>
    ColumnMin,
    ColumnMax,

    /// <summary>The day the report is made.</summary>
    RunDate,

    /// <summary>The month the report is made in.</summary>
    RunMonth,

    /// <summary>The month before the one the report is made in (November's report, run in early December).</summary>
    PreviousMonth,

    /// <summary>The example's own text, kept as it was: what the user chose for a value that
    /// shouldn't change from report to report.</summary>
    Fixed,
}

/// <summary>Where a field's value comes from. <paramref name="Column"/> for a grand total, min or
/// max; <paramref name="Text"/> for a fixed value only.</summary>
public sealed record ScalarSource(ScalarKind Kind, string? Column = null, string? Text = null);

/// <summary>A value written into the report's text where the example had one. Exactly one of
/// <paramref name="Number"/> or <paramref name="Date"/>, to match what the source produces; neither
/// for a fixed text.</summary>
public sealed record DocumentField(string Id, ScalarSource Source, NumberFormat? Number = null, DateFormat? Date = null);

public sealed record PlanOutput(string Format, string FileNamePattern, bool Overwrite);

public enum PolicyAction { Fail, Keep }

/// <summary>What a run does on data the skill wasn't taught about. In v1 an unknown filter value
/// and a non-number in a number column always stop the run; a blank group key may be kept as its
/// own group if the user chose that.</summary>
public sealed record PlanPolicies(PolicyAction UnknownValue, PolicyAction BlankKey, PolicyAction InvalidNumber)
{
    public static PlanPolicies Strict { get; } = new(PolicyAction.Fail, PolicyAction.Fail, PolicyAction.Fail);
}

/// <summary>The checks a run must pass before its output is published (validation.json).</summary>
public sealed record ValidationSpec(int SchemaVersion, IReadOnlyList<ValidationRule> Rules);

public sealed record ValidationRule(string Id, string? Column = null);
