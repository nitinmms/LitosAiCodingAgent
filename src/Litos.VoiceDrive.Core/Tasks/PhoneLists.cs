using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Litos.VoiceDrive.Core.Tasks;

/// <summary>An item on one of the driver's lists, with at most one reminder.</summary>
public sealed record ListItem
{
    public int Id { get; init; }
    public string List { get; init; } = PhoneLists.DefaultList;
    public string Text { get; init; } = "";
    public bool Done { get; init; }
    public DateTimeOffset Added { get; init; }
    public Reminder? Reminder { get; init; }
}

/// <summary>An open item and its number on its list (1 is the oldest open item).</summary>
public sealed record NumberedItem(int Number, ListItem Item);

/// <summary>
/// The driver's notes, to-do lists and reminders, kept on the phone (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.3): the
/// same behaviour as the PC's lists (docs/ReadMe_VoiceDrive.md §13.11) — a default list plus named ones, items
/// matched by number or words, text kept exactly as spoken — with a reminder on any item. One JSON file, written
/// beside itself and moved over, so a crash never leaves half of it. Thread-safe: the drive, the alarm receiver and
/// the notification buttons all use the one instance.
/// </summary>
public sealed class PhoneLists
{
    public const string DefaultList = "notes";

    /// <summary>The most open items per list, and the most characters, the drive-start heads-up carries.</summary>
    public const int SummaryItemsPerList = 5;
    public const int MaxSummaryChars = 600;

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    readonly string _path;
    readonly TimeProvider _clock;
    readonly object _gate = new();
    readonly Store _store;

    sealed class Store
    {
        public int NextId { get; set; } = 1;
        public List<ListItem> Items { get; set; } = [];
    }

    public PhoneLists(string path, TimeProvider? clock = null)
    {
        _path = path;
        _clock = clock ?? TimeProvider.System;
        _store = Load(path);
    }

    /// <summary>Raised after any change, on the changing thread (the app re-arms its alarm).</summary>
    public event Action? Changed;

