using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Litos.Agent.Tools;

namespace Litos.Api.Channels.Voice;

/// <summary>One item of a notes list. <see cref="Number"/> counts the list's open items in file order (0 for a done one).</summary>
public sealed record VoiceNoteItem(int Number, string Text, bool Done);

/// <summary>
/// Notes and to-do lists the driver keeps by voice (docs/ReadMe_VoiceDrive.md §13.11): one markdown checklist per list in
/// the workspace's voice-notes folder (<c>notes.md</c> is the default list), so the user can also open and edit them on
/// the PC. Items are <c>- [ ] text</c> lines; ticking one off makes it <c>- [x]</c>. Every other line (a heading, the
/// user's own text) is kept as it is. Text is stored exactly as given, so Hindi stays in Devanagari.
/// </summary>
public sealed class VoiceNotes(string workspaceRoot)
{
    public const string FolderName = "voice-notes";
    public const string DefaultList = "notes";

    /// <summary>The most open items per list, and the most characters, the drive-start heads-up carries.</summary>
    public const int SummaryItemsPerList = 5;
    public const int MaxSummaryChars = 500;

    private static readonly Regex ItemLine = new(@"^\s*[-*]\s+\[(?<mark>[ xX])\]\s?(?<text>.*)$", RegexOptions.Compiled);
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string Folder => Path.Combine(workspaceRoot, FolderName);

