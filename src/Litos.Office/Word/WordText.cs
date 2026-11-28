using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Litos.Office.Word;

/// <summary>One element's contribution to its paragraph's text, at <see cref="Offset"/>: a
/// <c>w:t</c> (its text), or a tab, break or no-break hyphen (one character: \t, \n, U+2011). Only
/// <c>w:t</c> pieces can hold a value, and a value never contains those three characters.</summary>
public sealed record TextPiece(Run Run, OpenXmlElement Element, int Offset, string Text)
{
    public bool IsText => Element is Text;

    public int End => Offset + Text.Length;
}

/// <summary>
/// What text a paragraph shows, piece by piece (Word design §3). One definition, shared by the
/// reader that finds values, the extractor that replaces them with placeholders and the writer that
/// fills them, so all three agree on where a value sits. Field instructions and field results are
/// left out: a PAGE number or a REF's cached text must never be mistaken for data. Runs of a
/// paragraph nested inside this one (a text box) belong to that paragraph, not this one.
/// </summary>
public static class WordText
{
    public static IReadOnlyList<TextPiece> PiecesOf(Paragraph paragraph)
    {
        var pieces = new List<TextPiece>();
        var fieldDepth = 0;
        var offset = 0;
        foreach (var run in paragraph.Descendants<Run>())
        {
            if (!ReferenceEquals(run.Ancestors<Paragraph>().FirstOrDefault(), paragraph))
                continue;
            var inSimpleField = run.Ancestors<SimpleField>().Any();
            foreach (var child in run.ChildElements)
            {
                if (child is FieldChar { FieldCharType: { } kind })
                {
                    if (kind.Value == FieldCharValues.Begin)
                        fieldDepth++;
                    else if (kind.Value == FieldCharValues.End)
                        fieldDepth = Math.Max(0, fieldDepth - 1);
                    continue;
                }
                if (fieldDepth > 0 || inSimpleField)
                    continue;
                var text = child switch
                {
                    Text t => t.Text,
                    TabChar or PositionalTab => "\t",
                    Break or CarriageReturn => "\n",
                    NoBreakHyphen => "\u2011",
                    _ => null,
                };
                if (string.IsNullOrEmpty(text))
                    continue;
                pieces.Add(new TextPiece(run, child, offset, text));
                offset += text.Length;
            }
        }
        return pieces;
    }

    public static string TextOf(Paragraph paragraph) => string.Concat(PiecesOf(paragraph).Select(p => p.Text));

    /// <summary>A table cell's text: its own paragraphs, one per line, trimmed.</summary>
    public static string TextOf(TableCell cell) =>
        string.Join("\n", cell.Elements<Paragraph>().Select(TextOf)).Trim();

    /// <summary>The paragraphs of a part in document order: the address a span is found by again.</summary>
    public static IReadOnlyList<Paragraph> ParagraphsOf(OpenXmlElement root) => root.Descendants<Paragraph>().ToList();

    /// <summary>The parts whose text is read, each with the root its paragraphs are counted from:
    /// the body, then headers, footers, footnotes and endnotes.</summary>
    public static IEnumerable<(string Part, OpenXmlElement Root)> RootsOf(MainDocumentPart main)
    {
        if (main.Document?.Body is { } body)
            yield return (WordReader.BodyPart, body);
        foreach (var header in main.HeaderParts)
            if (header.Header is { } root)
                yield return (header.Uri.OriginalString, root);
        foreach (var footer in main.FooterParts)
            if (footer.Footer is { } root)
                yield return (footer.Uri.OriginalString, root);
        if (main.FootnotesPart is { Footnotes: { } footnotes } footnotesPart)
            yield return (footnotesPart.Uri.OriginalString, footnotes);
        if (main.EndnotesPart is { Endnotes: { } endnotes } endnotesPart)
            yield return (endnotesPart.Uri.OriginalString, endnotes);
    }

    /// <summary>Replaces characters [start, start + length) of the paragraph's text with
    /// <paramref name="replacement"/>, which takes the formatting of the run the span starts in. The
    /// span may cross runs but must lie within <c>w:t</c> text (a value never contains a tab or a
    /// break); everything outside it, proofing marks and bookmarks included, is left as it was.</summary>
    public static void ReplaceSpan(Paragraph paragraph, int start, int length, string replacement)
    {
        var end = start + length;
        var pieces = PiecesOf(paragraph).Where(p => p.End > start && p.Offset < end).ToList();
        if (length <= 0 || pieces.Count == 0 || pieces[0].Offset > start || pieces[^1].End < end || pieces.Any(p => !p.IsText))
            throw new ArgumentException($"Characters {start}–{end} of the paragraph aren't all text.");

        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            var before = i == 0 ? piece.Text[..(start - piece.Offset)] : "";
            var after = piece.End > end ? piece.Text[(end - piece.Offset)..] : "";
            SetText((Text)piece.Element, before + (i == 0 ? replacement : "") + after);
        }
    }

    /// <summary>Makes a cell read <paramref name="text"/>: the first text piece of its first
    /// paragraph takes it, keeping that run's formatting; every other piece and paragraph goes.</summary>
    public static void SetCellText(TableCell cell, string text)
    {
        var paragraphs = cell.Elements<Paragraph>().ToList();
        if (paragraphs.Count == 0)
        {
            paragraphs.Add(new Paragraph());
            cell.Append(paragraphs[0]);
        }
        foreach (var extra in paragraphs.Skip(1))
            extra.Remove();

        var first = paragraphs[0];
        var pieces = PiecesOf(first);
        Text target;
        if (pieces.FirstOrDefault(p => p.IsText) is { } piece)
            target = (Text)piece.Element;
        else
        {
            // An empty cell: a new run, formatted like the paragraph mark.
            var run = new Run();
            if (first.ParagraphProperties?.ParagraphMarkRunProperties is { } mark)
                run.Append(new RunProperties(mark.ChildElements.Select(e => e.CloneNode(true))));
            target = new Text();
            run.Append(target);
            first.Append(run);
        }
        foreach (var other in pieces.Where(p => !ReferenceEquals(p.Element, target)))
            RemovePiece(other);
        SetText(target, text);
    }

    /// <summary>Sets a <c>w:t</c>'s text, turning line breaks and tabs in it into Word's own
    /// elements. The SDK escapes the text, so a value can never become markup.</summary>
    public static void SetText(Text element, string text)
    {
        var parts = SplitKeepingSeparators(text);
        element.Text = parts[0];
        element.Space = SpaceProcessingModeValues.Preserve;
        OpenXmlElement last = element;
        foreach (var part in parts.Skip(1))
        {
            OpenXmlElement next = part switch
            {
                "\n" => new Break(),
                "\t" => new TabChar(),
                _ => new Text(part) { Space = SpaceProcessingModeValues.Preserve },
            };
            last.InsertAfterSelf(next);
            last = next;
        }
        if (text.Length == 0)
            RemoveIfEmptyRun(element);
    }

    private static List<string> SplitKeepingSeparators(string text)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            if (c is '\n' or '\t')
            {
                parts.Add(current.ToString());
                current.Clear();
                parts.Add(c.ToString());
            }
            else
                current.Append(c);
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static void RemovePiece(TextPiece piece)
    {
        var run = piece.Run;
        piece.Element.Remove();
        if (!run.ChildElements.Any(e => e is not RunProperties))
            run.Remove();
    }

    private static void RemoveIfEmptyRun(Text element)
    {
        if (element.Parent is not Run run)
            return;
        element.Remove();
        if (!run.ChildElements.Any(e => e is not RunProperties))
            run.Remove();
    }
}
