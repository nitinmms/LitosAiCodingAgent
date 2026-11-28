using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Litos.Office.Exec;
using Litos.Office.Plan;
using Litos.Office.Reports;
using WTable = DocumentFormat.OpenXml.Wordprocessing.Table;

namespace Litos.Office.Word;

/// <summary>
/// The Word-only checks on a written report (Word design §3): <see cref="FilledReportChecks"/>, with
/// how a Word file's data table reads back and how its package opens.
/// </summary>
public static class WordReportCheck
{
    public const string PlaceholdersFilled = FilledReportChecks.PlaceholdersFilled;
    public const string ValidPackage = FilledReportChecks.ValidPackage;

    public static IReadOnlyList<ValidationItem> Check(byte[] template, DocumentWrite written, WriteDocumentStep step, ExecResult result,
        IReadOnlyList<ScalarValue> scalars, bool roundtrip) =>
        FilledReportChecks.Check(template, written, step, result, scalars, roundtrip, ReadTable, s => WordprocessingDocument.Open(s, false));

    private static List<List<string>>? ReadTable(byte[] bytes, int index)
    {
        using var doc = WordprocessingDocument.Open(new MemoryStream(bytes, writable: false), false);
        var table = doc.MainDocumentPart?.Document?.Body?.Descendants<WTable>().Where(t => !t.Ancestors<WTable>().Any()).ElementAtOrDefault(index);
        return table?.Elements<TableRow>()
            .Select((r, i) => r.Elements<TableCell>().Select(c => i == 0 ? WordReader.HeadingOf(c) : WordText.TextOf(c)).ToList())
            .ToList();
    }
}
