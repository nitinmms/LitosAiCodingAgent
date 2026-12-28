using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Core.Tasks;

/// <summary>
/// The live model's <c>notes</c> and <c>remind</c> functions over the phone's lists (docs/ReadMe_VoiceDrive_PhoneFirst.md
/// §4.3). Answered on the phone, so they work with no PC. The model passes times in the driver's terms; the code does
/// the date maths and answers with the exact time, which the model reads back.
/// </summary>
public static class PhoneTaskTools
{
    public const string Notes = "notes";
    public const string Remind = "remind";

    /// <summary>How long Snooze waits, and a spoken "later" with no time.</summary>
    public static readonly TimeSpan DefaultSnooze = TimeSpan.FromMinutes(10);

    /// <summary>Both functions, with the guidance carrying the phone's date and time now (made at each wake).</summary>
    public static IReadOnlyList<LocalTool> Create(PhoneLists lists)
    {
        var now = lists.Now;
        var guidance =
            "The driver's notes, to-do lists and reminders are kept on this phone: use notes to add, read, tick off or remove "
            + "items (\"note: call the CA\", \"add milk to my shopping list\", \"what's on my list?\"), and remind to set, list or "
            + "cancel reminders (\"remind me to call the CA at 6\", \"remind me every weekday at 8 to take my tablet\", \"remind me "
            + "next time I drive\"). Save items in the driver's own words, language and script. For remind, pass the time as the "
            + "driver said it in the fields, never work out a date yourself: the result gives the exact time, so read that back in "
            + "a few words. If the driver gives no time at all, ask when. When you tell the driver a reminder that's due and they "
            + "say it's done, tick it off with notes; if they say later, call remind with in_minutes (10 if they give no time). "
            + $"It is now {now.ToString("dddd d MMMM yyyy, h:mm tt", CultureInfo.InvariantCulture)} on the driver's phone.";
        return
        [
            new LocalTool(Notes, NotesDescription, NotesParameters(), guidance, args => RunNotes(lists, args)),
            new LocalTool(Remind, RemindDescription, RemindParameters(), "", args => RunRemind(lists, args)),
        ];
    }

    const string NotesDescription =
        "The driver's notes and to-do lists, kept on this phone. Actions: add (save an item), list (read a list's open items, "
        + "numbered, with any reminders), done (tick an item off), remove (delete an item), lists (which lists exist). Leave "
        + "'list' out for the default notes list; name it (\"shopping\") for any other, which is created on first use. For done "
        + "and remove, 'item' is the item's number from list, or a few words from it; numbers change after each done or remove, "
        + "so use the numbers its reply gives.";

    const string RemindDescription =
        "Reminders on the driver's list items, rung by this phone at the time. Actions: set (default), list, cancel. For set, "
        + "give 'text' for something new (\"call the CA\"; it's added to the list too) or 'item' for an item already on a list, "
        + "and the time in the driver's terms: 'time' (24-hour HH:mm) and/or 'part_of_day', with 'day' if not the next time "
        + "it comes round; or 'in_minutes'; or next_drive. 'repeat' for daily, weekdays or weekly ('days' for weekly). The "
        + "result says the exact time: read it back.";

