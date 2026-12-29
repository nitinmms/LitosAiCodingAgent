using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Litos.Agent.Messages;
using Litos.VoiceDrive.Agent.Listening;
using Litos.VoiceDrive.Core.Link;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent.Tests;

/// <summary>A web server in the test: what it is asked, and what it answers.</summary>
sealed class Web(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Asked { get; } = [];
    public HttpClient Client => new(this, false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (Asked) Asked.Add((request, body));
        return answer(request, body);
    }

    public static HttpResponseMessage Text(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(text) };
    public static HttpResponseMessage Bytes(byte[] bytes, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new ByteArrayContent(bytes) };
}

sealed class FakePlayer : IListeningPlayer
{
    public List<(string Source, double From)> Played { get; } = [];
    public bool On;
    public int Dips;
    public double Position { get; set; }
    public double? Duration { get; set; }
    public event Action? Ended;
    public event Action<string>? Failed;
    public event Action? TakenOver;
    public void Play(string source, double from) { Played.Add((source, from)); Position = from; On = true; }
    public void Pause() => On = false;
    public void Dip(TimeSpan time) => Dips++;
    public void End() { On = false; Ended?.Invoke(); }
    public void Fail() { On = false; Failed?.Invoke("no signal"); }
    public void TakeOver() => TakenOver?.Invoke();
    public void Dispose() { }
}

public class PodcastDirectoryTests : IDisposable
{
    readonly TempFolder _temp = new();
    public void Dispose() => _temp.Dispose();

    internal const string Feed = """
        <?xml version="1.0"?><rss xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd" xmlns:podcast="https://podcastindex.org/namespace/1.0" xmlns:content="http://purl.org/rss/1.0/modules/content/"><channel><title>Talks</title>
        <item><title>Ann Lee on chips</title><pubDate>Mon, 07 Dec 2026 10:00:00 GMT</pubDate><itunes:duration>1:40:00</itunes:duration>
          <enclosure url="http://cdn.test/ann.mp3" type="audio/mpeg"/><podcast:transcript url="https://t.test/a.json" type="application/json"/><podcast:transcript url="https://t.test/a.vtt" type="text/vtt"/>
          <description>&lt;p&gt;About fabs.&lt;/p&gt;(0:00) – Start&lt;br&gt;(10:00) – Fabs&lt;br&gt;(1:01:24) – Jobs &amp;amp; pay</description></item>
        <item><title>Bob Ray on farming</title><pubDate>Fri, 18 Dec 2026 10:00:00 EST</pubDate><itunes:duration>3600</itunes:duration><enclosure url="https://cdn.test/bob.mp3" type="audio/mpeg"/>
          <description>Soil and seeds. Transcript: https://talks.test/bob-transcript here</description></item>
        <item><title>A text post</title><description>no audio</description></item>
        </channel></rss>
        """;

    static List<PodcastEpisode> Episodes() => PodcastDirectory.Parse(new MemoryStream(Encoding.UTF8.GetBytes(Feed)), "Talks");

    [Fact]
    public void AFeed_GivesItsEpisodes_NewestFirst_WithTranscripts()
    {
        var e = Episodes();
        Assert.Equal(["Bob Ray on farming", "Ann Lee on chips"], e.Select(x => x.Title));
        Assert.Equal(("https://cdn.test/ann.mp3", 6000.0, "https://t.test/a.vtt", "text/vtt"), (e[1].AudioUrl, e[1].Seconds, e[1].TranscriptUrl, e[1].TranscriptType));
        Assert.Equal(("https://talks.test/bob-transcript", "text/html", 3600.0), (e[0].TranscriptUrl, e[0].TranscriptType, e[0].Seconds));
    }

    [Theory]
    [InlineData(null, "Bob Ray on farming")]
    [InlineData("the latest episode", "Bob Ray on farming")]
    [InlineData("the one with Ann Lee", "Ann Lee on chips")]
    [InlineData("about fabs", "Ann Lee on chips")]
    [InlineData("quantum gravity", null)]
    public void PicksTheEpisodeAskedFor(string? which, string? title) => Assert.Equal(title, PodcastDirectory.Pick(Episodes(), which)?.Title);

    [Fact]
    public void Chapters_ComeFromTheDescription()
    {
        Assert.Equal([(0.0, "Start"), (600.0, "Fabs"), (3684.0, "Jobs & pay")], PodcastDirectory.Chapters(Episodes()[1].Description).Select(c => (c.At, c.Title)));
        Assert.Empty(PodcastDirectory.Chapters("We meet at 10:30 sharp."));
    }

