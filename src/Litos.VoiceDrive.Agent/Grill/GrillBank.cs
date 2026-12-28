using System.Text.Json;

namespace Litos.VoiceDrive.Agent.Grill;

/// <summary>What is being grilled (docs/voice-drive-grillme.md §1).</summary>
public static class GrillKind
{
    public const string Deck = "deck", Opinion = "opinion", Plan = "plan", Interview = "interview";

    public static bool Known(string? kind) => kind is Deck or Opinion or Plan or Interview;
}

/// <summary>Where a grilling is: prepared but not begun, being asked, paused, or over.</summary>
public static class GrillStatus
{
    public const string Ready = "ready", Active = "active", Paused = "paused", Ended = "ended";
}

/// <summary>The voice's verdict on an answer.</summary>
public static class GrillVerdict
{
    public const string Strong = "strong", Partial = "partial", Weak = "weak", Skipped = "skipped";

    public static readonly string[] All = [Strong, Partial, Weak, Skipped];
}

/// <summary>How hard the voice pushes. "Hostile" is left out of the car on purpose (§7).</summary>
public static class GrillTone
{
    public const string Gentle = "gentle", Realistic = "realistic", Tough = "tough";

    public static string Easier(string tone) => tone == Tough ? Realistic : Gentle;

    public static string Harder(string tone) => tone == Gentle ? Realistic : Tough;
}

public sealed class GrillQuestion
{
    public int Id { get; set; }

    /// <summary>The slide or page it is about (decks only).</summary>
    public int? Slide { get; set; }

    public string Kind { get; set; } = "";
    public string Question { get; set; } = "";
    public string GoodAnswer { get; set; } = "";
    public string FollowUp { get; set; } = "";

    /// <summary>"fact" or "value", for opinions (§4.6).</summary>
    public string? FactOrValue { get; set; }

    public List<int> EvidenceIds { get; set; } = [];

    /// <summary>Found by the phone's own sum checks, not by the model (§4.2).</summary>
    public bool Checked { get; set; }

    public string? Verdict { get; set; }

    /// <summary>A few words on what the driver said, from the voice.</summary>
    public string? Said { get; set; }
}

/// <summary>A piece of evidence the search found, for or against (§4.6, §4.7).</summary>
public sealed class GrillEvidence
{
    public int Id { get; set; }
    public string Finding { get; set; } = "";
    public string Source { get; set; } = "";
    public string? Year { get; set; }

    /// <summary>How strong it is, in a few words: "a large trial", "one company's experience".</summary>
    public string Strength { get; set; } = "";

    /// <summary>"for" or "against" the driver's view or plan.</summary>
    public string Side { get; set; } = "";
}

/// <summary>The conversation lines a stretch of grilling covers: those after <see cref="FromSeq"/>, through <see cref="ToSeq"/>.</summary>
public sealed class GrillRange
{
    public string JourneyId { get; set; } = "";
    public int FromSeq { get; set; } = -1;
    public int? ToSeq { get; set; }
}

/// <summary>One grilling, kept in litos/grill/{id}.json (§5).</summary>
public sealed class GrillState
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Kind { get; set; } = GrillKind.Deck;

    /// <summary>The file's name, a short title for an opinion or a plan, or the role for an interview.</summary>
    public string Subject { get; set; } = "";

    public string? SharedFileId { get; set; }

    /// <summary>Who the questioner plays: the deck's audience, or the interviewer ("the hiring manager at Acme").</summary>
    public string Audience { get; set; } = "";

    public string Tone { get; set; } = GrillTone.Realistic;
    public string Status { get; set; } = GrillStatus.Ready;
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Updated { get; set; }

    /// <summary>The index of the question being asked.</summary>
    public int Current { get; set; }

    public int Drifts { get; set; }

    /// <summary>Whether the voice has been told to offer a pause after drifting: only once (§4.3).</summary>
    public bool PauseOffered { get; set; }

    /// <summary>The driver's view (claim and reasons) or plan, as they confirmed it; null for a deck.</summary>
    public string? View { get; set; }

    /// <summary>For a plan: money, timeline, people, and what memory knew. For an interview: the files used and what memory knew.</summary>
    public string? Facts { get; set; }

    /// <summary>"Only argue the facts" (§4.6).</summary>
    public bool FactsOnly { get; set; }

    /// <summary>No evidence was looked up (no search key, or no signal), so the report says so.</summary>
    public bool NoEvidence { get; set; }

    /// <summary>Things the report must mention: slides left out, pictures whose numbers couldn't be read.</summary>
    public List<string> Notes { get; set; } = [];

    public List<GrillEvidence> Evidence { get; set; } = [];
    public List<GrillQuestion> Questions { get; set; } = [];
    public List<GrillRange> Ranges { get; set; } = [];

    /// <summary>For a retry round: the grilling its questions came from (§4.5).</summary>
    public string? RetryOf { get; set; }

    /// <summary>The journey whose drive start offered a retry round, so it is offered once, never more.</summary>
    public string? RetryOfferedIn { get; set; }

    public GrillQuestion? Question => Current >= 0 && Current < Questions.Count ? Questions[Current] : null;

    public bool IsLive => Status is GrillStatus.Active or GrillStatus.Paused;

    public IEnumerable<GrillQuestion> ToRetry => Questions.Where(q => q.Verdict is GrillVerdict.Weak or GrillVerdict.Partial);

    /// <summary>"3 strong, 2 partial, 1 weak".</summary>
    public string Tally()
    {
        var counts = GrillVerdict.All.Select(v => (v, n: Questions.Count(q => q.Verdict == v))).Where(c => c.n > 0).Select(c => $"{c.n} {c.v}").ToList();
        return counts.Count == 0 ? "none answered yet" : string.Join(", ", counts);
    }

    /// <summary>How the driver hears it named: "the Q4 review deck", "your view on four-day weeks", "your plan to open a bakery".</summary>
    public string Spoken => Kind switch
    {
        GrillKind.Opinion => $"your view on {Subject}",
        GrillKind.Plan => $"your plan: {Subject}",
        GrillKind.Interview => $"the interview for {Subject}",
        _ => $"\"{Subject}\"",
    };
}