    static JsonObject NotesParameters() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("add", "list", "done", "remove", "lists") },
            ["list"] = new JsonObject { ["type"] = "string", ["description"] = "The list's name, such as \"shopping\" or \"work\"; leave out for the default notes list." },
            ["text"] = new JsonObject { ["type"] = "string", ["description"] = "For add: the item, as the driver said it." },
            ["item"] = new JsonObject { ["type"] = "string", ["description"] = "For done and remove: the item's number from list, or a few words from it." },
        },
        ["required"] = new JsonArray("action"),
    };

    static JsonObject RemindParameters() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("set", "list", "cancel") },
            ["text"] = new JsonObject { ["type"] = "string", ["description"] = "For set: what to remind about, as the driver said it, when it isn't on a list yet." },
            ["item"] = new JsonObject { ["type"] = "string", ["description"] = "For set and cancel: an item already on a list, by its number or a few words from it." },
            ["list"] = new JsonObject { ["type"] = "string", ["description"] = "The item's list; leave out for the default notes list." },
            ["time"] = new JsonObject { ["type"] = "string", ["description"] = "Time of day, 24-hour HH:mm, e.g. 18:00." },
            ["part_of_day"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("morning", "afternoon", "evening", "night"), ["description"] = "When the driver gave only a part of the day." },
            ["day"] = new JsonObject { ["type"] = "string", ["description"] = "today, tomorrow, a weekday name such as monday, or a date as YYYY-MM-DD. Leave out for the next time it comes round." },
            ["in_minutes"] = new JsonObject { ["type"] = "integer", ["description"] = "For \"in 20 minutes\" or a snooze." },
            ["repeat"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("once", "daily", "weekdays", "weekly") },
            ["days"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "For weekly: weekday names, e.g. [\"monday\", \"thursday\"]." },
            ["next_drive"] = new JsonObject { ["type"] = "boolean", ["description"] = "True for \"next time I drive\"." },
        },
    };

    /// <summary>Runs <c>notes</c>; the result is for the model.</summary>
    public static string RunNotes(PhoneLists lists, string arguments)
    {
        var args = Parse(arguments);
        var list = PhoneLists.ListName(Str(args, "list"));
        switch (Str(args, "action")?.Trim().ToLowerInvariant())
        {
            case "add":
                var text = OneLine(Str(args, "text"));
                if (text.Length == 0) return "'text' is required for add.";
                lists.Add(list, text);
                return $"Added to the {list} list: {text}";

            case "list":
                var open = lists.Open(list);
                var now = lists.Now;
                return open.Count == 0
                    ? $"The {list} list has nothing open."
                    : $"The {list} list has {open.Count} open: " + string.Join("; ", open.Select(n => $"{n.Number}. {lists.Describe(n.Item, now)}")) + ".";

            case "done":
                return Changed(list, Str(args, "item"), w => lists.Done(list, w), "Ticked off");

            case "remove":
                return Changed(list, Str(args, "item"), w => lists.Remove(list, w), "Removed");

            case "lists":
                var names = lists.Lists();
                return names.Count == 0 ? "There are no lists yet." : "Lists: " + string.Join(", ", names) + ".";

            default:
                return "'action' must be add, list, done, remove or lists.";
        }
    }

    /// <summary>Runs <c>remind</c>; the result is for the model.</summary>
    public static string RunRemind(PhoneLists lists, string arguments)
    {
        var args = Parse(arguments);
        var list = PhoneLists.ListName(Str(args, "list"));
        var now = lists.Now;
        switch (Str(args, "action")?.Trim().ToLowerInvariant() ?? "set")
        {
            case "list":
                var set = lists.WithReminders();
                return set.Count == 0 ? "No reminders are set."
                    : "Reminders: " + string.Join("; ", set.Select(i => $"{i.Text}, {ReminderTime.Spoken(i.Reminder!, now, lists.Zone)}")) + ".";

            case "cancel":
                var which = Str(args, "item")?.Trim() ?? OneLine(Str(args, "text"));
                if (which.Length == 0) return "'item' is required for cancel: which item's reminder.";
                var cancelled = lists.CancelReminder(list, which);
                return cancelled.Item is { } c ? $"Reminder cancelled for: {c.Text}. The item stays on the {list} list." : NotFound(list, which, cancelled);

            case "set":
                var request = new ReminderRequest(
                    Day: Str(args, "day"), Time: Str(args, "time"), PartOfDay: Str(args, "part_of_day"), InMinutes: Int(args, "in_minutes"),
                    Repeat: Str(args, "repeat"), Days: Strs(args, "days"), NextDrive: Bool(args, "next_drive"));
                var (reminder, problem) = ReminderTime.Resolve(request, now, lists.Zone);
                if (reminder is null) return problem!;
                var item = Str(args, "item")?.Trim();
                var text = OneLine(Str(args, "text"));
                ListItem target;
                if (!string.IsNullOrEmpty(item))
                {
                    var change = lists.SetReminder(list, item, reminder);
                    if (change.Item is null)
                    {
                        if (text.Length == 0) return NotFound(list, item, change);
                        target = lists.Remind(list, text, reminder);
                    }
                    else target = change.Item;
                }
                else if (text.Length > 0) target = lists.Remind(list, text, reminder);
                else return "Give 'text' (what to remind about) or 'item' (an item already on a list).";
                var part = Str(args, "time") is null && Str(args, "part_of_day") is { } p && ReminderTime.PartsOfDay.TryGetValue(p, out var at)
                    ? $" ({p} is taken as {Clock(at)}; the driver can change it.)" : "";
                return $"Reminder set: {target.Text}, {ReminderTime.Spoken(reminder, now, lists.Zone)}.{part} Read the time back to the driver.";

            default:
                return "'action' must be set, list or cancel.";
        }
    }

    static string Changed(string list, string? which, Func<string, PhoneLists.Change> change, string verb)
    {
        which = which?.Trim();
        if (string.IsNullOrEmpty(which)) return "'item' is required: the item's number from list, or a few words from it.";
        var result = change(which);
        if (result.Item is { } item)
            return $"{verb} on the {list} list: {item.Text}. " + (result.Open.Count == 0
                ? "Nothing is left open."
                : "Open now, renumbered: " + string.Join("; ", result.Open.Select(i => $"{i.Number}. {i.Item.Text}")) + ".");
        return NotFound(list, which, result);
    }

    static string NotFound(string list, string which, PhoneLists.Change result) => result.Matches.Count == 0
        ? $"Nothing open on the {list} list matches \"{which}\". Use notes list to see what's there."
        : $"Several items on the {list} list match \"{which}\": " + string.Join("; ", result.Matches.Select(i => $"{i.Number}. {i.Item.Text}"))
          + ". Call it again with the right one's number.";

    static string Clock(TimeOnly t) => t.ToString(t.Minute == 0 ? "h tt" : "h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();

    /// <summary>The item on one line, without a checklist prefix the model may have added ("- [ ] milk" → "milk").</summary>
    static string OneLine(string? text) =>
        Regex.Replace(Regex.Replace(text ?? "", @"\s+", " ").Trim(), @"^([-*]\s*)?(\[[ xX]\]\s*)?", "").Trim();

    static JsonElement Parse(string arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : default;
        }
        catch (JsonException)
        {
            return default;
        }
    }

    static bool Has(JsonElement args, string name, out JsonElement value)
    {
        value = default;
        return args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;
    }

    static string? Str(JsonElement args, string name) =>
        Has(args, name, out var v) ? v.ValueKind == JsonValueKind.String ? NullIfEmpty(v.GetString()) : NullIfEmpty(v.ToString()) : null;

    static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    static int? Int(JsonElement args, string name) => Has(args, name, out var v)
        ? v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? (int)Math.Round(d)
        : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var i) ? i : null
        : null;

    static bool Bool(JsonElement args, string name) => Has(args, name, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b));

    static IReadOnlyList<string>? Strs(JsonElement args, string name) => Has(args, name, out var v)
        ? v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(e => e.ToString())]
        : v.ValueKind == JsonValueKind.String ? [.. v.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
        : null
        : null;
}