    /// <summary>
    /// A list's file name from what the driver called it: "Shopping list" and "shopping" are both <c>shopping</c>;
    /// nothing, or only punctuation, is the default list. Letters of any script are kept.
    /// </summary>
    public static string ListName(string? spoken)
    {
        var name = (spoken ?? "").Trim().ToLowerInvariant();
        if (name.EndsWith(" list", StringComparison.Ordinal)) name = name[..^5];
        var clean = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark)
                clean.Append(c);
            else if (clean.Length > 0 && clean[^1] != '-')
                clean.Append('-');
        }
        var result = clean.ToString().Trim('-');
        return result.Length == 0 ? DefaultList : result;
    }

    /// <summary>The lists that have a file, by name.</summary>
    public IReadOnlyList<string> Lists() =>
        Directory.Exists(Folder)
            ? [.. Directory.EnumerateFiles(Folder, "*.md").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order(StringComparer.Ordinal)]
            : [];

    public async Task<IReadOnlyList<VoiceNoteItem>> ItemsAsync(string list, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { return Parse(await ReadLinesAsync(list, ct)).Items; }
        finally { _lock.Release(); }
    }

    public async Task AddAsync(string list, string text, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var lines = await ReadLinesAsync(list, ct);
            if (lines.Count == 0) lines.AddRange([$"# {Title(list)}", ""]);
            lines.Add($"- [ ] {text}");
            await WriteLinesAsync(list, lines, ct);
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// The outcome of ticking off or removing an item: the item, or the open items that matched (none or several); and the
    /// open items afterwards, numbered afresh, since a change moves the numbers of every item after it.
    /// </summary>
    public sealed record Change(VoiceNoteItem? Item, IReadOnlyList<VoiceNoteItem> Matches, IReadOnlyList<VoiceNoteItem> Open);

    /// <summary>Ticks off the open item <paramref name="which"/> names (its number, or words from it).</summary>
    public Task<Change> DoneAsync(string list, string which, CancellationToken ct = default) =>
        ChangeAsync(list, which, (lines, line, item) => lines[line] = $"- [x] {item.Text}", ct);

    /// <summary>Deletes the open item <paramref name="which"/> names (its number, or words from it).</summary>
    public Task<Change> RemoveAsync(string list, string which, CancellationToken ct = default) =>
        ChangeAsync(list, which, (lines, line, _) => lines.RemoveAt(line), ct);

    /// <summary>
    /// The heads-up for the start of a drive: each list's open items, a few per list, or null when nothing is open.
    /// </summary>
    public async Task<string?> OpenSummaryAsync(CancellationToken ct = default)
    {
        var parts = new List<string>();
        foreach (var list in Lists())
        {
            var open = (await ItemsAsync(list, ct)).Where(i => !i.Done).ToList();
            if (open.Count == 0) continue;
            var shown = string.Join(", ", open.Take(SummaryItemsPerList).Select(i => i.Text));
            var more = open.Count > SummaryItemsPerList ? $" and {open.Count - SummaryItemsPerList} more" : "";
            parts.Add($"{list} list ({open.Count} open): {shown}{more}");
        }
        if (parts.Count == 0) return null;
        var summary = "The driver's open notes and to-dos (mention them only if relevant): " + string.Join("; ", parts); // no full stop: the phone's profile note adds one
        return summary.Length <= MaxSummaryChars ? summary : summary[..MaxSummaryChars].TrimEnd() + "…";
    }

    private async Task<Change> ChangeAsync(string list, string which, Action<List<string>, int, VoiceNoteItem> apply, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var lines = await ReadLinesAsync(list, ct);
            var (items, lineOf) = Parse(lines);
            var open = items.Where(i => !i.Done).ToList();
            var matches = Find(open, which);
            if (matches.Count != 1) return new Change(null, matches, open);
            apply(lines, lineOf[matches[0]], matches[0]);
            await WriteLinesAsync(list, lines, ct);
            return new Change(matches[0], matches, [.. Parse(lines).Items.Where(i => !i.Done)]);
        }
        finally { _lock.Release(); }
    }

    /// <summary>The open items <paramref name="which"/> names: its number; else the item with exactly that text; else the items containing all its words.</summary>
    internal static IReadOnlyList<VoiceNoteItem> Find(IReadOnlyList<VoiceNoteItem> open, string which)
    {
        var wanted = which.Trim();
        if (int.TryParse(wanted, out var number))
            return [.. open.Where(i => i.Number == number)];
        var exact = open.Where(i => string.Equals(i.Text, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact;
        var words = wanted.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return [];
        return [.. open.Where(i => words.All(w => i.Text.Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    private static (List<VoiceNoteItem> Items, Dictionary<VoiceNoteItem, int> LineOf) Parse(List<string> lines)
    {
        var items = new List<VoiceNoteItem>();
        var lineOf = new Dictionary<VoiceNoteItem, int>(ReferenceEqualityComparer.Instance);
        var open = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var m = ItemLine.Match(lines[i]);
            if (!m.Success) continue;
            var done = m.Groups["mark"].Value != " ";
            var item = new VoiceNoteItem(done ? 0 : ++open, m.Groups["text"].Value.Trim(), done);
            items.Add(item);
            lineOf[item] = i;
        }
        return (items, lineOf);
    }

    private string PathOf(string list) => Path.Combine(Folder, ListName(list) + ".md");

    private static string Title(string list)
    {
        var name = ListName(list).Replace('-', ' ');
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    private async Task<List<string>> ReadLinesAsync(string list, CancellationToken ct)
    {
        var path = PathOf(list);
        return File.Exists(path) ? [.. await File.ReadAllLinesAsync(path, ct)] : [];
    }

    /// <summary>Written beside the list, then moved over it, so a crash mid-write never leaves half a list.</summary>
    private async Task WriteLinesAsync(string list, List<string> lines, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        var path = PathOf(list);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, string.Join("\n", lines) + "\n", new UTF8Encoding(false), ct);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
/// The <c>notes</c> tool: add to, read, tick off and remove items on the user's notes and to-do lists. It only ever
/// touches the voice-notes folder, so it doesn't ask the approval gate; it works in every channel, not only the car.
/// </summary>
public sealed class VoiceNotesTool(VoiceNotes notes) : ITool
{
    public const string ToolName = "notes";

    public string Name => ToolName;

    public string Description =>
        "The user's notes and to-do lists (\"note: call the CA\", \"add milk to my shopping list\", \"what's on my list?\", "
        + "\"done with the CA call\"). Actions: add (save an item), list (read a list's open items, numbered), done (tick an "
        + "item off), remove (delete an item), lists (which lists exist). Leave 'list' out for the default notes list; name "
        + "it (\"shopping\") for any other, which is created on first use. For done and remove, 'item' is the item's number "
        + "from list, or a few words from it; numbers change after each done or remove, so use the numbers its reply gives. Save the item's text as the user said it, in their language and script.";

    public JsonElement ParameterSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            action = new { type = "string", @enum = new[] { "add", "list", "done", "remove", "lists" } },
            list = new { type = "string", description = "The list's name, such as \"shopping\" or \"work\"; leave out for the default notes list." },
            text = new { type = "string", description = "For add: the item, as the user said it." },
            item = new { type = "string", description = "For done and remove: the item's number from list, or a few words from it." },
        },
        required = new[] { "action" },
    });

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken ct)
    {
        var list = VoiceNotes.ListName(arguments.GetStringOrNull("list"));
        switch (arguments.GetStringOrNull("action")?.Trim().ToLowerInvariant())
        {
            case "add":
                var text = OneLine(arguments.GetStringOrNull("text"));
                if (text.Length == 0) return ToolResult.Error("'text' is required for add.");
                await notes.AddAsync(list, text, ct);
                return ToolResult.Ok($"Added to the {list} list: {text}");

            case "list":
                var open = (await notes.ItemsAsync(list, ct)).Where(i => !i.Done).ToList();
                return ToolResult.Ok(open.Count == 0
                    ? $"The {list} list has nothing open."
                    : $"The {list} list has {open.Count} open: " + string.Join("; ", open.Select(i => $"{i.Number}. {i.Text}")) + ".");

            case "done":
                return await ChangeAsync(list, arguments, (w, c) => notes.DoneAsync(list, w, c), "Ticked off", ct);

            case "remove":
                return await ChangeAsync(list, arguments, (w, c) => notes.RemoveAsync(list, w, c), "Removed", ct);

            case "lists":
                var lists = notes.Lists();
                return ToolResult.Ok(lists.Count == 0 ? "There are no lists yet." : "Lists: " + string.Join(", ", lists) + ".");

            default:
                return ToolResult.Error("'action' must be add, list, done, remove or lists.");
        }
    }

    private static async Task<ToolResult> ChangeAsync(
        string list, JsonElement arguments, Func<string, CancellationToken, Task<VoiceNotes.Change>> change, string verb, CancellationToken ct)
    {
        var which = arguments.GetStringOrNull("item")?.Trim();
        if (string.IsNullOrEmpty(which)) return ToolResult.Error("'item' is required: the item's number from list, or a few words from it.");
        var result = await change(which, ct);
        if (result.Item is { } item)
            return ToolResult.Ok($"{verb} on the {list} list: {item.Text}. " + (result.Open.Count == 0
                ? "Nothing is left open."
                : "Open now, renumbered: " + string.Join("; ", result.Open.Select(i => $"{i.Number}. {i.Text}")) + "."));
        return ToolResult.Error(result.Matches.Count == 0
            ? $"Nothing open on the {list} list matches \"{which}\". Use list to see what's there."
            : $"Several items on the {list} list match \"{which}\": " + string.Join("; ", result.Matches.Select(i => $"{i.Number}. {i.Text}"))
              + ". Call it again with the right one's number.");
    }

    /// <summary>The item on one line, without a checklist prefix the model may have added ("- [ ] milk" → "milk").</summary>
    private static string OneLine(string? text) =>
        Regex.Replace(Regex.Replace(text ?? "", @"\s+", " ").Trim(), @"^([-*]\s*)?(\[[ xX]\]\s*)?", "").Trim();
}
