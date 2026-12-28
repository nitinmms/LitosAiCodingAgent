using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>Reads a shared spreadsheet or CSV as rows of values, for run_script's readTable.</summary>
public static class TableReader
{
    public const int MaxRows = 50_000;

    /// <summary>The sheet's rows (the first sheet, or the one named), numbers as numbers, the header row included.</summary>
    public static List<List<object?>> Read(string path, string? sheet = null)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".csv" or ".tsv" or ".txt") return Csv(File.ReadAllText(path), extension == ".tsv" ? '\t' : (char?)null);
        if (extension is not (".xlsx" or ".xlsm")) throw new MakeProblem($"\"{Path.GetFileName(path)}\" isn't a spreadsheet or CSV file.");
        using var book = new XLWorkbook(path);
        var ws = sheet is null ? book.Worksheet(1)
            : book.Worksheets.FirstOrDefault(s => string.Equals(s.Name, sheet, StringComparison.OrdinalIgnoreCase))
              ?? throw new MakeProblem($"There's no sheet \"{sheet}\". The sheets are: {string.Join(", ", book.Worksheets.Select(s => s.Name))}.");
        var rows = new List<List<object?>>();
        if (ws.RangeUsed() is not { } used) return rows;
        foreach (var row in used.Rows())
        {
            if (rows.Count >= MaxRows) break;
            rows.Add([.. row.Cells().Select(c => c.Value.Type switch
            {
                XLDataType.Number => (object?)c.Value.GetNumber(),
                XLDataType.Boolean => c.Value.GetBoolean(),
                XLDataType.DateTime => c.Value.GetDateTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                XLDataType.Blank => null,
                _ => c.Value.ToString(CultureInfo.InvariantCulture),
            })]);
        }
        return rows;
    }

    /// <summary>CSV with quoted fields; the separator is guessed from the first line when not given (comma, semicolon or tab).</summary>
    public static List<List<object?>> Csv(string text, char? separator = null)
    {
        var first = text.Split('\n', 2)[0];
        var sep = separator ?? new[] { ',', ';', '\t' }.OrderByDescending(c => first.Count(x => x == c)).First();
        var rows = new List<List<object?>>();
        var row = new List<object?>();
        var field = new StringBuilder();
        var quoted = false;
        void EndField()
        {
            var value = field.ToString();
            row.Add(double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && value.Trim().Length > 0 ? d : value.Length == 0 ? null : value);
            field.Clear();
        }
        for (var i = 0; i < text.Length && rows.Count < MaxRows; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == sep) EndField();
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                EndField();
                rows.Add(row);
                row = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) { EndField(); rows.Add(row); }
        return rows;
    }
}
