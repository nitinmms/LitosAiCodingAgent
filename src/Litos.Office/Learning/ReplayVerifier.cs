using Litos.Office.Data;
using Litos.Office.Exec;
using Litos.Office.Plan;

namespace Litos.Office.Learning;

/// <param name="OrderOnly">Every row matches, but in a different order.</param>
public sealed record ReplayResult(bool Matches, IReadOnlyList<string> Differences, bool OrderOnly);

/// <summary>
/// Runs a plan on the original file and compares the result with the completed example (spec §5
/// step 7). Necessary, not sufficient: a match proves the plan reproduces this example; the fresh
/// test proves it carries over. Numbers compare within half a cent, so a figure typed as 400 and
/// one computed as 400.0000001 agree, but 400 and 401 never do.
/// </summary>
public static class ReplayVerifier
{
    public const int MaxDifferences = 20;

    public static ReplayResult Verify(WorkflowPlan plan, Table source, Table example, CellValue[]? exampleTotal, decimal tolerance = 0.005m)
    {
        var result = PlanExecutor.Execute(plan, source);
        if (!result.Ok)
            return new ReplayResult(false, result.Issues.Select(i => i.Message).Take(MaxDifferences).ToList(), false);

        var differences = new List<string>();
        var output = result.Output;
        if (!output.ColumnNames.SequenceEqual(example.ColumnNames, StringComparer.Ordinal))
            return new ReplayResult(false, [$"The report's columns would be {string.Join(", ", output.ColumnNames)}, but the example has {string.Join(", ", example.ColumnNames)}."], false);

        if (output.Rows.Count != example.Rows.Count)
            differences.Add($"The report would have {output.Rows.Count} row(s), but the example has {example.Rows.Count}.");
        else
        {
            for (var r = 0; r < output.Rows.Count && differences.Count < MaxDifferences; r++)
                for (var c = 0; c < output.Columns.Count && differences.Count < MaxDifferences; c++)
                    if (!Same(output.Rows[r][c], example.Rows[r][c], tolerance))
                        differences.Add($"Row {r + 1}, \"{output.Columns[c].Name}\": the rules give {Show(output.Rows[r][c])}, the example has {Show(example.Rows[r][c])}.");
        }

        if (exampleTotal is not null && result.GrandTotal is null)
            differences.Add("The example has a totals row, but the report wouldn't.");
        else if (exampleTotal is not null && result.GrandTotal is { } total)
            for (var c = 0; c < Math.Min(total.Length, exampleTotal.Length); c++)
                if (exampleTotal[c].Kind == CellKind.Number && !Same(total[c], exampleTotal[c], tolerance))
                    differences.Add($"The total of \"{output.Columns[c].Name}\" would be {Show(total[c])}, but the example's total is {Show(exampleTotal[c])}.");

        if (differences.Count == 0)
            return new ReplayResult(true, [], false);

        var orderOnly = output.Rows.Count == example.Rows.Count && SameRowsAnyOrder(output, example, tolerance)
                        && differences.All(d => d.StartsWith("Row ", StringComparison.Ordinal));
        return new ReplayResult(false, differences, orderOnly);
    }

    private static bool SameRowsAnyOrder(Table output, Table example, decimal tolerance)
    {
        var remaining = example.Rows.ToList();
        foreach (var row in output.Rows)
        {
            var match = remaining.FindIndex(e => e.Zip(row).All(p => Same(p.Second, p.First, tolerance)));
            if (match < 0)
                return false;
            remaining.RemoveAt(match);
        }
        return true;
    }

    private static bool Same(CellValue actual, CellValue expected, decimal tolerance)
    {
        if (actual.IsEmpty || expected.IsEmpty)
            return actual.IsEmpty == expected.IsEmpty;
        if (actual.Kind == CellKind.Number && expected.Kind == CellKind.Number)
            return Math.Abs(actual.Number!.Value - expected.Number!.Value) <= tolerance;
        if (actual.Kind == CellKind.Date && expected.Kind == CellKind.Date)
            return actual.Date!.Value == expected.Date!.Value;
        return string.Equals(actual.ToDisplay().Trim(), expected.ToDisplay().Trim(), StringComparison.Ordinal);
    }

    private static string Show(CellValue value) => value.IsEmpty ? "nothing" : value.ToDisplay();
}
