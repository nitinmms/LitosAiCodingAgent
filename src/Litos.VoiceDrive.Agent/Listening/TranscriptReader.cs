using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;

namespace Litos.VoiceDrive.Agent.Listening;

/// <summary>A transcript as published: its lines and, on a page, its chapter headings, both in the transcript's own times.</summary>
public sealed record PublishedTranscript(List<ProgrammeLine> Lines, List<Chapter> Headings);

/// <summary>
/// Reads the transcripts podcasts publish: WebVTT and SRT captions, the podcast JSON form, and transcript pages whose
/// lines carry a time (Lex Fridman's). Short captions by one speaker are joined into lines of up to about half a minute.
/// </summary>
public static partial class TranscriptReader
{
    const double JoinSeconds = 25;
    const int JoinChars = 450;

    public static PublishedTranscript Read(string text, string? type) => type?.ToLowerInvariant() switch
    {
        "application/json" => new(Join(Json(text)), []),
        "text/html" => Page(text),
        _ => new(Join(Captions(text)), []),
    };

    /// <summary>"1:02:09", "18:40", "00:00:01.523", "4246" (seconds) → seconds; null when it is none of these.</summary>
    public static double? Time(string text)
    {
        var total = 0.0;
        var parts = text.Trim().Replace(',', '.').Split(':');
        if (parts.Length > 3) return null;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return null;
            total = total * 60 + n;
        }
        return total;
    }

    static IEnumerable<ProgrammeLine> Captions(string text)
    {
        double? at = null;
        var words = new StringBuilder();
        var speaker = "";
        foreach (var raw in text.Replace("\r", "").Split('\n').Append(""))
        {
            var line = raw.Trim();
            if (Cue().Match(line) is { Success: true } cue)
            {
                at = Time(cue.Groups[1].Value);
                words.Clear();
            }
            else if (line.Length == 0)
            {
                if (at is { } start && words.Length > 0) yield return new ProgrammeLine(start, speaker, words.ToString());
                at = null;
            }
            else if (at is not null)
            {
                if (Voice().Match(line) is { Success: true } voice)
                {
                    speaker = voice.Groups[1].Value.Trim();
                    line = line[voice.Length..];
                }
                line = System.Net.WebUtility.HtmlDecode(Tag().Replace(line, "")).Trim();
                if (line.Length > 0) words.Append(words.Length > 0 ? " " : "").Append(line);
            }
        }
    }

    static IEnumerable<ProgrammeLine> Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("segments", out var segments)) yield break;
        foreach (var s in segments.EnumerateArray())
            if (s.TryGetProperty("startTime", out var t) && t.TryGetDouble(out var at) && s.TryGetProperty("body", out var body) && body.GetString()?.Trim() is { Length: > 0 } words)
                yield return new ProgrammeLine(at, s.TryGetProperty("speaker", out var who) ? who.GetString() ?? "" : "", words);
    }

    static PublishedTranscript Page(string html)
    {
        var lines = new List<ProgrammeLine>();
        var headings = new List<Chapter>();
        string? heading = null;
        var speaker = "";
        foreach (var e in new HtmlParser().ParseDocument(html).QuerySelectorAll("h2, .ts-segment"))
        {
            if (e.LocalName == "h2")
            {
                heading = e.TextContent.Trim();
                continue;
            }
            if (Time(e.QuerySelector(".ts-timestamp")?.TextContent.Trim(' ', '(', ')', '\n', '\t', '\r') ?? "x") is not { } at) continue;
            if (e.QuerySelector(".ts-name")?.TextContent.Trim() is { Length: > 0 } name) speaker = name; // left blank when the same person goes on
            var words = e.QuerySelector(".ts-text")?.TextContent.Trim() ?? "";
            if (heading is not null)
            {
                headings.Add(new Chapter(at, heading));
                heading = null;
            }
            if (words.Length > 0) lines.Add(new ProgrammeLine(at, speaker, words));
        }
        return new PublishedTranscript(lines, headings);
    }

    static List<ProgrammeLine> Join(IEnumerable<ProgrammeLine> captions)
    {
        var lines = new List<ProgrammeLine>();
        foreach (var c in captions)
            if (lines.Count > 0 && lines[^1] is var last && last.Speaker == c.Speaker && c.At - last.At < JoinSeconds && last.Text.Length + c.Text.Length < JoinChars)
                lines[^1] = last with { Text = last.Text + " " + c.Text };
            else lines.Add(c);
        return lines;
    }

    [GeneratedRegex(@"^((?:\d+:)?\d{1,2}:\d{2}[.,]\d{1,3})\s*-->")] private static partial Regex Cue();
    [GeneratedRegex(@"^<v(?:\.[^ >]*)?\s+([^>]+)>")] private static partial Regex Voice();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tag();
}

