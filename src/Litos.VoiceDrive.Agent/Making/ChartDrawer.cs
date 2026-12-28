using System.Globalization;
using SkiaSharp;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>Draws a bar, line or pie chart with SkiaSharp: as vectors on a PDF page, or as a PNG for the other formats.</summary>
public static class ChartDrawer
{
    public static readonly SKColor[] Palette =
    [
        new(0x2E, 0x6F, 0xD8), new(0xE8, 0x7A, 0x24), new(0x2A, 0xA1, 0x6B), new(0xC9, 0x3C, 0x4B),
        new(0x7B, 0x5C, 0xD6), new(0x1F, 0xA6, 0xB8), new(0xB5, 0x8B, 0x1E), new(0x6B, 0x72, 0x80),
    ];

    static readonly SKColor Ink = new(0x22, 0x26, 0x2E), Faint = new(0x6B, 0x72, 0x80), Grid = new(0xE3, 0xE6, 0xEB);

    /// <summary>The chart as a PNG, for Word, PowerPoint, Excel and make_image.</summary>
    public static byte[] Png(ChartSpec chart, int width = 1200, int height = 750)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height)) ?? throw new MakeProblem("The chart couldn't be drawn.");
        using var text = new TextPainter();
        surface.Canvas.Clear(SKColors.White);
        Draw(surface.Canvas, new SKRect(0, 0, width, height), chart, text, scale: width / 600f);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Draws the chart inside <paramref name="area"/>; <paramref name="scale"/> 1 suits a 600-point-wide area.</summary>
    public static void Draw(SKCanvas canvas, SKRect area, ChartSpec chart, TextPainter text, float scale = 1)
    {
        var pad = 12 * scale;
        var top = area.Top + pad;
        if (chart.Title is { } title)
        {
            text.DrawCentred(canvas, text.Fit(title, 14 * scale, true, area.Width - 2 * pad), area.MidX, top + 14 * scale, 14 * scale, true, Ink);
            top += 26 * scale;
        }
        var named = chart.Series.Where(s => s.Name.Length > 0).ToList();
        if (chart.Kind != "pie" && named.Count > 0)
        {
            var x = area.Left + pad;
            for (var i = 0; i < chart.Series.Count; i++)
            {
                if (chart.Series[i].Name.Length == 0) continue;
                using var swatch = new SKPaint { Color = Palette[i % Palette.Length], IsAntialias = true };
                canvas.DrawRect(x, top + 2 * scale, 10 * scale, 10 * scale, swatch);
                var label = text.Fit(chart.Series[i].Name, 10 * scale, false, 160 * scale);
                text.Draw(canvas, label, x + 14 * scale, top + 11 * scale, 10 * scale, false, Ink);
                x += 14 * scale + text.Measure(label, 10 * scale) + 16 * scale;
            }
            top += 20 * scale;
        }
        var plot = new SKRect(area.Left + pad, top, area.Right - pad, area.Bottom - pad);
        if (chart.Kind == "pie") Pie(canvas, plot, chart, text, scale);
        else Axes(canvas, plot, chart, text, scale);
    }

    static void Axes(SKCanvas canvas, SKRect plot, ChartSpec chart, TextPainter text, float scale)
    {
        var values = chart.Series.SelectMany(s => s.Values).DefaultIfEmpty(0).ToList();
        var (low, high, step) = NiceRange(Math.Min(0, values.Min()), Math.Max(0, values.Max()));
        var labelSize = 9 * scale;
        var axisWidth = Enumerable.Range(0, (int)Math.Round((high - low) / step) + 1)
            .Max(i => text.Measure(Number(low + i * step), labelSize)) + 6 * scale;
        var inner = new SKRect(plot.Left + axisWidth, plot.Top, plot.Right, plot.Bottom - 18 * scale);
        float Y(double v) => (float)(inner.Bottom - (v - low) / (high - low) * inner.Height);

        using var grid = new SKPaint { Color = Grid, StrokeWidth = 1 * scale, IsAntialias = true, Style = SKPaintStyle.Stroke };
        for (var v = low; v <= high + step / 2; v += step)
        {
            canvas.DrawLine(inner.Left, Y(v), inner.Right, Y(v), grid);
            var label = Number(v);
            text.Draw(canvas, label, inner.Left - 4 * scale - text.Measure(label, labelSize), Y(v) + 3 * scale, labelSize, false, Faint);
        }
        using var axis = new SKPaint { Color = Faint, StrokeWidth = 1 * scale, IsAntialias = true, Style = SKPaintStyle.Stroke };
        canvas.DrawLine(inner.Left, Y(0), inner.Right, Y(0), axis);

        var count = Math.Max(1, chart.Labels.Count);
        var slot = inner.Width / count;
        var every = Math.Max(1, (int)Math.Ceiling(count / (inner.Width / (40 * scale))));
        for (var i = 0; i < chart.Labels.Count; i += every)
        {
            var label = text.Fit(chart.Labels[i], labelSize, false, slot * every - 4 * scale);
            text.DrawCentred(canvas, label, inner.Left + slot * (i + 0.5f), inner.Bottom + 13 * scale, labelSize, false, Ink);
        }

        if (chart.Kind == "line")
        {
            for (var s = 0; s < chart.Series.Count; s++)
            {
                using var line = new SKPaint { Color = Palette[s % Palette.Length], StrokeWidth = 2.2f * scale, IsAntialias = true, Style = SKPaintStyle.Stroke };
                using var dot = new SKPaint { Color = Palette[s % Palette.Length], IsAntialias = true };
                using var path = new SKPath();
                var points = chart.Series[s].Values.Take(count).Select((v, i) => new SKPoint(inner.Left + slot * (i + 0.5f), Y(v))).ToList();
                for (var i = 0; i < points.Count; i++)
                    if (i == 0) path.MoveTo(points[i]); else path.LineTo(points[i]);
                canvas.DrawPath(path, line);
                if (points.Count <= 40) foreach (var p in points) canvas.DrawCircle(p, 3 * scale, dot);
            }
            return;
        }
        var bars = chart.Series.Count;
        var group = slot * 0.75f;
        var width = group / bars;
        for (var s = 0; s < bars; s++)
        {
            using var fill = new SKPaint { Color = Palette[s % Palette.Length], IsAntialias = true };
            var series = chart.Series[s].Values;
            for (var i = 0; i < Math.Min(count, series.Count); i++)
            {
                var x = inner.Left + slot * i + (slot - group) / 2 + width * s;
                var (a, b) = (Y(0), Y(series[i]));
                canvas.DrawRect(new SKRect(x + 0.5f * scale, Math.Min(a, b), x + width - 0.5f * scale, Math.Max(a, b)), fill);
            }
        }
    }

    static void Pie(SKCanvas canvas, SKRect plot, ChartSpec chart, TextPainter text, float scale)
    {
        var values = chart.Series[0].Values.Select(v => Math.Max(0, v)).ToList();
        var total = values.Sum();
        if (total <= 0)
        {
            text.DrawCentred(canvas, "No values to show", plot.MidX, plot.MidY, 11 * scale, false, Faint);
            return;
        }
        var legendWidth = Math.Min(plot.Width * 0.45f, 220 * scale);
        var size = Math.Min(plot.Width - legendWidth - 10 * scale, plot.Height);
        var circle = SKRect.Create(plot.Left, plot.MidY - size / 2, size, size);
        var start = -90f;
        var labelSize = 10 * scale;
        var row = Math.Min(16 * scale, plot.Height / Math.Max(1, values.Count));
        var legendTop = plot.MidY - row * values.Count / 2;
        for (var i = 0; i < values.Count; i++)
        {
            var sweep = (float)(values[i] / total * 360);
            using var fill = new SKPaint { Color = Palette[i % Palette.Length], IsAntialias = true };
            using var edge = new SKPaint { Color = SKColors.White, StrokeWidth = 1.5f * scale, IsAntialias = true, Style = SKPaintStyle.Stroke };
            using var path = new SKPath();
            path.MoveTo(circle.MidX, circle.MidY);
            path.ArcTo(circle, start, sweep, false);
            path.Close();
            canvas.DrawPath(path, fill);
            canvas.DrawPath(path, edge);
            start += sweep;

            var y = legendTop + row * i;
            var x = circle.Right + 14 * scale;
            canvas.DrawRect(x, y + 2 * scale, 9 * scale, 9 * scale, fill);
            var name = i < chart.Labels.Count ? chart.Labels[i] : (i + 1).ToString(CultureInfo.InvariantCulture);
            var label = $"{name}: {values[i].ToString("#,0.##", CultureInfo.InvariantCulture)} ({(values[i] / total).ToString("P0", CultureInfo.InvariantCulture)})";
            text.Draw(canvas, text.Fit(label, labelSize, false, plot.Right - x - 14 * scale), x + 13 * scale, y + 10 * scale, labelSize, false, Ink);
        }
    }

    /// <summary>An axis from low to high in round steps (1, 2 or 5 times a power of ten).</summary>
    internal static (double Low, double High, double Step) NiceRange(double low, double high)
    {
        if (high - low < 1e-12) high = low + 1;
        var rough = (high - low) / 5;
        var power = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        var step = new[] { 1, 2, 5, 10 }.Select(m => m * power).First(s => s >= rough);
        return (Math.Floor(low / step) * step, Math.Ceiling(high / step) * step, step);
    }

    internal static string Number(double v)
    {
        var a = Math.Abs(v);
        return a >= 1e9 ? (v / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + "B"
            : a >= 1e6 ? (v / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + "M"
            : a >= 1e4 ? (v / 1e3).ToString("0.#", CultureInfo.InvariantCulture) + "k"
            : v.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
