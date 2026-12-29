using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent.Journal;

/// <summary>Days as the driver says them: today, yesterday, a weekday name (the latest one, today included) or YYYY-MM-DD.</summary>
public static class JournalDates
{
    public static DateOnly? Parse(string? spoken, DateOnly today)
    {
        var text = spoken?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text)) return null;
        if (text == "today") return today;
        if (text == "yesterday") return today.AddDays(-1);
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
        foreach (var day in Enum.GetValues<DayOfWeek>())
            if (text == day.ToString().ToLowerInvariant() || text == day.ToString()[..3].ToLowerInvariant() || text == "last " + day.ToString().ToLowerInvariant())
            {
                var back = ((int)today.DayOfWeek - (int)day + 7) % 7;
                if (text.StartsWith("last ", StringComparison.Ordinal) && back == 0) back = 7;
                return today.AddDays(-back);
            }
        return null;
    }

    public static string Long(DateOnly day) => day.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture);

    public static string Time(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();
}

/// <summary>
/// journal (docs/voice-drive-journal.md §4.1): the live voice's own tool for the driver's journal, answered on the
/// phone at once. The voice writes the entry, already tidied, into the call, so saving needs no Litos call and works
/// with every voice provider. Every call that carries journal words marks those lines of the drive private, so the
/// memory pass leaves them out (§6).
/// </summary>
/// <param name="position">The drive's journey and the last line said so far.</param>
public sealed class JournalTool(JournalStore store, Func<(string JourneyId, int LastSeq)> position)
{
    public const string Name = "journal";

    /// <summary>The most days <c>read</c> answers; more is a question for Litos.</summary>
    public const int MaxReadDays = 7;

    /// <summary>
    /// Lines after the call still counted as the entry's: the driver's words may reach the ledger just after the call,
    /// then the voice's "Saved". Privacy first: at worst one line too many is left out of memory.
    /// </summary>
    public const int TrailingLines = 2;

    public static readonly string[] SessionPrompts =
    [
        "How did today go?",
        "Anything from work: done, decided, or still open?",
        "What's on your mind for tomorrow?",
    ];

    public const string Guidance =
        "journal: the driver's spoken journal, a personal diary and work log kept on their phone. "
        + "\"Journal: …\", \"add to my diary …\", \"log for work …\" → call journal add at once, then just say \"Saved\", naming the diary or work log; don't read it back. "
        + "The text you send is the entry, tidied: first person, as the driver would write it; take out fillers (um, uh, like, you know), false starts and repeats; "
        + "keep their own words, meaning, names, numbers and feelings; keep the language they spoke (Hindi in Devanagari, mixed Hindi-English stays mixed); "
        + "add nothing, judge nothing, don't summarise. kind: work for work (done, decided, meetings, still open), diary for personal, both for both. "
        + "\"Let's journal\" / \"time for my journal\" → journal begin, then do what it says. \"Read me yesterday's journal\" → journal read. "
        + "A question needing several days or searching by meaning (\"what did I decide about X?\", \"how was my week?\") → ask_litos. "
        + "\"Change / delete that last entry\" → journal edit_last / delete_last. Never comment on, judge or give advice about what they journal unless they ask.";

    readonly object _gate = new();
    long? _session;

    /// <summary>Whether a guided session is under way and not yet saved.</summary>
    public bool SessionOpen
    {
        get { lock (_gate) return _session is not null; }
    }