    [Fact]
    public async Task SearchesApple_ThenRemembers_AndUsesTheLastCopyWithNoSignal()
    {
        var down = false;
        var web = new Web((r, _) => down ? throw new HttpRequestException("no signal")
            : r.RequestUri!.Host == "itunes.apple.com" ? Web.Text("""{"results":[{"collectionName":"Talks","feedUrl":"https://f.test/rss","artistName":"Host"},{"collectionName":"No feed"}]}""") : Web.Text(Feed));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var directory = new PodcastDirectory(web.Client, _temp.File("pods"), null, clock);
        var show = await directory.FindAsync("talks", default);
        Assert.Equal(new PodcastShow("Talks", "https://f.test/rss", "Host"), show);
        directory.Remember(show!);
        Assert.Equal(2, (await directory.EpisodesAsync(show!, default)).Count);

        down = true;
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal(show, await directory.FindAsync("Talks", default)); // known: no search
        Assert.Equal(2, (await directory.EpisodesAsync(show!, default)).Count);
    }
}

public class TranscriptTests
{
    [Fact]
    public void ReadsCaptions_Json_AndPages()
    {
        var vtt = TranscriptReader.Read("WEBVTT\n\n00:00:01.500 --> 00:00:03.000\n<v Ann>Hello &amp; welcome\n\n00:00:03.000 --> 00:00:05.000\n<v Ann>to the show\n\n00:00:06.000 --> 00:00:08.000\n<v Bob>Thanks", "text/vtt");
        Assert.Equal([new ProgrammeLine(1.5, "Ann", "Hello & welcome to the show"), new(6, "Bob", "Thanks")], vtt.Lines);
        Assert.Equal(63.2, Assert.Single(TranscriptReader.Read("1\n00:01:03,200 --> 00:01:05,000\nHi", "application/srt").Lines).At, 3);
        Assert.Equal(new ProgrammeLine(2, "Ann", "Hi"), Assert.Single(TranscriptReader.Read("""{"segments":[{"speaker":"Ann","startTime":2,"body":"Hi"}]}""", "application/json").Lines));
        var page = TranscriptReader.Read("""<h2>Jobs</h2><div class="ts-segment"><span class="ts-name">Ann</span><span class="ts-timestamp">(00:01:00)</span><span class="ts-text">Work.</span></div><div class="ts-segment"><span class="ts-name"></span><span class="ts-timestamp">(00:01:30)</span><span class="ts-text">More.</span></div>""", "text/html");
        Assert.Equal([new ProgrammeLine(60, "Ann", "Work."), new(90, "Ann", "More.")], page.Lines);
        Assert.Equal((60.0, "Jobs"), (page.Headings[0].At, page.Headings[0].Title));
    }

    [Theory]
    [InlineData("1:02:09", 3729.0)]
    [InlineData("18:40", 1120.0)]
    [InlineData("4246", 4246.0)]
    [InlineData("soon", null)]
    public void ReadsTimes(string text, double? seconds) => Assert.Equal(seconds, TranscriptReader.Time(text));

    [Fact]
    public void ChaptersInBoth_PutTheTranscriptInStepWithTheAudio()
    {
        var text = new PublishedTranscript([new(0, "A", "one"), new(100, "A", "two"), new(500, "A", "three")], [new Chapter(0, "Intro"), new Chapter(100, "Jobs"), new Chapter(500, "End")]);
        var (lines, unsure) = TranscriptTiming.Align(text, [new Chapter(0, "Intro"), new Chapter(492, "Jobs"), new Chapter(892, "End")], 1000);
        Assert.False(unsure);
        Assert.Equal([0.0, 492, 892], lines.Select(l => l.At));
    }

    [Fact]
    public void WithNoChapters_ALongerAudio_IsNotTrusted()
    {
        var text = new PublishedTranscript([new(0, "A", "one"), new(1000, "A", "two")], []);
        Assert.False(TranscriptTiming.Align(text, [], 1030).Unsure);
        Assert.True(TranscriptTiming.Align(text, [], 1300).Unsure);
    }