/// <summary>
/// Lines a transcript up with the audio. A podcast's audio has adverts its transcript leaves out, so the two drift
/// apart by minutes; the chapters are listed in both (the feed in the audio's times, the page in its own), which gives
/// the difference at each chapter for nothing.
/// </summary>
public static class TranscriptTiming
{
    /// <summary>A transcript that ends this much before (or after) the audio, with no chapters to go by, isn't trusted.</summary>
    public const double UnsureSeconds = 45;

    /// <param name="audio">The chapters in the audio's times (from the feed).</param>
    /// <returns>The lines in the audio's times, and whether they can be relied on.</returns>
    public static (List<ProgrammeLine> Lines, bool Unsure) Align(PublishedTranscript transcript, IReadOnlyList<Chapter> audio, double audioSeconds)
    {
        if (transcript.Lines.Count == 0) return ([], true);
        var anchors = new List<(double Text, double Shift)>();
        foreach (var heading in transcript.Headings)
            if (audio.FirstOrDefault(c => Same(c.Title, heading.Title)) is { } match && (anchors.Count == 0 || heading.At > anchors[^1].Text))
                anchors.Add((heading.At, match.At - heading.At));
        var end = transcript.Lines[^1].At;
        if (anchors.Count < 2)
            return (transcript.Lines, audioSeconds > 0 && Math.Abs(audioSeconds - end) > UnsureSeconds + 25); // the last line itself lasts a while

        var lines = new List<ProgrammeLine>(transcript.Lines.Count);
        var a = 0;
        foreach (var line in transcript.Lines)
        {
            while (a + 1 < anchors.Count && anchors[a + 1].Text <= line.At) a++;
            lines.Add(line with { At = line.At + anchors[a].Shift });
        }
        return (lines, false);
    }

    /// <summary>
    /// How far the transcript is out, from what was just heard: the words transcribed from the audio up to
    /// <paramref name="heardUntil"/> are looked for in the lines. Null when they aren't clearly there.
    /// </summary>
    public static double? Shift(IReadOnlyList<ProgrammeLine> lines, string heard, double heardUntil)
    {
        var wanted = Runs(Tokens(heard)).ToHashSet();
        if (wanted.Count < 20) return null;
        double? best = null;
        var most = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            // The heard words end somewhere in line i when the lines up to it hold most of them.
            var tokens = new List<string>();
            for (var j = i; j >= 0 && lines[i].At - lines[j].At < 180; j--) tokens.InsertRange(0, Tokens(lines[j].Text));
            var shared = Runs(tokens).Distinct().Count(wanted.Contains);
            if (shared <= most) continue;
            most = shared;
            best = heardUntil - (i + 1 < lines.Count ? lines[i + 1].At : lines[i].At);
        }
        return most >= wanted.Count * 0.35 ? best : null;
    }

    static List<string> Tokens(string text) => [.. text.ToLowerInvariant().Split((char[])[' ', '\n', '\t', ',', '.', '?', '!', ';', ':', '"', '“', '”', '—', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries)];

    static IEnumerable<string> Runs(List<string> t)
    {
        for (var i = 0; i + 2 < t.Count; i++) yield return t[i] + " " + t[i + 1] + " " + t[i + 2];
    }

    static bool Same(string a, string b)
    {
        var (x, y) = (PodcastDirectory.Words(a), PodcastDirectory.Words(b));
        return x.Count > 0 && x.SetEquals(y);
    }
}
