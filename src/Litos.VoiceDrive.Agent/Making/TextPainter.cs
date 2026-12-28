using System.Text;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>The fonts shipped in the app (Noto Sans and Noto Sans Devanagari, SIL Open Font Licence), loaded once.</summary>
public static class PhoneFonts
{
    static readonly Lazy<SKTypeface> _regular = new(() => Load("NotoSans-Regular.ttf"));
    static readonly Lazy<SKTypeface> _bold = new(() => Load("NotoSans-Bold.ttf"));
    static readonly Lazy<SKTypeface> _hindi = new(() => Load("NotoSansDevanagari-Regular.ttf"));
    static readonly Lazy<SKTypeface> _hindiBold = new(() => Load("NotoSansDevanagari-Bold.ttf"));

    public static SKTypeface Latin(bool bold) => bold ? _bold.Value : _regular.Value;
    public static SKTypeface Devanagari(bool bold) => bold ? _hindiBold.Value : _hindi.Value;

    /// <summary>The font file's bytes, for embedding elsewhere.</summary>
    public static Stream Open(string file) => typeof(PhoneFonts).Assembly.GetManifestResourceStream("Fonts." + file)
        ?? throw new InvalidOperationException($"The font {file} isn't in the app.");

    static SKTypeface Load(string file)
    {
        using var stream = Open(file);
        return SKTypeface.FromStream(stream) ?? throw new InvalidOperationException($"The font {file} couldn't be read.");
    }

    /// <summary>Devanagari (Hindi, Marathi…) and its extensions.</summary>
    public static bool IsDevanagari(char c) => c is >= '\u0900' and <= '\u097F' or >= '\uA8E0' and <= '\uA8FF' or >= '\u1CD0' and <= '\u1CFF';
}

/// <summary>
/// Measures, wraps and draws text with HarfBuzz shaping, so Hindi joins correctly: each run of Devanagari is drawn in
/// the Devanagari font and the rest in Noto Sans. One per document (shapers aren't shared across threads).
/// </summary>
public sealed class TextPainter : IDisposable
{
    readonly Dictionary<SKTypeface, SKShaper> _shapers = [];

    SKShaper Shaper(SKTypeface face)
    {
        if (!_shapers.TryGetValue(face, out var shaper)) _shapers[face] = shaper = new SKShaper(face);
        return shaper;
    }

    /// <summary>The text split where it changes between Devanagari and other scripts; spaces and marks stay with their run.</summary>
    public static IEnumerable<(string Text, bool Devanagari)> Runs(string text)
    {
        if (text.Length == 0) yield break;
        var run = new StringBuilder();
        bool? hindi = null;
        foreach (var c in text)
        {
            if (char.IsSurrogate(c) || c is '\uFE0F' or '\u200D') continue; // emoji: the fonts have none, so they'd be empty boxes
            var neutral = char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsDigit(c);
            var isHindi = PhoneFonts.IsDevanagari(c);
            if (!neutral && hindi is { } current && current != isHindi)
            {
                yield return (run.ToString(), current);
                run.Clear();
            }
            if (!neutral || hindi is null) hindi = neutral ? hindi : isHindi;
            run.Append(c);
        }
        yield return (run.ToString(), hindi ?? false);
    }

    static SKFont Font(SKTypeface face, float size) => new(face, size) { Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };

    public float Measure(string text, float size, bool bold = false)
    {
        var width = 0f;
        foreach (var (run, hindi) in Runs(text))
        {
            var face = hindi ? PhoneFonts.Devanagari(bold) : PhoneFonts.Latin(bold);
            using var font = Font(face, size);
            width += Shaper(face).Shape(run, font).Width;
        }
        return width;
    }

    /// <summary>Draws one line of text with its left end at x and its baseline at y.</summary>
    public void Draw(SKCanvas canvas, string text, float x, float y, float size, bool bold, SKColor color)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        foreach (var (run, hindi) in Runs(text))
        {
            var face = hindi ? PhoneFonts.Devanagari(bold) : PhoneFonts.Latin(bold);
            using var font = Font(face, size);
            var shaper = Shaper(face);
            canvas.DrawShapedText(shaper, run, x, y, font, paint);
            x += shaper.Shape(run, font).Width;
        }
    }

    /// <summary>Draws a line centred on x.</summary>
    public void DrawCentred(SKCanvas canvas, string text, float x, float y, float size, bool bold, SKColor color) =>
        Draw(canvas, text, x - Measure(text, size, bold) / 2, y, size, bold, color);

    /// <summary>The text broken into lines no wider than <paramref name="width"/>, at spaces, and inside a word only when it must.</summary>
    public List<string> Wrap(string text, float size, bool bold, float width)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = "";
            foreach (var word in paragraph.Split(' '))
            {
                var tried = line.Length == 0 ? word : line + " " + word;
                if (Measure(tried, size, bold) <= width) { line = tried; continue; }
                if (line.Length > 0) lines.Add(line);
                line = word;
                while (line.Length > 1 && Measure(line, size, bold) > width)
                {
                    var fit = line.Length - 1;
                    while (fit > 1 && Measure(line[..fit], size, bold) > width) fit--;
                    lines.Add(line[..fit]);
                    line = line[fit..];
                }
            }
            lines.Add(line);
        }
        return lines;
    }

    /// <summary>The text cut to fit <paramref name="width"/>, ending "…" when cut.</summary>
    public string Fit(string text, float size, bool bold, float width)
    {
        if (Measure(text, size, bold) <= width) return text;
        var n = text.Length;
        while (n > 1 && Measure(text[..n] + "…", size, bold) > width) n--;
        return text[..n] + "…";
    }

    public void Dispose()
    {
        foreach (var shaper in _shapers.Values) shaper.Dispose();
        _shapers.Clear();
    }
}