    [Fact]
    public void WhatWasHeard_FindsHowFarOutItIs()
    {
        static string Words(int from) => string.Join(" ", Enumerable.Range(from, 12).Select(n => $"word{n}"));
        var lines = Enumerable.Range(0, 60).Select(i => new ProgrammeLine(i * 10, "A", Words(i * 12))).ToList();
        var heard = string.Join(" ", Enumerable.Range(20, 5).Select(i => Words(i * 12))); // lines 20 to 24, which end at 250
        Assert.Equal(90, TranscriptTiming.Shift(lines, heard, 340)!.Value, 3);
        Assert.Null(TranscriptTiming.Shift(lines, "nothing like it " + string.Join(" ", Enumerable.Range(0, 40).Select(n => "other" + n)), 340));
    }
}

public class SpeechMakerTests
{
    static readonly (string, string)[] Script = [(ShowHosts.Maya, "Hello."), (ShowHosts.Arjun, "Hi.")];
    static readonly byte[] Second = new byte[SpeechMaker.SampleRate * 2];
    static Func<string, string?> Keys(params string[] have) => p => have.Contains(p) ? "key-" + p : null;
    static string GeminiSpeech => $$$"""{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"audio/wav","data":"{{{Convert.ToBase64String(CallerTranscriber.Wav(Second, SpeechMaker.SampleRate))}}}"}}]}}]}""";

    [Fact]
    public async Task Gemini_VoicesBothHostsInOneRequest()
    {
        var web = new Web((_, _) => Web.Text(GeminiSpeech));
        var (wav, seconds) = await new SpeechMaker(web.Client, Keys(ChatProviders.Gemini)).MakeAsync(Script, default);
        Assert.Equal(1, seconds, 3);
        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        var (request, body) = Assert.Single(web.Asked);
        Assert.Contains(SpeechMaker.GeminiModel + ":generateContent", request.RequestUri!.ToString());
        Assert.DoesNotContain("key-", request.RequestUri.ToString());
        Assert.Contains("Kore", body);
        Assert.Contains("Puck", body);
    }

    [Fact]
    public async Task OpenRouter_AloneIsEnough_WithTheSameVoices()
    {
        var web = new Web((_, _) => Web.Bytes(Second));
        var (_, seconds) = await new SpeechMaker(web.Client, Keys(ChatProviders.OpenRouter)).MakeAsync(Script, default);
        Assert.Equal(1, seconds, 3);
        var (request, body) = Assert.Single(web.Asked);
        Assert.Equal("https://openrouter.ai/api/v1/audio/speech", request.RequestUri!.ToString());
        Assert.Equal("Bearer key-openrouter", request.Headers.Authorization!.ToString());
        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(["Kore", "Puck"], json.GetProperty("input").EnumerateArray().Select(t => t.GetProperty("voice").GetString()));
    }

    [Theory]
    [InlineData("openrouter", "openrouter.ai")]
    [InlineData("gemini", "generativelanguage.googleapis.com")]
    public async Task TheProviderTheyTalkThrough_IsTriedFirst_AndTheOtherWhenItFails(string prefer, string first)
    {
        var web = new Web((r, _) => r.RequestUri!.Host == first ? Web.Text("no", HttpStatusCode.TooManyRequests) : r.RequestUri.Host == "openrouter.ai" ? Web.Bytes(Second) : Web.Text(GeminiSpeech));
        await new SpeechMaker(web.Client, Keys(ChatProviders.Gemini, ChatProviders.OpenRouter), () => prefer).MakeAsync(Script, default);
        Assert.Equal(2, web.Asked.Count);
        Assert.Equal(first, web.Asked[0].Request.RequestUri!.Host);
    }

    [Fact]
    public async Task OpenAi_VoicesATurnAtATime()
    {
        var web = new Web((_, _) => Web.Bytes(Second));
        var (_, seconds) = await new SpeechMaker(web.Client, Keys(ChatProviders.OpenAI)).MakeAsync(Script, default);
        Assert.Equal(2, web.Asked.Count);
        Assert.Equal(2.4, seconds, 2);
    }

    [Fact]
    public async Task WithNoKey_OrAllFailing_SaysSo()
    {
        Assert.False(new SpeechMaker(new Web((_, _) => Web.Text("")).Client, Keys()).Available);
        await Assert.ThrowsAsync<ShowProblem>(() => new SpeechMaker(new Web((_, _) => Web.Text("")).Client, Keys()).MakeAsync(Script, default));
        await Assert.ThrowsAsync<ShowProblem>(() => new SpeechMaker(new Web((_, _) => Web.Text("no", HttpStatusCode.Forbidden)).Client, Keys(ChatProviders.OpenRouter)).MakeAsync(Script, default));
    }
}

