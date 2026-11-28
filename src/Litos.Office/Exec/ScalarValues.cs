using Litos.Office.Data;
using Litos.Office.Plan;

namespace Litos.Office.Exec;

/// <summary>A field's value for one run, and the text the report shows for it.</summary>
public sealed record ScalarValue(string Id, CellValue Value, string Text);

/// <summary>
/// The values a Word report's or a deck's fields take on a run (Word design §3 ScalarValues), in one place so
/// learning, the test run and a scheduled run can't disagree. Everything comes from the run's own
/// data and clock: grand totals of report columns, row counts, the smallest or largest value of an
/// input column over all its rows, and the run's date.
/// </summary>
public static class ScalarValues
{
    public static IReadOnlyList<ScalarValue> Compute(WriteFilledStep step, Table source, ExecResult result, DateTimeOffset now) =>
        [.. step.Fields.Select(f =>
        {
            var value = ValueOf(f.Source, step, source, result, now);
            return new ScalarValue(f.Id, value, Format(value, f.Number, f.Date));
        })];

    /// <summary>The value, or <see cref="CellValue.Empty"/> when there is none (a min of a column
    /// with no values): a run treats that as a failure rather than writing a blank.</summary>
    public static CellValue ValueOf(ScalarSource source, WriteFilledStep step, Table input, ExecResult result, DateTimeOffset now)
    {
        var today = now.DateTime.Date;
        switch (source.Kind)
        {
            case ScalarKind.GrandTotal:
                var index = step.Columns.ToList().FindIndex(c => c.As == source.Column);
                return index < 0 ? CellValue.Empty : CellValue.OfNumber(result.Output.Rows.Sum(r => r[index].Number ?? 0m));
            case ScalarKind.OutputRowCount:
                return CellValue.OfNumber(result.Output.Rows.Count);
            case ScalarKind.IncludedRows:
                return CellValue.OfNumber(result.Accounting.Included);
            case ScalarKind.ExcludedRows:
                return CellValue.OfNumber(result.Accounting.Excluded);
            case ScalarKind.SourceRows:
                return CellValue.OfNumber(result.Accounting.SourceRows);
            case ScalarKind.ColumnMin or ScalarKind.ColumnMax:
                return Extreme(input, source.Column, source.Kind == ScalarKind.ColumnMax);
            case ScalarKind.RunDate:
                return CellValue.OfDate(today);
            case ScalarKind.RunMonth:
                return CellValue.OfDate(new DateTime(today.Year, today.Month, 1));
            case ScalarKind.PreviousMonth:
                return CellValue.OfDate(new DateTime(today.Year, today.Month, 1).AddMonths(-1));
            case ScalarKind.Fixed:
                return string.IsNullOrEmpty(source.Text) ? CellValue.Empty : CellValue.OfText(source.Text);
            default:
                return CellValue.Empty;
        }
    }

    /// <summary>The text a value reads as in the report. A value whose kind doesn't fit the format
    /// (which the validator prevents) reads as it displays, never as a guess.</summary>
    public static string Format(CellValue value, NumberFormat? number, DateFormat? date) => value.Kind switch
    {
        CellKind.Number when number is not null => TextValues.FormatNumber(value.Number!.Value, number),
        CellKind.Date when date is not null => TextValues.FormatDate(value.Date!.Value, date),
        _ => value.ToDisplay(),
    };

    private static CellValue Extreme(Table input, string? column, bool max)
    {
        var index = column is null ? -1 : input.IndexOf(column);
        if (index < 0)
            return CellValue.Empty;
        var values = input.ColumnValues(index).Where(v => v.Kind is CellKind.Number or CellKind.Date).ToList();
        if (values.Count == 0 || values.Any(v => v.Kind != values[0].Kind))
            return CellValue.Empty;
        return values[0].Kind == CellKind.Number
            ? CellValue.OfNumber(max ? values.Max(v => v.Number!.Value) : values.Min(v => v.Number!.Value))
            : CellValue.OfDate(max ? values.Max(v => v.Date!.Value) : values.Min(v => v.Date!.Value));
    }
}
