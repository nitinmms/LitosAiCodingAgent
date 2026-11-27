using Litos.Office.Data;

namespace Litos.Office.Learning;

/// <summary>The completed example split into its data rows and its totals row (when the reader
/// found one), because the totals row is compared with the plan's grand total, not as data.</summary>
public static class ExampleTable
{
    public static (Table Data, CellValue[]? Total) Split(Table example, bool hasTotalRow)
    {
        if (!hasTotalRow || example.Rows.Count == 0)
            return (example, null);
        var rows = example.Rows.Take(example.Rows.Count - 1).ToList();
        var columns = example.Columns.Select((c, i) => c with { Type = Table.TypeOf(rows.Select(r => r[i])) }).ToList();
        return (new Table(columns, rows), example.Rows[^1]);
    }
}
