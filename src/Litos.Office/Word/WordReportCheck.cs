using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Exec;
using Litos.Office.Plan;
using WTable = DocumentFormat.OpenXml.Wordprocessing.Table;

namespace Litos.Office.Word;

/// <summary>
/// The Word-only checks on a written report, after ValidationRunner's checks on the values (Word
/// design §3): every placeholder filled, the saved file's table reading back as exactly the text
/// that was written, and no package error the template didn't already have. The read-back opens the
/// saved bytes with the SDK directly, not through the gate, so a value that happens to contain
/// "{{" is text to check, not a reason to refuse.
/// </summary>
public static class WordReportCheck
{
    public const string PlaceholdersFilled = "placeholders_filled";
    public const string ValidPackage = "valid_package";

    private const int MaxValidationErrors = 1000;

    public static IReadOnlyList<ValidationItem> Check(byte[] template, DocumentWrite written, WriteDocumentStep step, ExecResult result,
        IReadOnlyList<ScalarValue> scalars, bool roundtrip)
    {
        var items = new List<ValidationItem>();
        var empty = scalars.FirstOrDefault(s => s.Value.IsEmpty);
        if (written.Problems.Count > 0)
            items.Add(Fail(PlaceholdersFilled, written.Problems[0]));
        else if (empty is not null)
            items.Add(Fail(PlaceholdersFilled, $"Field {empty.Id} has no value in this file (its column has no values), so the report would have a gap."));
        else
            items.Add(Pass(PlaceholdersFilled, scalars.Count == 0 ? "The report's table is filled in." : $"The table and all {scalars.Count} field(s) are filled in."));

        try
        {
            if (roundtrip)
                items.Add(CheckTable(written, step, result));
            items.Add(CheckPackage(template, written.Bytes));
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or System.Xml.XmlException or InvalidOperationException)
        {
            items.Add(Fail(ValidPackage, $"The saved report couldn't be opened again ({ex.Message})."));
        }
        return items;
    }

    private static ValidationItem CheckTable(DocumentWrite written, WriteDocumentStep step, ExecResult result)
    {
        using var doc = WordprocessingDocument.Open(new MemoryStream(written.Bytes, writable: false), false);
        var table = doc.MainDocumentPart?.Document?.Body?.Descendants<WTable>().Where(t => !t.Ancestors<WTable>().Any()).ElementAtOrDefault(written.DataTable);
        if (table is null)
            return Fail(ValidationRunner.Roundtrip, "The saved report has no data table.");

        var rows = table.Elements<TableRow>().Select((r, i) => r.Elements<TableCell>().Select(c => i == 0 ? WordReader.HeadingOf(c) : WordText.TextOf(c)).ToList()).ToList();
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

    private static List<string> Texts(Data.CellValue[] row, WriteDocumentStep step) =>
        [.. row.Select((v, c) => ScalarValues.Format(v, step.Columns[c].Number, step.Columns[c].Date).ReplaceLineEndings("\n").Trim())];

    /// <summary>Errors the Open XML validator finds in the report that it doesn't find in the
    /// template: a user's own document may carry harmless oddities Word itself accepts, and those
    /// must not block every run.</summary>
    private static ValidationItem CheckPackage(byte[] template, byte[] report)
    {
        var known = Errors(template).ToHashSet(StringComparer.Ordinal);
        var added = Errors(report).Where(e => !known.Contains(e)).ToList();
        return added.Count == 0
            ? Pass(ValidPackage, "The saved report is a valid Word document.")
            : Fail(ValidPackage, $"The saved report isn't a valid Word document: {Clip(added[0])}");
    }

    private static IEnumerable<string> Errors(byte[] bytes)
    {
        using var doc = WordprocessingDocument.Open(new MemoryStream(bytes, writable: false), false);
        var validator = new OpenXmlValidator(FileFormatVersions.Microsoft365);
        // Paths are left out: copies of the row template repeat its errors at new positions.
        return validator.Validate(doc).Take(MaxValidationErrors).Select(e => $"{e.Part?.Uri}: {e.Description}").ToList();
    }

    private static string Clip(string text) => text.Length <= 80 ? text : text[..80] + "…";

    private static ValidationItem Pass(string id, string message) => new(id, ValidationLevel.Pass, message);

    private static ValidationItem Fail(string id, string message) => new(id, ValidationLevel.Fail, message);
}
