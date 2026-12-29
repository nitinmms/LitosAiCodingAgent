using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Litos.VoiceDrive.Agent.Reading;
using Litos.VoiceDrive.Agent.Tools;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent.Listening;

/// <summary>
/// listen: the live voice's own tool for podcasts and made shows (docs/voice-drive-listening.md §4). Playing never
/// overlaps the conversation: the actions that play something close it, and the controller then starts the sound.
/// </summary>
public sealed class ListenTool(ListeningController listening)
{
    public const string Name = "listen";
    const int MaxFound = 5;

    public LocalTool Tool() => new(Name,
        "Play podcasts, and shows made for the driver, and move around in them: play an episode, carry on, pause, go back or forward, go to a topic or time, "
        + "find what was said earlier, get the exact words of the last minutes, list a podcast's episodes or what was being listened to, or change the rest of a made show.",
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("play", "play_show", "carry_on", "pause", "back", "forward", "go_to", "find", "recent", "episodes", "status", "change") },
                ["podcast"] = Text("play, episodes: the podcast's name, e.g. \"Lex Fridman\"."),
                ["episode"] = Text("play: words from the episode's title, guest or subject; leave out for the latest."),
                ["title"] = Text("play_show: words from the show's title; leave out for the newest."),
                ["seconds"] = new JsonObject { ["type"] = "integer", ["description"] = "back, forward: how far (30 if not said)." },
                ["to"] = Text("go_to: a topic (\"the part about jobs\"), \"next chapter\", \"start\", or a time such as 1:20:00."),
                ["words"] = Text("find: the words to look for; try other wordings if nothing matches."),
                ["request"] = Text("change: what the driver wants from the rest of the show, in full."),
            },
            ["required"] = new JsonArray("action"),
        },
        "Podcasts and shows: when the driver asks to play a podcast or an episode, call listen with action play; to go on with what they were listening to, carry_on. "
        + "It starts when this conversation closes, which happens by itself. Never pretend to play or read out an episode. "
        + (listening.Store.All().FirstOrDefault(i => i.IsShow && !i.Finished) is { } show ? $"A show made for them is ready to hear: \"{show.Title}\" (action play_show). " : "")
        + "When they ask you to make a show or podcast about something (a topic, files or links they shared, their week, the news), that is ask_litos's work: pass on what they want in full, with the length and style if they said.",
        _ => "This works only in a live conversation.")
    {
        RunLive = RunAsync,
    };

    static JsonObject Text(string description) => new() { ["type"] = "string", ["description"] = description };

    internal async Task<LocalToolResult> RunAsync(string arguments, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
        var args = new PhoneTool.Args(doc.RootElement);
        var action = args.Str("action")?.ToLowerInvariant();
        try
        {
            return action switch
            {
                "play" => await PlayAsync(args.Str("podcast"), args.Str("episode"), ct),
                "play_show" => PlayShow(args.Str("title")),
                "carry_on" => CarryOn(),
                "pause" => Pause(),
                "back" => Move(-Math.Abs(args.Int("seconds") ?? 30)),
                "forward" => Move(Math.Abs(args.Int("seconds") ?? 30)),
                "go_to" => GoTo(args.Str("to")),
                "find" => Find(args.Str("words")),
                "recent" => await RecentAsync(ct),
                "episodes" => await EpisodesAsync(args.Str("podcast"), ct),
                "status" => Status(),
                "change" => Change(args.Str("request")),
                _ => new("Unknown action."),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Xml.XmlException or InvalidDataException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new("The podcast directory or feed couldn't be reached. Say so, and that downloaded episodes still play without a signal.");
        }
    }

    async Task<LocalToolResult> PlayAsync(string? podcast, string? episode, CancellationToken ct)
    {
        if (podcast is null && episode is null) return CarryOn();
        if (podcast is null)
        {
            // Only an episode's words: one played before, else one from the podcast they last listened to.
            var words = PodcastDirectory.Words(episode!);
            if (listening.Store.All().FirstOrDefault(i => words.All(w => PodcastDirectory.Words(i.Show + " " + i.Title).Contains(w))) is { } before) return Start(before);
            podcast = listening.Current is { IsShow: false } now ? now.Show : listening.Store.All().FirstOrDefault(i => !i.IsShow)?.Show;
            if (podcast is null) return new("Ask which podcast it is from.");
        }
        PodcastShow? show;
        IReadOnlyList<PodcastEpisode> episodes;
        try
        {
            show = await listening.Directory.FindAsync(podcast, ct);
            if (show is null) return new($"No podcast called \"{podcast}\" was found. Say so, and ask for its exact name. Some shows are only on Spotify and can't be played here.");
            episodes = await listening.Directory.EpisodesAsync(show, ct);
        }
        catch (HttpRequestException) when (Downloaded(podcast, episode) is not null)
        {
            return Start(Downloaded(podcast, episode)!); // no signal, but it's on the phone
        }
        listening.Directory.Remember(show);
        if (PodcastDirectory.Pick(episodes, episode) is not { } picked)
            return new($"No episode of {show.Name} matches \"{episode}\". Its latest are: {Titles(episodes)}. Say so, and offer one or two of these.");
        return Start(listening.ItemFor(picked));
    }

    ListeningItem? Downloaded(string podcast, string? episode)
    {
        var words = PodcastDirectory.Words(podcast + " " + (episode is null || PodcastDirectory.Words(episode).IsSubsetOf(["latest", "newest", "last", "the", "episode"]) ? "" : episode));
        return listening.Store.All().FirstOrDefault(i => i.AudioFile is not null && words.All(w => PodcastDirectory.Words(i.Show + " " + i.Title).Contains(w)));
    }

    LocalToolResult Start(ListeningItem item)
    {
        listening.Play(item);
        var place = item.Position > 60 ? $"carrying on from {ListeningItem.Clock(item.Position)}" : item.DurationSeconds > 0 ? $"{Math.Round(item.DurationSeconds / 60)} minutes" : "";
        return new($"Playing {item.Spoken}{(place.Length > 0 ? $" ({place})" : "")}. It starts as soon as you stop talking: say what it is in one short sentence, nothing more. "
            + (item.IsShow ? "" : "If the podcast isn't the one they meant, they will say so."), SessionEnd.AfterReply);
    }

    LocalToolResult PlayShow(string? title)
    {
        var shows = listening.Store.All().Where(i => i.IsShow).OrderByDescending(i => i.Published).ToList();
        var words = PodcastDirectory.Words(title ?? "");
        words.ExceptWith(["my", "the", "show", "a", "on", "about", "latest", "new"]);
        var show = shows.FirstOrDefault(i => words.Count == 0 || words.All(w => PodcastDirectory.Words(i.Title + " " + i.Topic).Contains(w)));
        return show is not null ? Start(show)
            : new(shows.Count == 0 ? "No show has been made yet. Offer to have one made (ask_litos)." : $"No show matches. There are: {string.Join("; ", shows.Take(5).Select(s => s.Title))}.");
    }

    LocalToolResult CarryOn() => listening.CarryOn() is { } item
        ? new($"Carrying on with {item.Spoken}.", SessionEnd.Now)
        : new("Nothing was being listened to. Ask what they'd like to hear.");

    LocalToolResult Pause()
    {
        if (listening.Current is not { } item) return new("Nothing is on.");
        listening.Stop();
        return new($"{item.Spoken} is paused at {ListeningItem.Clock(item.Position)} and stays off until they ask for it. Confirm in a word or two.");
    }

    LocalToolResult Move(int seconds)
    {
        if (listening.Current is not { } item) return new("Nothing is on.");
        listening.Play(item, Within(item, item.Position + seconds));
        return new("Moved.", SessionEnd.Now);
    }

    /// <summary>In a show, only what has been made can be moved to.</summary>
    static double Within(ListeningItem item, double at)
    {
        var end = item.IsShow ? item.Segments.TakeWhile(s => s.Seconds > 0).Sum(s => s.Seconds) : item.DurationSeconds;
        return Math.Clamp(at, 0, end > 0 ? Math.Max(0, end - 2) : double.MaxValue);
    }

    LocalToolResult GoTo(string? to)
    {
        if (listening.Current is not { } item) return new("Nothing is on.");
        if (to is null) return new("Ask where to.");
        if (to.Contains(':') && TranscriptReader.Time(to) is { } time) return Go(time, ListeningItem.Clock(time));
        var words = PodcastDirectory.Words(to);
        if (words.Contains("start") || words.Contains("beginning")) return Go(0, "the start");
        if (words.Contains("next") && (words.Contains("chapter") || words.Contains("part") || words.Contains("topic")))
            return item.Chapters.FirstOrDefault(c => c.At > item.Position + 1) is { } next ? Go(next.At, $"\"{next.Title}\"") : new("There is no list of chapters to go by, or this is the last one. Offer to go forward a few minutes.");
        words.ExceptWith(Small);
        if (words.Count == 0) return new("Ask which topic.");
        if (item.Chapters.Select(c => (c, Score: Match(words, c.Title))).Where(x => x.Score >= 0.5).OrderByDescending(x => x.Score).FirstOrDefault().c is { } chapter) return Go(chapter.At, $"\"{chapter.Title}\"");
        return Passages(item, words).FirstOrDefault() is { Text: not null } p ? Go(Math.Max(0, p.At - 5), $"where that is talked about, at {ListeningItem.Clock(p.At)}") : new("Nothing in it matches that. Say so.");

        LocalToolResult Go(double at, string where)
        {
            listening.Play(item, Within(item, at));
            return new($"Going to {where}. It starts as soon as you stop talking: say so in a few words.", SessionEnd.AfterReply);
        }
    }

    LocalToolResult Find(string? words)
    {
        if (listening.Current is not { } item) return new("Nothing is on.");
        if (listening.Lines(item).Count == 0) return new("This episode has no transcript, so earlier parts can't be searched. Say so; the last minutes can be had with action recent.");
        var wanted = PodcastDirectory.Words(words ?? "");
        wanted.ExceptWith(Small);
        if (wanted.Count == 0) return new("Give the words to look for.");
        var found = Passages(item, wanted).Take(MaxFound).OrderBy(p => p.At).ToList();
        if (found.Count == 0) return new("Nothing matches those words. Try others once, then say it doesn't seem to come up.");
        var text = new StringBuilder();
        foreach (var (at, passage) in found)
            text.AppendLine($"[{ListeningItem.Clock(at)}{(at > item.HeardTo + 5 ? ", LATER THAN THEY HAVE HEARD: don't give it away unless they want it" : "")}]").AppendLine(passage);
        return new(Untrusted.Wrap("the transcript", text.ToString()));
    }

    async Task<LocalToolResult> RecentAsync(CancellationToken ct)
    {
        if (listening.Current is not { } item) return new("Nothing is on.");
        if (await listening.RecentAsync(ct) is { } heard) return new(Untrusted.Wrap("the last minutes, transcribed from the audio", heard));
        var lines = listening.Lines(item).Where(l => l.At <= item.Position && l.At > item.Position - 240).ToList();
        return lines.Count > 0 && !item.TimingUnsure ? new(Untrusted.Wrap("the last minutes", ListeningController.Script(lines)))
            : new("The last minutes couldn't be had. Ask the driver what was said, and go from that.");
    }

    async Task<LocalToolResult> EpisodesAsync(string? podcast, CancellationToken ct)
    {
        podcast ??= listening.Current?.Show;
        if (string.IsNullOrEmpty(podcast)) return new("Ask which podcast.");
        if (await listening.Directory.FindAsync(podcast, ct) is not { } show) return new($"No podcast called \"{podcast}\" was found.");
        return new($"The latest episodes of {show.Name}: {Titles(await listening.Directory.EpisodesAsync(show, ct))}. Mention two or three, briefly.");
    }

    LocalToolResult Status()
    {
        var items = listening.Store.All().Where(i => !i.Finished).Take(6).ToList();
        if (items.Count == 0) return new("Nothing has been listened to yet.");
        return new("Most recent first: " + string.Join("; ", items.Select(i => $"{i.Spoken}, {(i.Position > 5 ? "at " + ListeningItem.Clock(i.Position) : "not started")}{(i.DurationSeconds > 0 ? " of " + ListeningItem.Clock(i.DurationSeconds) : "")}")) + ".");
    }

    LocalToolResult Change(string? request)
    {
        if (request is null) return new("Ask what they'd like the rest to be about.");
        if (listening.Current is not { IsShow: true }) return new("Only a show made for the driver can be changed; a podcast can't. Offer to have a show made on it (ask_litos).");
        return listening.ChangeShow(request)
            ? new("The rest of the show is being made again to do that; the part they were in plays out first. Say so as Maya, in one short sentence.", SessionEnd.AfterReply)
            : new("The rest is still being changed from the last request. Say it needs a moment.");
    }

    static readonly string[] Small = ["the", "a", "an", "to", "of", "on", "in", "is", "it", "about", "part", "where", "they", "he", "she", "that", "and", "talk", "talks", "said", "chapter", "what", "did", "bit", "for", "with"];

    static double Match(HashSet<string> words, string text) => words.Count(PodcastDirectory.Words(text).Contains) / (double)words.Count;

    /// <summary>The passages that fit the words best: each a matching line with its neighbours, none overlapping.</summary>
    IEnumerable<(double At, string Text)> Passages(ListeningItem item, HashSet<string> words)
    {
        var lines = listening.Lines(item);
        var used = new HashSet<int>();
        foreach (var i in Enumerable.Range(0, lines.Count).Select(i => (i, Score: Match(words, lines[i].Text))).Where(x => x.Score > 0 && x.Score >= Math.Min(0.5, 1.0 / words.Count)).OrderByDescending(x => x.Score).Select(x => x.i))
        {
            if (used.Contains(i)) continue;
            var (from, to) = (Math.Max(0, i - 1), Math.Min(lines.Count - 1, i + 1));
            for (var j = from; j <= to; j++) used.Add(j);
            var text = ListeningController.Script(lines.Skip(from).Take(to - from + 1));
            yield return (lines[i].At, text.Length <= 1500 ? text : text[..1500] + "…");
        }
    }

    static string Titles(IReadOnlyList<PodcastEpisode> episodes) => string.Join("; ", episodes.Take(5).Select(e => $"\"{e.Title}\"{(e.Published is { } d ? $" ({d:d MMM})" : "")}"));
}
