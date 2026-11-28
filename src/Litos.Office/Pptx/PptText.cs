using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;

namespace Litos.Office.Pptx;

/// <summary>One element's contribution to its paragraph's text, at <see cref="Offset"/>: a run's
/// <c>a:t</c> (its text), or an <c>a:br</c> (a line break, "\n"). Only runs can hold a value.</summary>
public sealed record PptPiece(OpenXmlElement Element, A.Text? Text, int Offset, string Value)
{
    public bool IsText => Text is not null;

    public int End => Offset + Value.Length;
}

/// <summary>
/// What text a DrawingML paragraph shows (PowerPoint design §3), mirroring
/// <see cref="Word.WordText"/> method for method: one definition, shared by the reader, the template
/// extractor and the writer, so all three agree on where a value sits. In DrawingML a break sits
/// between runs, not inside one, and a field is an <c>a:fld</c> whose text (a slide number, a date)
/// PowerPoint fills in itself, so it is left out.
/// </summary>
public static class PptText
{
    public static IReadOnlyList<PptPiece> PiecesOf(A.Paragraph paragraph)
    {
        var pieces = new List<PptPiece>();
        var offset = 0;
        foreach (var child in paragraph.ChildElements)
        {
            PptPiece? piece = child switch
            {
                A.Run { Text: { } t } when t.Text.Length > 0 => new PptPiece(child, t, offset, t.Text),
                A.Break => new PptPiece(child, null, offset, "\n"),
                _ => null,
            };
            if (piece is null)
                continue;
            pieces.Add(piece);
            offset += piece.Value.Length;
        }
        return pieces;
    }

    public static string TextOf(A.Paragraph paragraph) => string.Concat(PiecesOf(paragraph).Select(p => p.Value));

    /// <summary>A table cell's text: its paragraphs, one per line, trimmed.</summary>
    public static string TextOf(A.TableCell cell) =>
        string.Join("\n", cell.TextBody?.Elements<A.Paragraph>().Select(TextOf) ?? []).Trim();

    /// <summary>A slide's paragraphs in document order: the address a span is found by again.</summary>
    public static IReadOnlyList<A.Paragraph> ParagraphsOf(OpenXmlElement slide) => slide.Descendants<A.Paragraph>().ToList();

    /// <summary>The slides in the order the deck shows them (<c>p:sldIdLst</c>), not by part name.</summary>
    public static IReadOnlyList<SlidePart> SlidesOf(PresentationPart presentation) =>
        [.. presentation.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>()
                .Select(id => id.RelationshipId?.Value is { } rid ? presentation.GetPartById(rid) as SlidePart : null)
                .OfType<SlidePart>() ?? []];

    /// <summary>Replaces characters [start, start + length) of the paragraph's text with
    /// <paramref name="replacement"/>, which takes the formatting of the run the span starts in. The
    /// span may cross runs but not a break; everything outside it is left as it was.</summary>
    public static void ReplaceSpan(A.Paragraph paragraph, int start, int length, string replacement)
    {
        var end = start + length;
        var pieces = PiecesOf(paragraph).Where(p => p.End > start && p.Offset < end).ToList();
        if (length <= 0 || pieces.Count == 0 || pieces[0].Offset > start || pieces[^1].End < end || pieces.Any(p => !p.IsText))
            throw new ArgumentException($"Characters {start}–{end} of the paragraph aren't all text.");

        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            var before = i == 0 ? piece.Value[..(start - piece.Offset)] : "";
            var after = piece.End > end ? piece.Value[(end - piece.Offset)..] : "";
            SetText(piece.Text!, before + (i == 0 ? replacement : "") + after);
        }
    }

    /// <summary>Makes a cell read <paramref name="text"/>: the first run of its first paragraph
    /// takes it, keeping that run's formatting; every other run, break, field and paragraph goes.</summary>
    public static void SetCellText(A.TableCell cell, string text)
    {
        var body = cell.TextBody;
        if (body is null)
        {
            body = new A.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph());
            cell.PrependChild(body);
        }
        var paragraphs = body.Elements<A.Paragraph>().ToList();
        if (paragraphs.Count == 0)
        {
            paragraphs.Add(new A.Paragraph());
            body.Append(paragraphs[0]);
        }
        foreach (var extra in paragraphs.Skip(1))
            extra.Remove();

        var first = paragraphs[0];
        var run = first.Elements<A.Run>().FirstOrDefault(r => r.Text is not null);
        if (run is null)
        {
            // An empty cell: a new run, formatted like the paragraph's end mark.
            run = new A.Run(RunPropertiesLike(first.GetFirstChild<A.EndParagraphRunProperties>()), new A.Text());
            if (first.GetFirstChild<A.EndParagraphRunProperties>() is { } mark)
                mark.InsertBeforeSelf(run);
            else
                first.Append(run);
        }
        foreach (var other in first.ChildElements.Where(e => e is A.Run or A.Break or A.Field && !ReferenceEquals(e, run)).ToList())
            other.Remove();
        SetText(run.Text!, text);
    }

    /// <summary>Sets a run's text. A line break in it becomes an <c>a:br</c> and a new run with the
    /// same formatting, as PowerPoint writes it. The SDK escapes the text, so a value is never markup.</summary>
    public static void SetText(A.Text element, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        element.Text = lines[0];
        var run = element.Parent as A.Run;
        OpenXmlElement last = run ?? (OpenXmlElement)element;
        foreach (var line in lines.Skip(1))
        {
            var properties = run?.RunProperties?.CloneNode(true) as A.RunProperties;
            var br = new A.Break();
            if (properties is not null)
                br.Append(properties.CloneNode(true));
            var next = new A.Run();
            if (properties is not null)
                next.Append(properties);
            next.Append(new A.Text(line));
            last.InsertAfterSelf(br);
            br.InsertAfterSelf(next);
            last = next;
        }
        if (text.Length == 0 && run is not null)
            run.Remove();
    }

    private static A.RunProperties RunPropertiesLike(A.EndParagraphRunProperties? mark)
    {
        var properties = new A.RunProperties();
        if (mark is null)
            return properties;
        properties.SetAttributes(mark.GetAttributes());
        foreach (var child in mark.ChildElements)
            properties.Append(child.CloneNode(true));
        return properties;
    }
}