    public LocalTool Tool() => new(Name,
        "The driver's journal (personal diary and work log), kept on the phone: add an entry, begin a guided session, read a day, find by words, change or delete the last entry, or cancel a session.",
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("add", "begin", "read", "find", "edit_last", "delete_last", "cancel") },
                ["text"] = new JsonObject { ["type"] = "string", ["description"] = "For add and edit_last: the entry, tidied (fillers, false starts and repeats out; their words, meaning and language kept; nothing added)." },
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(JournalKind.Diary, JournalKind.Work, JournalKind.Both), ["description"] = "For add: diary (personal), work, or both. For read and find: only that kind." },
                ["day"] = new JsonObject { ["type"] = "string", ["description"] = "For read: today, yesterday, a weekday name such as monday, or YYYY-MM-DD." },
                ["from"] = new JsonObject { ["type"] = "string", ["description"] = "For read: the first day of a range (same forms as day)." },
                ["to"] = new JsonObject { ["type"] = "string", ["description"] = "For read: the last day of a range." },
                ["words"] = new JsonObject { ["type"] = "string", ["description"] = "For find: words in the entries." },
                ["confirm"] = new JsonObject { ["type"] = "boolean", ["description"] = "For delete_last: the driver confirmed." },
            },
            ["required"] = new JsonArray("action"),
        },
        Guidance,
        Run);

    public string Run(string json)
    {
        JsonElement args;
        try
        {
            args = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json).RootElement;
        }
        catch (JsonException)
        {
            return "The arguments weren't valid JSON.";
        }
        try
        {
            lock (_gate)
                return Str(args, "action")?.ToLowerInvariant() switch
                {
                    "add" => Add(Str(args, "text"), Str(args, "kind")),
                    "begin" => Begin(),
                    "read" => ReadDays(Str(args, "day"), Str(args, "from"), Str(args, "to"), Kind(args)),
                    "find" => FindWords(Str(args, "words"), Kind(args)),
                    "edit_last" => EditLast(Str(args, "text")),
                    "delete_last" => DeleteLast(Bool(args, "confirm")),
                    "cancel" => Cancel(),
                    _ => "'action' must be add, begin, read, find, edit_last, delete_last or cancel.",
                };
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or ObjectDisposedException)
        {
            return "The journal couldn't be reached just now. Tell the driver it wasn't saved and to try again in a moment.";
        }
    }

    string Add(string? text, string? kind)
    {
        if (string.IsNullOrWhiteSpace(text)) return "'text' is required: the entry, tidied.";
        var (journey, last) = position();
        if (_session is { } session) store.ClosePrivate(session, last + TrailingLines);
        else store.MarkPrivate(journey, last, last + TrailingLines);
        _session = null;
        var entry = store.Add(text, kind, journey);
        return $"Saved to their {JournalKind.Spoken(entry.Kind)}. Say so in a few words; don't read it back.";
    }

    string Begin()
    {
        var (journey, last) = position();
        _session ??= store.MarkPrivate(journey, last, null);
        var prompts = new StringBuilder();
        for (var i = 0; i < SessionPrompts.Length; i++) prompts.Append($"{i + 1}) \"{SessionPrompts[i]}\" ");
        return "A journal session has started. Ask these one at a time, waiting for each answer: " + prompts
            + "Short answers are fine; \"skip\" moves on; \"that's it\" ends early. Don't advise, judge or ask follow-ups, except one gentle \"anything else?\" at the end. "
            + "Then call journal add once, with all their answers tidied into one entry, each answer its own short paragraph, kind both (diary if nothing was about work). "
            + "If they ask for something else midway, help, then offer once to carry on with the journal. If they want to stop without saving, call journal cancel.";
    }

    string Cancel()
    {
        if (_session is not { } session) return "No journal session is under way.";
        store.ClosePrivate(session, position().LastSeq + TrailingLines);
        _session = null;
        return "The journal session was dropped, nothing saved. Say so in a few words.";
    }

    string ReadDays(string? day, string? fromText, string? toText, string? kind)
    {
        var today = store.Today;
        DateOnly from, to;
        if (day is not null)
        {
            from = to = JournalDates.Parse(day, today) ?? default;
            if (from == default) return "day must be today, yesterday, a weekday name or YYYY-MM-DD.";
        }
        else
        {
            var f = JournalDates.Parse(fromText, today);
            var t = JournalDates.Parse(toText, today);
            if (f is null && t is null) (f, t) = (today, today);
            from = f ?? t!.Value;
            to = t ?? today;
            if (to < from) (from, to) = (to, from);
        }
        if (to.DayNumber - from.DayNumber + 1 > MaxReadDays)
            return $"That's more than {MaxReadDays} days: hand it to ask_litos, which can search and sum up the journal.";
        var entries = store.Between(from, to, kind);
        if (entries.Count == 0)
            return from == to ? $"Nothing in the journal for {JournalDates.Long(from)}. Say so." : $"Nothing in the journal from {JournalDates.Long(from)} to {JournalDates.Long(to)}. Say so.";
        return Listing(entries) + "\nRead these out as they are. If there are many, read the first three and ask whether to go on.";
    }

    string FindWords(string? words, string? kind)
    {
        if (string.IsNullOrWhiteSpace(words)) return "'words' is required.";
        var found = store.Find(words, 10, kind);
        return found.Count == 0
            ? "No entries contain those words. Searching by meaning needs ask_litos: offer that."
            : Listing([.. found.OrderBy(e => e.At)]) + "\nThese are word matches only; ask_litos can also search by meaning.";
    }

    string EditLast(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "'text' is required: the whole entry as it should now read, tidied.";
        var (journey, last) = position();
        if (store.LastIn(journey) is not { } entry) return "No entry was made in this drive. Older entries are changed on the Journal screen in the app: say so.";
        store.MarkPrivate(journey, last, last + TrailingLines);
        store.Edit(entry.Id, text);
        return "The last entry was changed. Say so in a few words.";
    }

    string DeleteLast(bool confirm)
    {
        var (journey, _) = position();
        if (store.LastIn(journey) is not { } entry) return "No entry was made in this drive. Older entries are deleted on the Journal screen in the app: say so.";
        if (!confirm) return $"Ask the driver to confirm deleting the last entry (\"{Short(entry.Text)}\"), then call delete_last with confirm true.";
        store.Delete(entry.Id);
        return "The last entry was deleted for good. Say so in a few words.";
    }

    /// <summary>Entries grouped by day, each with its time and kind.</summary>
    string Listing(IReadOnlyList<JournalEntry> entries)
    {
        var text = new StringBuilder();
        foreach (var day in entries.GroupBy(e => e.Day))
        {
            text.AppendLine(JournalDates.Long(day.Key) + ":");
            foreach (var e in day) text.AppendLine($"{JournalDates.Time(e.At, store.Zone)}, {JournalKind.Spoken(e.Kind)}: {e.Text}");
        }
        return text.ToString().TrimEnd();
    }

    static string? Kind(JsonElement args) => Str(args, "kind") is { } k ? JournalKind.Of(k) : null;

    static string Short(string text) => text.Length <= 80 ? text : text[..80] + "…";

    static string? Str(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    static bool Bool(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b));
}