/// <summary>The grillings on the phone: one file each, in the app's data folder (and its backups); ended ones go after 30 days.</summary>
public sealed class GrillStore
{
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    readonly string _folder;
    readonly TimeProvider _clock;
    readonly object _gate = new();

    public GrillStore(string folder, TimeProvider? clock = null)
    {
        _folder = folder;
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(folder);
        Prune();
    }

    public string Folder => _folder;

    public DateTimeOffset Now => _clock.GetUtcNow();

    public void Save(GrillState state)
    {
        lock (_gate)
        {
            state.Updated = Now;
            if (state.Created == default) state.Created = state.Updated;
            var path = PathOf(state.Id);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(state, Json));
            File.Move(path + ".tmp", path, overwrite: true);
        }
    }

    public GrillState? Load(string id)
    {
        lock (_gate) return Read(PathOf(id));
    }

    public void Delete(string id)
    {
        lock (_gate) File.Delete(PathOf(id));
    }

    public IReadOnlyList<GrillState> All()
    {
        lock (_gate)
            return [.. Directory.EnumerateFiles(_folder, "*.json").Select(Read).OfType<GrillState>().OrderByDescending(s => s.Updated)];
    }

    /// <summary>The grilling being asked or paused, if any: one at a time (§4.3).</summary>
    public GrillState? Live() => All().FirstOrDefault(s => s.IsLive);

    /// <summary>The newest grilling prepared and not yet begun.</summary>
    public GrillState? Ready() => All().FirstOrDefault(s => s.Status == GrillStatus.Ready);

    /// <summary>The newest ended grilling with weak or partial answers to try again.</summary>
    public GrillState? ToRetry() => All().FirstOrDefault(s => s.Status == GrillStatus.Ended && s.ToRetry.Any());

    /// <summary>
    /// What the voice should know at the start of a drive (§4.5): a paused grilling, every time; a retry round, offered
    /// at one drive only.
    /// </summary>
    public string? DriveStartLine(string journeyId)
    {
        if (Live() is { } live)
            return $"A paused grilling on {live.Spoken}, at question {live.Current + 1} of {live.Questions.Count}: if the driver wants to carry on, call grill resume.";
        if (ToRetry() is not { } done || (done.RetryOfferedIn is { } offered && offered != journeyId)) return null;
        if (done.RetryOfferedIn is null)
        {
            done.RetryOfferedIn = journeyId;
            Save(done);
        }
        return $"A grilling on {done.Spoken}: {Plural(done.ToRetry.Count(), "question")} to retry. You may offer another round on them once, at a natural moment, never more; if they want it, call grill retry.";
    }

    internal static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    void Prune()
    {
        foreach (var state in All())
            if (state.Status is GrillStatus.Ended or GrillStatus.Ready && Now - state.Updated > KeptFor) File.Delete(PathOf(state.Id));
    }

    string PathOf(string id) => Path.Combine(_folder, string.Concat(id.Where(char.IsLetterOrDigit)) + ".json");

    static GrillState? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<GrillState>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }
}
