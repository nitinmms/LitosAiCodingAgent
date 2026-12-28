using System.Globalization;
using SkiaSharp;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>
/// Writes a PDF with SkiaSharp's own PDF backend (BSD licence): A4 pages, the Noto fonts embedded, Hindi shaped with
/// HarfBuzz, tables that carry on over pages with their header, and charts drawn as vectors.
/// </summary>
public sealed class PdfMaker : IDisposable
{
    const float PageWidth = 595, PageHeight = 842, Margin = 50, Bottom = PageHeight - Margin - 16;
    const float Body = 11, Line = 1.45f;
    static readonly SKColor Ink = new(0x1F, 0x23, 0x2B), Faint = new(0x6B, 0x72, 0x80), Rule = new(0xD5, 0xD9, 0xE0), HeaderFill = new(0xEE, 0xF1, 0xF5);

    readonly TextPainter _text = new();
    readonly SKDocument _document;
    SKCanvas? _page;
    float _y;
    int _pages;

    PdfMaker(Stream output, string? title)
    {
        _document = SKDocument.CreatePdf(output, new SKDocumentPdfMetadata { Title = title ?? "", Creator = "Litos", Producer = "Litos", RasterDpi = 150 })
            ?? throw new MakeProblem("The PDF couldn't be started.");
    }

    public static int Write(DocumentSpec spec, Stream output)
    {
        using var maker = new PdfMaker(output, spec.Title);
        maker.Run(spec);
        return maker._pages;
    }

    static float Width => PageWidth - 2 * Margin;

    void Run(DocumentSpec spec)
    {
        NewPage();
        if (spec.Title is { } title) Lines(title, 22, true, Ink, after: 10);
        foreach (var block in spec.Blocks)
            switch (block.Kind)
            {
                case BlockKind.Heading:
                    var size = block.Level switch { 1 => 17f, 2 => 14f, _ => 12f };
                    Room(size * Line * 2 + Body * Line); // don't leave a heading alone at the foot of a page
                    _y += 6;
                    Lines(block.Text, size, true, Ink, after: 4);
                    break;
                case BlockKind.Paragraph:
                case BlockKind.Notes:
                    Lines(block.Text, Body, false, block.Kind == BlockKind.Notes ? Faint : Ink, after: 6);
                    break;
                case BlockKind.Bullets:
                    for (var i = 0; i < block.Items.Count; i++)
                    {
                        var mark = block.Numbered ? (i + 1).ToString(CultureInfo.InvariantCulture) + "." : "•";
                        Lines(block.Items[i], Body, false, Ink, after: 2, indent: 18, mark: mark);
                    }
                    _y += 4;
                    break;
                case BlockKind.Table:
                    Table(block);
                    break;
                case BlockKind.Chart:
                    Room(270);
                    ChartDrawer.Draw(_page!, new SKRect(Margin, _y, Margin + Width, _y + 260), block.Chart!, _text, scale: Width / 600f);
                    _y += 270;
                    break;
                case BlockKind.Image:
                    Image(block.ImagePath!);
                    break;
                case BlockKind.PageBreak:
                    NewPage();
                    break;
            }
        EndPage();
        _document.Close();
    }

    void NewPage()
    {
        EndPage();
        _page = _document.BeginPage(PageWidth, PageHeight);
        _pages++;
        _y = Margin;
    }

    void EndPage()
    {
        if (_page is null) return;
        _text.DrawCentred(_page, _pages.ToString(CultureInfo.InvariantCulture), PageWidth / 2, PageHeight - Margin / 2, 9, false, Faint);
        _document.EndPage();
        _page = null;
    }

    void Room(float height)
    {
        if (_y + height > Bottom && _y > Margin + 1) NewPage();
    }

    void Lines(string text, float size, bool bold, SKColor color, float after, float indent = 0, string? mark = null)
    {
        var height = size * Line;
        var first = true;
        foreach (var line in _text.Wrap(text, size, bold, Width - indent))
        {
            Room(height);
            if (first && mark is not null) _text.Draw(_page!, mark, Margin + indent - 14, _y + size, size, bold, color);
            _text.Draw(_page!, line, Margin + indent, _y + size, size, bold, color);
            _y += height;
            first = false;
        }
        _y += after;
    }

    void Table(DocBlock table)
    {
        var columns = Math.Max(table.Columns.Count, table.Rows.Select(r => r.Count).DefaultIfEmpty(0).Max());
        if (columns == 0) return;
        const float size = 9.5f, pad = 4;
        var header = Enumerable.Range(0, columns).Select(i => i < table.Columns.Count ? table.Columns[i] : "").ToList();
        // Widths by the longest text in each column, each at least a fair share's third.
        var want = Enumerable.Range(0, columns).Select(c =>
            Math.Min(220f, Math.Max(_text.Measure(header[c], size, true),
                table.Rows.Take(200).Select(r => c < r.Count ? _text.Measure(r[c].Text, size) : 0).DefaultIfEmpty(0).Max())) + 2 * pad).ToList();
        var floor = Width / columns / 3;
        want = [.. want.Select(w => Math.Max(w, floor))];
        var total = want.Sum();
        var widths = want.Select(w => w / total * Width).ToList();

        void Row(IReadOnlyList<string> cells, bool bold, bool numbers, IReadOnlyList<bool> numeric)
        {
            var wrapped = cells.Select((c, i) => _text.Wrap(c, size, bold, widths[i] - 2 * pad)).ToList();
            var height = wrapped.Max(w => w.Count) * size * Line + 2 * pad;
            if (_y + height > Bottom) { NewPage(); if (!bold && table.Columns.Count > 0) Row(header, true, false, numeric); }
            var x = Margin;
            using var line = new SKPaint { Color = Rule, StrokeWidth = 0.6f, Style = SKPaintStyle.Stroke };
            if (bold) { using var fill = new SKPaint { Color = HeaderFill }; _page!.DrawRect(Margin, _y, Width, height, fill); }
            for (var i = 0; i < cells.Count; i++)
            {
                var ly = _y + pad + size;
                foreach (var l in wrapped[i])
                {
                    var right = numbers && numeric[i];
                    var lx = right ? x + widths[i] - pad - _text.Measure(l, size, bold) : x + pad;
                    _text.Draw(_page!, l, lx, ly, size, bold, Ink);
                    ly += size * Line;
                }
                _page!.DrawRect(x, _y, widths[i], height, line);
                x += widths[i];
            }
            _y += height;
        }

        var isNumber = Enumerable.Range(0, columns).Select(c => table.Rows.Count > 0 && table.Rows.All(r => c >= r.Count || r[c].Number is not null || r[c].Text.Length == 0)).ToList();
        Room(size * Line * 3 + 4 * pad);
        if (table.Columns.Count > 0) Row(header, true, false, isNumber);
        foreach (var row in table.Rows)
            Row([.. Enumerable.Range(0, columns).Select(i => i < row.Count ? row[i].Text : "")], false, true, isNumber);
        _y += 10;
    }

    void Image(string path)
    {
        using var image = SKImage.FromEncodedData(ImageBytes.Load(path).Data) ?? throw new MakeProblem($"\"{Path.GetFileName(path)}\" isn't an image Litos can read.");
        var scale = Math.Min(1f, Math.Min(Width / image.Width, 420f / image.Height));
        var (w, h) = (image.Width * scale, image.Height * scale);
        Room(h + 8);
        using var paint = new SKPaint { IsAntialias = true };
        _page!.DrawImage(image, SKRect.Create(Margin + (Width - w) / 2, _y, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        _y += h + 8;
    }

    public void Dispose()
    {
        _text.Dispose();
        _document.Dispose();
    }
}
