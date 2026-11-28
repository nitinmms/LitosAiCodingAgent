using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Litos.Office.Exec;
using Litos.Office.Plan;

namespace Litos.Office.Reports;

/// <summary>A filled report, in memory. <see cref="Problems"/> lists every placeholder that couldn't
/// be filled and every field that had nowhere to go; a report with any is never published.
/// <see cref="DataTable"/> is the data table's index, as <see cref="ReportTable.Index"/> counts.</summary>
public sealed record DocumentWrite(byte[] Bytes, int DataTable, IReadOnlyList<string> Problems);

/// <summary>
/// The checks on a written Word report or deck, after ValidationRunner's checks on the values (Word
/// design §3, PowerPoint design §3): every placeholder filled, the saved file's table reading back
/// as exactly the text that was written, and no package error the template didn't already have. The
/// format supplies how to read its table back and how to open its package; the read-back opens the
/// saved bytes directly, not through a gate, so a value that happens to contain "{{" is text to
/// check, not a reason to refuse.
/// </summary>
public static class FilledReportChecks
{
    public const string PlaceholdersFilled = "placeholders_filled";
    public const string ValidPackage = "valid_package";

    private const int MaxValidationErrors = 1000;

    /// <param name="readTable">The saved file's data table as cell texts (the heading row through
    /// <see cref="ReportTables.Heading"/>), or null when it has none.</param>
    /// <param name="open">Opens a package of this format, read-only.</param>
    public static List<ValidationItem> Check(byte[] template, DocumentWrite written, WriteFilledStep step, ExecResult result,
        IReadOnlyList<ScalarValue> scalars, bool roundtrip, Func<byte[], int, List<List<string>>?> readTable, Func<Stream, OpenXmlPackage> open)
    {
        var items = new List<ValidationItem> { Placeholders(written, scalars) };
        try
        {
            if (roundtrip)
                items.Add(Table(readTable(written.Bytes, written.DataTable), step, result));
            items.Add(Package(open, template, written.Bytes));
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or System.Xml.XmlException or InvalidOperationException)
        {
            items.Add(Fail(ValidPackage, $"The saved report couldn't be opened again ({ex.Message})."));
        }
        return items;
    }

    public static ValidationItem Placeholders(DocumentWrite written, IReadOnlyList<ScalarValue> scalars)
    {
        var empty = scalars.FirstOrDefault(s => s.Value.IsEmpty);
        if (written.Problems.Count > 0)
            return Fail(PlaceholdersFilled, written.Problems[0]);
        if (empty is not null)
            return Fail(PlaceholdersFilled, $"Field {empty.Id} has no value in this file (its column has no values), so the report would have a gap.");
        return Pass(PlaceholdersFilled, scalars.Count == 0 ? "The report's table is filled in." : $"The table and all {scalars.Count} field(s) are filled in.");
    }

    public static ValidationItem Table(List<List<string>>? rows, WriteFilledStep step, ExecResult result)
    {
        if (rows is null)
            return Fail(ValidationRunner.Roundtrip, "The saved report has no data table.");

        var expected = new List<List<string>> { step.Columns.Select(c => c.As).ToList() };
        expected.AddRange(result.Output.Rows.Select(r => Texts(r, step)));
        if (result.GrandTotal is { } total)
            expected.Add(Texts(total, step));

        if (rows.Count != expected.Count)
            return Fail(ValidationRunner.Roundtrip, $"The saved report's table has {rows.Count - 1} row(s) under its headings, but {expected.Count - 1} were written.");
        for (var r = 0; r < expected.Count; r++)
        {
            if (rows[r].Count != expected[r].Count)
                return Fail(ValidationRunner.Roundtrip, $"Row {r} of the saved report has {rows[r].Count} cell(s), but {expected[r].Count} were written.");
            for (var c = 0; c < expected[r].Count; c++)
                if (rows[r][c] != expected[r][c])
                    return Fail(ValidationRunner.Roundtrip, r == 0
                        ? $"The saved report's heading \"{Clip(rows[r][c])}\" should read \"{Clip(expected[r][c])}\"."
                        : $"Row {r}, column \"{step.Columns[c].As}\" was written as \"{Clip(expected[r][c])}\" but reads back as \"{Clip(rows[r][c])}\".");
        }
        return Pass(ValidationRunner.Roundtrip, "The saved report reads back exactly as written.");
    }

    /// <summary>Errors the Open XML validator finds in the report that it doesn't find in the
    /// template: a user's own file may carry harmless oddities Office itself accepts, and those
    /// must not block every run.</summary>
    public static ValidationItem Package(Func<Stream, OpenXmlPackage> open, byte[] template, byte[] report)
    {
        var known = Errors(open, template).ToHashSet(StringComparer.Ordinal);
        var added = Errors(open, report).Where(e => !known.Contains(e)).ToList();
        return added.Count == 0
            ? Pass(ValidPackage, "The saved report is a valid Office file.")
            : Fail(ValidPackage, $"The saved report isn't a valid Office file: {Clip(added[0])}");
    }

    private static List<string> Errors(Func<Stream, OpenXmlPackage> open, byte[] bytes)
    {
        using var package = open(new MemoryStream(bytes, writable: false));
        var validator = new OpenXmlValidator(FileFormatVersions.Microsoft365);
        // Paths are left out: copies of the row template repeat its errors at new positions.
        return [.. validator.Validate(package).Take(MaxValidationErrors).Select(e => $"{e.Part?.Uri}: {e.Description}")];
    }

    private static List<string> Texts(Data.CellValue[] row, WriteFilledStep step) =>
        [.. row.Select((v, c) => ScalarValues.Format(v, step.Columns[c].Number, step.Columns[c].Date).ReplaceLineEndings("\n").Trim())];

    internal static string Clip(string text) => text.Length <= 80 ? text : text[..80] + "…";

    internal static ValidationItem Pass(string id, string message) => new(id, ValidationLevel.Pass, message);

    internal static ValidationItem Warn(string id, string message) => new(id, ValidationLevel.Warn, message);

    internal static ValidationItem Fail(string id, string message) => new(id, ValidationLevel.Fail, message);
}
