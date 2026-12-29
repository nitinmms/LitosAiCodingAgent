using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Litos.VoiceDrive.Agent.Listening;

public sealed record PodcastShow(string Name, string FeedUrl, string By = "");

/// <summary>An episode as its feed describes it. <paramref name="Description"/> is plain text.</summary>
public sealed record PodcastEpisode(string Show, string Title, string AudioUrl, DateTimeOffset? Published, double Seconds, string Description,
    string? TranscriptUrl, string? TranscriptType);

/// <summary>
/// Finds podcasts and their episodes with no account or key: Apple's free directory search gives a show's public feed,
/// and the feed lists the episodes. Shows found once are remembered, so they need no search again, and each feed's last
/// copy is kept for when there is no signal.
/// </summary>
public sealed partial class PodcastDirectory(HttpClient http, string folder, Action<string>? log = null, TimeProvider? clock = null)
{
    public const int MaxFeedBytes = 30_000_000, MaxEpisodes = 1000, MaxDescription = 6000;
    static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly object _gate = new();

    string ShowsPath => Path.Combine(Directory.CreateDirectory(folder).FullName, "shows.json");

    /// <summary>The shows found before, the latest used first.</summary>
    public IReadOnlyList<PodcastShow> Known()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(ShowsPath) ? JsonSerializer.Deserialize<List<PodcastShow>>(File.ReadAllText(ShowsPath)) ?? [] : [];
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return [];
            }
        }
    }

    public void Remember(PodcastShow show)
    {
        lock (_gate) File.WriteAllText(ShowsPath, JsonSerializer.Serialize(Known().Where(s => s.FeedUrl != show.FeedUrl).Prepend(show).Take(100)));
    }

    /// <summary>The show the driver named: one known already if all the words fit it, else the directory's best match; null when nothing is found.</summary>
    public async Task<PodcastShow?> FindAsync(string name, CancellationToken ct)
    {
        var words = Words(name);
        if (words.Count > 0 && Known().FirstOrDefault(s => words.All(w => Words(s.Name).Contains(w))) is { } known) return known;
        return (await SearchAsync(name, ct)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<PodcastShow>> SearchAsync(string name, CancellationToken ct)
    {
        var country = RegionInfo.CurrentRegion.TwoLetterISORegionName;
        var shows = country.Length == 2 && country.All(char.IsAsciiLetterUpper) ? await SearchIn(country) : [];
        return shows.Count > 0 ? shows : await SearchIn(null);

        async Task<List<PodcastShow>> SearchIn(string? store)
        {
            var url = $"https://itunes.apple.com/search?media=podcast&entity=podcast&limit=8&term={Uri.EscapeDataString(name)}" + (store is null ? "" : $"&country={store}");
            using var response = await http.GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.BadRequest) return []; // a country with no store
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var found = new List<PodcastShow>();
            foreach (var r in doc.RootElement.GetProperty("results").EnumerateArray())
                if (Str(r, "feedUrl") is { } feed && Str(r, "collectionName") is { } title) found.Add(new PodcastShow(title, feed, Str(r, "artistName") ?? ""));
            return found;
        }
        static string? Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>The show's episodes, newest first; its last saved copy when the feed can't be reached.</summary>
    public async Task<IReadOnlyList<PodcastEpisode>> EpisodesAsync(PodcastShow show, CancellationToken ct)
    {
        var copy = Path.Combine(Directory.CreateDirectory(folder).FullName, "feed-" + ListeningItem.IdFor(show.FeedUrl) + ".json");
        var kept = Load();
        if (kept is not null && _clock.GetUtcNow() - File.GetLastWriteTimeUtc(copy) < Fresh) return kept;
        try
        {
            using var response = await http.GetAsync(Secure(show.FeedUrl), HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                bytes.Write(buffer, 0, read);
                if (bytes.Length > MaxFeedBytes) throw new InvalidDataException("The podcast's feed is too large.");
            }
            bytes.Position = 0;
            var episodes = Parse(bytes, show.Name);
            if (episodes.Count == 0) throw new InvalidDataException("The podcast's feed lists no episodes.");
            File.WriteAllText(copy, JsonSerializer.Serialize(episodes));
            return episodes;
        }
        catch (Exception ex) when (kept is not null && !ct.IsCancellationRequested && (ex is HttpRequestException or TaskCanceledException or IOException or XmlException or InvalidDataException))
        {
            log?.Invoke($"The feed of {show.Name} couldn't be read ({ex.GetType().Name}): using the last copy.");
            return kept;
        }

        List<PodcastEpisode>? Load()
        {
            try
            {
                return File.Exists(copy) ? JsonSerializer.Deserialize<List<PodcastEpisode>>(File.ReadAllText(copy)) : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return null;
            }
        }
    }

    /// <summary>An RSS feed's episodes with audio, newest first.</summary>
    public static List<PodcastEpisode> Parse(Stream feed, string show)
    {
        var episodes = new List<PodcastEpisode>();
        using var xml = XmlReader.Create(feed, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true });
        while (episodes.Count < MaxEpisodes && xml.ReadToFollowing("item"))
        {
            string title = "", description = "", content = "", audio = "", duration = "", date = "";
            string? transcript = null, type = null;
            using var item = xml.ReadSubtree();
            item.Read();
            item.Read();
            while (!item.EOF)
            {
                if (item.NodeType != XmlNodeType.Element)
                {
                    item.Read();
                    continue;
                }
                switch (item.Name)
                {
                    case "title": title = item.ReadElementContentAsString(); break;
                    case "description": description = item.ReadElementContentAsString(); break;
                    case "content:encoded": content = item.ReadElementContentAsString(); break;
                    case "pubDate": date = item.ReadElementContentAsString(); break;
                    case "itunes:duration": duration = item.ReadElementContentAsString(); break;
                    case "enclosure":
                        if (audio.Length == 0 && (item.GetAttribute("type") ?? "audio/").StartsWith("audio", StringComparison.OrdinalIgnoreCase)) audio = item.GetAttribute("url") ?? "";
                        item.Skip();
                        break;
                    case "podcast:transcript":
                        var kind = item.GetAttribute("type") ?? "";
                        // Several forms may be offered: timed captions first, then JSON; never plain text or a page with no times.
                        if (item.GetAttribute("url") is { } url && Rank(kind) > Rank(type)) (transcript, type) = (url, kind);
                        item.Skip();
                        break;
                    default: item.Skip(); break;
                }
            }
            if (audio.Length == 0) continue;
            var text = Plain(content.Length > description.Length ? content : description);
            if (transcript is null && TranscriptPage().Match(text) is { Success: true } page) (transcript, type) = (page.Value, "text/html");
            episodes.Add(new PodcastEpisode(show, WebUtility.HtmlDecode(title).Trim(), Secure(audio), Date(date), Seconds(duration),
                text.Length <= MaxDescription ? text : text[..MaxDescription], transcript is null ? null : Secure(transcript), type));
        }
        return [.. episodes.OrderByDescending(e => e.Published ?? DateTimeOffset.MinValue)];

        static int Rank(string? kind) => kind?.ToLowerInvariant() switch
        {
            null => 0,
            "text/vtt" => 4,
            "application/x-subrip" or "application/srt" or "text/srt" => 3,
            "application/json" => 2,
            _ => 0,
        };
    }

    /// <summary>The episode the driver asked for: the newest for "latest" or nothing, else the one whose title and description fit the words best; null when none fits.</summary>
    public static PodcastEpisode? Pick(IReadOnlyList<PodcastEpisode> episodes, string? which)
    {
        var words = Words(which ?? "");
        words.ExceptWith(["latest", "newest", "last", "recent", "most", "new", "episode", "one", "the", "with", "about", "on", "from", "of", "and", "a", "podcast"]);
        if (words.Count == 0) return episodes.FirstOrDefault();
        PodcastEpisode? best = null;
        var most = 0.0;
        foreach (var e in episodes) // newest first, so a tie goes to the newer
        {
            var title = Words(e.Title);
            var about = Words(e.Description);
            var score = words.Sum(w => title.Contains(w) ? 3.0 : about.Contains(w) ? 1.0 : 0);
            if (score > most) (best, most) = (e, score);
        }
        return most >= words.Count ? best : null; // on average, every word at least in the description
    }

    /// <summary>The chapters a description lists, with their times in the audio: "(1:01:24) – Multi-agent AI systems".</summary>
    public static List<Chapter> Chapters(string description)
    {
        var found = new List<Chapter>();
        foreach (Match m in ChapterLine().Matches(description))
        {
            var at = TranscriptReader.Time(m.Groups["t"].Value);
            if (at is { } seconds && (found.Count == 0 || seconds > found[^1].At)) found.Add(new Chapter(seconds, m.Groups["name"].Value.Trim()));
        }
        return found.Count >= 3 ? found : [];
    }

    internal static HashSet<string> Words(string text) =>
        [.. WordPattern().Matches(WebUtility.HtmlDecode(text).ToLowerInvariant()).Select(m => m.Value.EndsWith("'s", StringComparison.Ordinal) ? m.Value[..^2] : m.Value)];

    /// <summary>Android refuses plain http; podcast hosts all answer on https too.</summary>
    static string Secure(string url) => url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "https://" + url[7..] : url;

    static string Plain(string html)
    {
        var text = Breaks().Replace(html, "\n");
        text = WebUtility.HtmlDecode(Tags().Replace(text, " "));
        return Blank().Replace(Spaces().Replace(text, " "), "\n").Trim();
    }

    static DateTimeOffset? Date(string text)
    {
        text = text.Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) return date;
        var cut = text.LastIndexOf(' '); // a named zone ("EST") .NET doesn't read: the day is what matters
        return cut > 0 && DateTimeOffset.TryParse(text[..cut], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date) ? date : null;
    }

    static double Seconds(string text) => TranscriptReader.Time(text.Trim()) ?? 0;

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+(?:'s)?")] private static partial Regex WordPattern();
    [GeneratedRegex(@"</?(p|br|div|li|ul|ol|h\d)\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Breaks();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tags();
    [GeneratedRegex(@"[ \t\u00A0]+")] private static partial Regex Spaces();
    [GeneratedRegex(@"\s*\n\s*")] private static partial Regex Blank();
    [GeneratedRegex(@"https?://[^\s""<>)]*transcript[^\s""<>)]*", RegexOptions.IgnoreCase)] private static partial Regex TranscriptPage();
    [GeneratedRegex(@"[\(\[]?(?<t>\d{1,2}:\d{2}(?::\d{2})?)[\)\]]?\s*[-–—:|]*\s*(?<name>\p{L}[^\n]{1,140}|\d[^\n:]{2,140})")] private static partial Regex ChapterLine();
}