    public TimeZoneInfo Zone => _clock.LocalTimeZone;
    public DateTimeOffset Now => TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), Zone);

    /// <summary>A list's name from what the driver called it: "Shopping list" and "shopping" are both <c>shopping</c>; nothing is the default list.</summary>
    public static string ListName(string? spoken)
    {
        var name = (spoken ?? "").Trim().ToLowerInvariant();
        if (name.EndsWith(" list", StringComparison.Ordinal)) name = name[..^5];
        var clean = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
                clean.Append(c);
            else if (clean.Length > 0 && clean[^1] != '-')
                clean.Append('-');
        }
        var result = clean.ToString().Trim('-');
        return result.Length == 0 ? DefaultList : result;
    }

    /// <summary>The lists that have any item, by name.</summary>
    public IReadOnlyList<string> Lists()
    {
        lock (_gate) return [.. _store.Items.Select(i => i.List).Distinct().Order(StringComparer.Ordinal)];
    }

    /// <summary>A list's open items, numbered from 1, oldest first.</summary>
    public IReadOnlyList<NumberedItem> Open(string list)
    {
        lock (_gate) return OpenLocked(ListName(list));
    }

    public ListItem? Find(int id)
    {
        lock (_gate) return _store.Items.FirstOrDefault(i => i.Id == id);
    }

    public ListItem Add(string list, string text)
    {
        ListItem item;
        lock (_gate)
        {
            item = new ListItem { Id = _store.NextId++, List = ListName(list), Text = text.Trim(), Added = Now };
            _store.Items.Add(item);
            Save();
        }
        Changed?.Invoke();
        return item;
    }

    /// <summary>
    /// The outcome of naming an item: the item, or the open items that matched (none or several); and the list's open
    /// items afterwards, numbered afresh.
    /// </summary>
    public sealed record Change(ListItem? Item, IReadOnlyList<NumberedItem> Matches, IReadOnlyList<NumberedItem> Open);

    /// <summary>Ticks off the open item <paramref name="which"/> names (its number, or words from it); its reminder goes with it.</summary>
    public Change Done(string list, string which) => Apply(list, which, item => item with { Done = true, Reminder = null });

    /// <summary>Deletes the open item <paramref name="which"/> names.</summary>
    public Change Remove(string list, string which) => Apply(list, which, _ => null);

    /// <summary>Takes the reminder off the open item <paramref name="which"/> names; the item stays.</summary>
    public Change CancelReminder(string list, string which) => Apply(list, which, item => item with { Reminder = null });

    /// <summary>Sets (or replaces) the reminder on the open item <paramref name="which"/> names.</summary>
    public Change SetReminder(string list, string which, Reminder reminder) => Apply(list, which, item => item with { Reminder = reminder });

    /// <summary>Puts a reminder on <paramref name="text"/>: on the open item of exactly that text if there is one, else on a new item.</summary>
    public ListItem Remind(string list, string text, Reminder reminder)
    {
        ListItem item;
        lock (_gate)
        {
            var name = ListName(list);
            var same = _store.Items.FindIndex(i => !i.Done && i.List == name && string.Equals(i.Text, text.Trim(), StringComparison.OrdinalIgnoreCase));
            if (same >= 0) item = _store.Items[same] = _store.Items[same] with { Reminder = reminder };
            else
            {
                item = new ListItem { Id = _store.NextId++, List = name, Text = text.Trim(), Added = Now, Reminder = reminder };
                _store.Items.Add(item);
            }
            Save();
        }
        Changed?.Invoke();
        return item;
    }

    /// <summary>Every open item with a reminder, soonest first (those for the next drive last).</summary>
    public IReadOnlyList<ListItem> WithReminders()
    {
        lock (_gate)
            return [.. _store.Items.Where(i => !i.Done && i.Reminder is not null)
                .OrderBy(i => i.Reminder!.Due ?? DateTimeOffset.MaxValue).ThenBy(i => i.Id)];
    }

    /// <summary>The next time a reminder rings, for the alarm; null when none is waiting.</summary>
    public DateTimeOffset? NextDue()
    {
        lock (_gate) return _store.Items.Where(i => !i.Done && i.Reminder?.Due is not null).Select(i => i.Reminder!.Due).Min();
    }

    /// <summary>
    /// The reminders due by now, taken off for ringing: one that doesn't repeat is cleared (or, with no drive on, kept
    /// as missed for the next drive until it's answered), one that repeats moves to its next time.
    /// </summary>
    public IReadOnlyList<ListItem> TakeDue(bool driving)
    {
        var now = Now;
        var due = new List<ListItem>();
        lock (_gate)
        {
            for (var i = 0; i < _store.Items.Count; i++)
            {
                var item = _store.Items[i];
                if (item.Done || item.Reminder is not { Due: { } at } reminder || at > now) continue;
                due.Add(item);
                var next = ReminderTime.Next(reminder, now, Zone);
                _store.Items[i] = item with
                {
                    Reminder = next is null && driving ? null : reminder with { Due = next, Missed = !driving, Rang = now },
                };
            }
            if (due.Count > 0) Save();
        }
        if (due.Count > 0) Changed?.Invoke();
        return due;
    }

    /// <summary>
    /// What the start of a drive says: reminders set for "next time I drive" and those missed with no drive on. Each is
    /// cleared (a missed one that repeats keeps its next time).
    /// </summary>
    public IReadOnlyList<ListItem> TakeForDrive()
    {
        var taken = new List<ListItem>();
        lock (_gate)
        {
            for (var i = 0; i < _store.Items.Count; i++)
            {
                var item = _store.Items[i];
                if (item.Done || item.Reminder is not { } r || !(r.NextDrive || r.Missed)) continue;
                taken.Add(item);
                _store.Items[i] = item with { Reminder = r.NextDrive || r.Due is null ? null : r with { Missed = false } };
            }
            if (taken.Count > 0) Save();
        }
        if (taken.Count > 0) Changed?.Invoke();
        return taken;
    }

    /// <summary>The notification's Snooze: rings again after <paramref name="wait"/>. A repeating reminder keeps its pattern after that.</summary>
    public ListItem? Snooze(int id, TimeSpan wait) => Update(id, item => item.Done ? item : item with
    {
        Reminder = (item.Reminder ?? new Reminder()) with { Due = Now + wait, Missed = false, NextDrive = false },
    });

    /// <summary>The notification's Done: ticks the item off.</summary>
    public ListItem? MarkDone(int id) => Update(id, item => item with { Done = true, Reminder = null });

    /// <summary>The notification was seen (opened or dismissed): a missed reminder no longer waits for the next drive.</summary>
    public ListItem? Seen(int id) => Update(id, item => item.Reminder is { Missed: true } r
        ? item with { Reminder = r.Due is null && r.Repeat == ReminderRepeat.Once ? null : r with { Missed = false } }
        : item);

    /// <summary>The heads-up for the start of each conversation: each list's open items, a few per list, with any reminders; null when nothing is open.</summary>
    public string? OpenSummary()
    {
        var now = Now;
        var parts = new List<string>();
        lock (_gate)
            foreach (var list in _store.Items.Where(i => !i.Done).Select(i => i.List).Distinct().Order(StringComparer.Ordinal))
            {
                var open = OpenLocked(list);
                var shown = string.Join(", ", open.Take(SummaryItemsPerList).Select(n => Describe(n.Item, now)));
                var more = open.Count > SummaryItemsPerList ? $" and {open.Count - SummaryItemsPerList} more" : "";
                parts.Add($"{list} list ({open.Count} open): {shown}{more}");
            }
        if (parts.Count == 0) return null;
        var summary = "The driver's open notes and to-dos on this phone (mention them only if relevant): " + string.Join("; ", parts);
        return summary.Length <= MaxSummaryChars ? summary : summary[..MaxSummaryChars].TrimEnd() + "…";
    }

    /// <summary>"call the CA (reminder tomorrow at 6 pm)".</summary>
    public string Describe(ListItem item, DateTimeOffset now) =>
        item.Reminder is { } r && (r.Due is not null || r.NextDrive) ? $"{item.Text} (reminder {ReminderTime.Spoken(r, now, Zone)})" : item.Text;

    Change Apply(string list, string which, Func<ListItem, ListItem?> apply)
    {
        Change change;
        lock (_gate)
        {
            var name = ListName(list);
            var open = OpenLocked(name);
            var matches = Match(open, which);
            if (matches.Count != 1) return new Change(null, matches, open);
            var item = matches[0].Item;
            var index = _store.Items.FindIndex(i => i.Id == item.Id);
            if (apply(item) is { } changed) _store.Items[index] = changed;
            else _store.Items.RemoveAt(index);
            Save();
            change = new Change(item, matches, OpenLocked(name));
        }
        Changed?.Invoke();
        return change;
    }

    ListItem? Update(int id, Func<ListItem, ListItem> apply)
    {
        ListItem? result;
        lock (_gate)
        {
            var index = _store.Items.FindIndex(i => i.Id == id);
            if (index < 0) return null;
            result = _store.Items[index] = apply(_store.Items[index]);
            Save();
        }
        Changed?.Invoke();
        return result;
    }

    List<NumberedItem> OpenLocked(string list) =>
        [.. _store.Items.Where(i => !i.Done && i.List == list).Select((item, n) => new NumberedItem(n + 1, item))];

    /// <summary>The open items <paramref name="which"/> names: its number; else the item with exactly that text; else the items containing all its words.</summary>
    internal static IReadOnlyList<NumberedItem> Match(IReadOnlyList<NumberedItem> open, string which)
    {
        var wanted = which.Trim();
        if (int.TryParse(wanted, out var number)) return [.. open.Where(i => i.Number == number)];
        var exact = open.Where(i => string.Equals(i.Item.Text, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact;
        var words = wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return [];
        return [.. open.Where(i => words.All(w => i.Item.Text.Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    /// <summary>Everything on the lists, as saved, for the backup file.</summary>
    public string Snapshot()
    {
        lock (_gate) return JsonSerializer.Serialize(_store, Json);
    }

    /// <summary>Puts back the lists from a backup's <see cref="Snapshot"/>, replacing what is here.</summary>
    public void Restore(string snapshot)
    {
        var restored = JsonSerializer.Deserialize<Store>(snapshot, Json) ?? throw new JsonException("No lists in the backup.");
        lock (_gate)
        {
            _store.Items = restored.Items;
            _store.NextId = Math.Max(restored.NextId, restored.Items.Select(i => i.Id + 1).DefaultIfEmpty(1).Max());
            Save();
        }
        Changed?.Invoke();
    }

    static Store Load(string path)
    {
        if (!File.Exists(path)) return new Store();
        try
        {
            return JsonSerializer.Deserialize<Store>(File.ReadAllText(path), Json) ?? new Store();
        }
        catch (JsonException)
        {
            // Kept beside it rather than lost; the lists start again empty.
            File.Copy(path, path + ".unreadable", overwrite: true);
            return new Store();
        }
    }

    void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_store, Json), new UTF8Encoding(false));
        File.Move(temp, _path, overwrite: true);
    }
}