public class RecentAudioTests
{
    [Theory]
    [InlineData("gemini")]
    [InlineData("openrouter")]
    public async Task FetchesOnlyTheLastStretch_AndTranscribesIt(string provider)
    {
        var web = new Web((r, _) =>
        {
            if (r.RequestUri!.Host != "cdn.test")
                return Web.Text(provider == "gemini" ? """{"candidates":[{"content":{"parts":[{"text":"Ann: chips"}]}}]}""" : """{"choices":[{"message":{"content":"Ann: chips"}}]}""");
            var range = r.Headers.Range!.Ranges.Single();
            var answer = Web.Bytes(new byte[range.To!.Value - range.From!.Value + 1], HttpStatusCode.PartialContent);
            answer.Content.Headers.ContentRange = new ContentRangeHeaderValue(range.From.Value, range.To.Value, 1_000_000);
            answer.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            return answer;
        });
        var recent = new RecentAudio(web.Client, p => p == provider ? "k" : null, (_, _) => Task.FromResult<string?>("gemini-flash"));
        var item = new ListeningItem { Id = "a", Kind = ListeningKind.Podcast, Title = "t", AudioUrl = "https://cdn.test/a.mp3", DurationSeconds = 1000 };
        Assert.Equal("Ann: chips", await recent.HearAsync(item, 500, default));
        var range = web.Asked[1].Request.Headers.Range!.Ranges.Single();
        Assert.Equal((350_000L, 499_999L), (range.From!.Value, range.To!.Value));
    }

    [Fact]
    public async Task AHostThatWouldSendEverything_IsNotUsed()
    {
        var web = new Web((_, _) => Web.Bytes(new byte[10]));
        var item = new ListeningItem { Id = "a", Kind = ListeningKind.Podcast, Title = "t", AudioUrl = "https://cdn.test/a.mp3", DurationSeconds = 1000 };
        Assert.Null(await new RecentAudio(web.Client, _ => "k", (_, _) => Task.FromResult<string?>("m")).HearAsync(item, 500, default));
        Assert.Single(web.Asked);
    }
}

/// <summary>The controller, the live tool and made shows together, with a pretend player, model and voice service.</summary>
public class ListeningControllerTests : IDisposable
{
    readonly TempFolder _temp = new();
    readonly FakePlayer _player = new();
    readonly List<string> _notices = [];
    readonly List<string> _asked = [];
    readonly List<SharedFile> _files = [];
    readonly ListeningStore _store;
    readonly Web _web;
    readonly ListeningController _listening;
    readonly ListenTool _tool;
    Func<Func<string, CancellationToken, Task<string?>>?> _search = () => null;
    IReadOnlyList<string> _work = [];
    int _plans;

    public ListeningControllerTests()
    {
        _store = new ListeningStore(_temp.File("items"), _temp.File("audio"));
        _web = new Web((r, _) => r.RequestUri!.Host switch
        {
            "itunes.apple.com" => Web.Text("""{"results":[{"collectionName":"Talks","feedUrl":"https://f.test/rss"}]}"""),
            "f.test" => Web.Text(PodcastDirectoryTests.Feed),
            "t.test" => Web.Text("WEBVTT\n\n00:00:01.000 --> 00:00:02.000\n<v Ann>Fabs are very expensive\n\n01:39:00.000 --> 01:39:05.000\n<v Bob>The secret ending"),
            "openrouter.ai" => Web.Bytes(new byte[SpeechMaker.SampleRate * 2 * 60]), // a minute a part
            _ => Web.Text("", HttpStatusCode.NotFound),
        });
        _listening = new ListeningController(new ListeningParts
        {
            Store = _store,
            Player = _player,
            Directory = new PodcastDirectory(_web.Client, _temp.File("pods")),
            Shows = new ShowMaker(new ShowSources
            {
                Store = _store,
                Speech = new SpeechMaker(_web.Client, p => p == ChatProviders.OpenRouter ? "k" : null),
                Files = () => _files,
                Ask = AskAsync,
                Search = () => _search(),
                WorkLog = () => _work,
            }),
            Recent = new RecentAudio(_web.Client, _ => null, (_, _) => Task.FromResult<string?>(null)),
            Http = _web.Client,
            Ask = AskAsync,
            Notice = _notices.Add,
            ResumeDelay = TimeSpan.FromMilliseconds(20),
        });
        _tool = new ListenTool(_listening);
    }

