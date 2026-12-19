using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Litos.Tools.Attachments;

/// <summary>
/// A PDF's text, page by page. MarkItDown runs the words of many PDFs together (LaTeX ones place words without
/// writing a space between them), which leaves text that can't be searched; this works the spaces out from the gaps.
/// </summary>
internal static class PdfText
{
    /// <summary>The text with a "[Page n]" line before each page that has any; empty for scanned pages.</summary>
    public static string Read(byte[] pdf, CancellationToken ct)
    {
        using var document = PdfDocument.Open(pdf);
        var text = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var content = ContentOrderTextExtractor.GetText(page).Replace("\r\n", "\n").Trim();
            if (content.Length > 0) text.Append($"[Page {page.Number}]\n").Append(content).Append("\n\n");
        }
        return text.ToString().TrimEnd();
    }
}