    public void Dispose()
    {
        _listening.Dispose();
        _temp.Dispose();
    }

    Task<string?> AskAsync(string instructions, IReadOnlyList<ContentBlock> content, CancellationToken ct)
    {
        lock (_asked) _asked.Add(instructions + "\n" + string.Concat(content.OfType<TextBlock>().Select(t => t.Text)));
        if (instructions.StartsWith("You write one part", StringComparison.Ordinal)) return Task.FromResult<string?>("MAYA: Costs first.\nARJUN: Why?\n**MAYA:** Because.");
        var n = Interlocked.Increment(ref _plans);
        return Task.FromResult<string?>($$"""Here: {"title":"The contract","facts":["Leaving costs 3 months (contract)"],"segments":[{"title":"P{{n}}a","points":["x"]},{"title":"P{{n}}b","points":["y"]},{"title":"P{{n}}c","points":["z"]}]}""");
    }

    static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 600; i++, await Task.Delay(10))
            if (done()) return;
        Assert.Fail("Never: " + what);
    }

    async Task<LocalToolResult> Do(object args) => await _tool.RunAsync(JsonSerializer.Serialize(args), default);

    async Task<ListeningItem> PlayingAnn()
    {
        Assert.Equal(SessionEnd.AfterReply, (await Do(new { action = "play", podcast = "talks", episode = "Ann Lee" })).End);
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _listening.Playing, "playing");
        await Until(() => _listening.Current!.TranscriptRead, "transcript");
        return _listening.Current!;
    }

    void Wake() { _listening.OnDriveState(RealtimeState.Connecting); _listening.OnDriveState(RealtimeState.Active); }

    [Fact]
    public async Task PlaysOnlyWhileStandingBy_AndCarriesOnAFewSecondsBack()
    {
        await Do(new { action = "play", podcast = "talks", episode = "Ann Lee" });
        Assert.False(_listening.Playing); // the conversation is still open
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "playing");
        Assert.Equal(("https://cdn.test/ann.mp3", 0.0), _player.Played.Single());

        _player.Position = 700;
        Wake();
        Assert.False(_player.On); // at once
        Assert.Equal(700, _listening.Current!.Position);
        Assert.Contains("Fabs", _listening.ConversationNote());
        Assert.NotNull(_listening.QuietLimits);
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "carries on");
        Assert.Equal(694, _player.Played.Last().From);
    }

    [Fact]
    public async Task ACall_HoldsIt_UntilItEnds()
    {
        await PlayingAnn();
        _listening.OnCall(true);
        Assert.False(_player.On);
        Wake();
        _listening.OnDriveState(RealtimeState.Standby);
        await Task.Delay(120);
        Assert.False(_player.On);
        _listening.OnCall(false);
        await Until(() => _player.On, "after the call");
    }

    [Fact]
    public async Task Pause_KeepsItOff_AndCarryOnBringsItBack()
    {
        await PlayingAnn();
        _player.Position = 50;
        Wake();
        Assert.Equal(SessionEnd.None, (await Do(new { action = "pause" })).End);
        _listening.OnDriveState(RealtimeState.Standby);
        await Task.Delay(120);
        Assert.False(_player.On);
        Assert.Null(_listening.QuietLimits);
        Wake();
        Assert.Equal(SessionEnd.Now, (await Do(new { action = "carry_on" })).End);
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "on again");
    }

    [Fact]
    public async Task StoppingTheDrive_OrAnotherApp_StopsIt_AndThePlaceIsKept()
    {
        var item = await PlayingAnn();
        _player.Position = 321;
        _player.TakeOver();
        Assert.False(_listening.Wanted);
        _listening.OnDriveState(RealtimeState.Stopped);
        Assert.Equal(321, new ListeningStore(_temp.File("items"), _temp.File("audio")).Get(item.Id)!.Position);
    }

    [Fact]
    public async Task ANearMiss_DipsTheSound_OnlyWhilePlaying()
    {
        _listening.MaybeHeard();
        await PlayingAnn();
        _listening.MaybeHeard();
        Assert.Equal(1, _player.Dips);
    }

    [Fact]
    public async Task MovesAround_AndFindsWithoutGivingTheEndAway()
    {
        var item = await PlayingAnn();
        _player.Position = 700;
        Wake();
        await Do(new { action = "back", seconds = 60 });
        Assert.Equal(640, item.Position);
        Assert.Equal(SessionEnd.AfterReply, (await Do(new { action = "go_to", to = "the part about jobs" })).End);
        Assert.Equal(3684, item.Position);
        await Do(new { action = "go_to", to = "10:30" });
        Assert.Equal(630, item.Position);
        Assert.Contains("Fabs are very expensive", (await Do(new { action = "find", words = "expensive fabs" })).Output);
        Assert.Contains("LATER THAN THEY HAVE HEARD", (await Do(new { action = "find", words = "secret ending" })).Output);
        Assert.DoesNotContain("secret ending", _listening.ConversationNote());
        Assert.Contains("Bob Ray", (await Do(new { action = "episodes", podcast = "talks" })).Output);
        Assert.Contains("Ann Lee", (await Do(new { action = "status" })).Output);
    }

    [Fact]
    public async Task ThingsThatArentThere_AreSaid()
    {
        Assert.Contains("Nothing was being listened to", (await Do(new { action = "carry_on" })).Output);
        Assert.Contains("Nothing is on", (await Do(new { action = "back" })).Output);
        Assert.Contains("No show has been made", (await Do(new { action = "play_show" })).Output);
        var none = await Do(new { action = "play", podcast = "talks", episode = "quantum gravity" });
        Assert.Equal(SessionEnd.None, none.End);
        Assert.Contains("Bob Ray", none.Output);
        await PlayingAnn();
        Assert.Contains("Only a show", (await Do(new { action = "change", request = "more on pay" })).Output);
    }

    [Fact]
    public async Task ADownload_PlaysFromThePhone()
    {
        var bytes = new byte[5000];
        using var http = new Web((_, _) => Web.Bytes(bytes)).Client;
        var item = new ListeningItem { Id = "d", Kind = ListeningKind.Podcast, Title = "t", Show = "s", AudioUrl = "https://cdn.test/d.mp3" };
        using var listening = new ListeningController(new ListeningParts
        {
            Store = _store, Player = _player, Directory = _listening.Directory, Shows = _listening.Shows, Http = http, Ask = AskAsync,
            Recent = new RecentAudio(http, _ => null, (_, _) => Task.FromResult<string?>(null)), ResumeDelay = TimeSpan.Zero,
        });
        await listening.DownloadAsync(item, null, default);
        Assert.Equal(5000, new FileInfo(item.AudioFile!).Length);
        listening.Play(item);
        listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "playing");
        Assert.Equal(item.AudioFile, _player.Played.Last().Source);
        _player.End();
        Assert.True(item.Finished);
        Assert.Null(item.AudioFile); // heard: the space is given back
    }

    // ---------- made shows ----------

    void Share(string name, string text)
    {
        var path = _temp.File(name.Replace("/", "-") + ".md");
        File.WriteAllText(path, text);
        _files.Add(new SharedFile { FileId = name, Name = name, Status = SharedFileStatus.Ready, ReadablePath = path, AddedAt = DateTimeOffset.UtcNow });
    }

    async Task<ListeningItem> Show()
    {
        Share("contract.pdf", "Leaving costs three months.");
        Share("news.test/page", "The page says otherwise.");
        return await _listening.Shows.CreateAsync(new ShowRequest("", ["contract.pdf", "news.test/page"], Minutes: 6), default);
    }

    [Fact]
    public async Task AShow_IsMadeFromSeveralFilesAndLinks_OnePartAtATime()
    {
        var show = await Show();
        Assert.Contains("Leaving costs three months.", _asked[0]);
        Assert.Contains("The page says otherwise.", _asked[0]);
        Assert.Equal([true, false, false], show.Segments.Select(s => s.Ready));
        Assert.Equal(["Maya", "Arjun", "Maya"], show.Segments[0].Lines.Select(l => l.Speaker));
        Assert.Equal("Because.", show.Segments[0].Lines[2].Text);
        Assert.False(_listening.Wanted); // it is asked before it plays
    }

    [Fact]
    public async Task AShow_PlaysThrough_MakingTheNextPartAhead_AndMayaAnswers()
    {
        var show = await Show();
        Assert.Equal(SessionEnd.AfterReply, (await Do(new { action = "play_show" })).End);
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "part one");
        _player.Position = 10;
        _listening.Tick();
        await Until(() => show.Segments[1].Ready, "part two made ahead");
        Assert.False(show.Segments[2].Ready);

        Wake();
        var note = _listening.ConversationNote()!;
        Assert.Contains("you are Maya", note);
        Assert.Contains("Leaving costs 3 months", note);
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "on again");
        _player.End();
        Assert.Equal(show.Segments[1].AudioFile, _player.Played.Last().Source);
        Assert.Equal(60, show.Position, 1);
        _player.End(); // part three isn't made yet: made, then played
        await Until(() => _player.On && _player.Played.Last().Source == show.Segments[2].AudioFile, "part three");
        _player.End();
        Assert.True(show.Finished);
        Assert.False(_listening.Wanted);
    }

    [Fact]
    public async Task ChangingAShow_PlansTheRestAgain_AndKeepsWhatWasHeard()
    {
        var show = await Show();
        await Do(new { action = "play_show" });
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "part one");
        _player.Position = 10;
        Wake();
        Assert.Equal(SessionEnd.AfterReply, (await Do(new { action = "change", request = "talk about costs" })).End);
        await Until(() => show.Segments.Count == 4 && show.Segments[1].Title == "P2a", "planned again");
        Assert.Equal("P1a", show.Segments[0].Title);
        Assert.Contains("talk about costs", show.Requests);
        _listening.OnDriveState(RealtimeState.Standby);
        await Until(() => _player.On, "goes on");
        _player.End();
        await Until(() => _player.On && _player.Played.Last().Source == show.Segments[1].AudioFile, "the new part");
    }

    [Fact]
    public async Task AShow_SaysWhyItCantBeMade()
    {
        async Task<string> Why(ShowRequest r) => (await Assert.ThrowsAsync<ShowProblem>(() => _listening.Shows.CreateAsync(r, default))).Message;
        Assert.Contains("missing.pdf", await Why(new ShowRequest("", ["missing.pdf"])));
        Assert.Contains("work log", await Why(new ShowRequest("", [], ShowStyle.Week)));
        Assert.Contains("web search", await Why(new ShowRequest("cricket", [], ShowStyle.News)));
        Share("video", "Title\n(Only the page's title and description could be read: x)");
        Assert.Contains("title and description", await Why(new ShowRequest("", ["video"])));
    }

    [Fact]
    public async Task ATopic_IsLookedUp_AndTheWeek_ComesFromTheWorkLog()
    {
        var searched = new List<string>();
        _search = () => (q, _) => { searched.Add(q); return Task.FromResult<string?>("found: " + q); };
        await _listening.Shows.CreateAsync(new ShowRequest("cricket, chips", [], ShowStyle.News), default);
        Assert.Equal(["latest news cricket", "latest news chips"], searched);
        _work = ["Monday: priced phase two"];
        await _listening.Shows.CreateAsync(new ShowRequest("", [], ShowStyle.Week), default);
        Assert.Contains(_asked, a => a.Contains("priced phase two"));
    }

    [Fact]
    public async Task MakeShowTool_WorksInTheBackground_AndReportsEitherWay()
    {
        ListeningItem? ready = null;
        string? failed = null;
        var tool = new MakeShowTool(_listening.Shows, i => ready = i, w => failed = w);
        Assert.True(tool.Start(new ShowRequest("tea", [])));
        await Until(() => ready is not null && !tool.Making, "ready");
        Assert.True(tool.Start(new ShowRequest("", ["nope"])));
        await Until(() => failed is not null, "failed");
        Assert.Contains("nope", failed);
    }
}

public class AppFeaturesTests
{
    [Fact]
    public void EveryFeature_SaysWhatItDoes_AndWhatToSay()
    {
        Assert.All(AppFeatures.All, f => { Assert.NotEmpty(f.What); Assert.InRange(f.Say.Count, 2, 4); });
        Assert.All(AppFeatures.All, f => Assert.Null(f.Missing(p => p == ChatProviders.OpenRouter ? "k" : null)));
        Assert.All(AppFeatures.All, f => Assert.Null(f.Missing(p => p == ChatProviders.Gemini ? "k" : null)));
        Assert.All(AppFeatures.All, f => Assert.Contains("Gemini", f.Missing(_ => null)));
    }
}
