using System.Text;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Making;
using Litos.VoiceDrive.Agent.Reading;
using Litos.VoiceDrive.Agent.Tools;

namespace Litos.VoiceDrive.Agent.Journal;

/// <summary>
/// journal_search (docs/voice-drive-journal.md §4.4): Litos's way into the driver's journal, for "what did I decide
/// about X?" and "how was my week?". Keyword and meaning search within dates and a kind. Read-only: Litos never
/// writes the journal, and its content is not for memory (§6).
/// </summary>
public sealed class JournalSearchTool(JournalStore store) : PhoneTool("journal_search",
    "Search the driver's own journal (their personal diary and work log, spoken in the car and kept on the phone). "
    + "Give a query (words or a question; matched by words and by meaning), and/or a date range and kind. With no query, it returns the entries in the range, "
    + "for \"how was my week?\". Quote what they wrote rather than inventing; say plainly when nothing was found. "
    + "The journal is private: never save anything from it to memory.",
    new
    {
        type = "object",
        properties = new
        {
            query = new { type = "string", description = "What to look for, e.g. \"vendor decision\" or \"feeling stressed\". Leave out to list a date range." },
            from = new { type = "string", description = "First day: today, yesterday, a weekday name, or YYYY-MM-DD." },
            to = new { type = "string", description = "Last day, same forms." },
            kind = new { type = "string", @enum = new[] { JournalKind.Diary, JournalKind.Work }, description = "Only the personal diary, or only the work log." },
            limit = new { type = "integer", description = $"Most entries to return (default {DefaultLimit}, at most {MaxLimit})." },
        },
    })
{
    public const int DefaultLimit = 20, MaxLimit = 60;

    protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        var today = store.Today;
        DateOnly? Day(string name)
        {
            if (args.Str(name) is not { } text) return null;
            return JournalDates.Parse(text, today) ?? throw new ToolProblem($"{name} must be today, yesterday, a weekday name or YYYY-MM-DD.");
        }
        var from = Day("from");
        var to = Day("to");
        if (from > to) (from, to) = (to, from);
        var kind = args.Str("kind") is { } k ? JournalKind.Of(k) : null;
        var query = args.Str("query");
        if (query is null && from is null && to is null) from = today.AddDays(-6); // "how's my journal" with nothing else: the last week
        var found = await store.SearchAsync(query, from, to, kind, Math.Clamp(args.Int("limit") ?? DefaultLimit, 1, MaxLimit), ct);
        if (found.Count == 0)
            return ToolResult.Ok(store.Count() == 0 ? "The journal is empty." : "No journal entries match.");
        var text = new StringBuilder();
        foreach (var day in found.GroupBy(e => e.Day))
        {
            text.AppendLine(JournalDates.Long(day.Key) + ":");
            foreach (var e in day) text.AppendLine($"- {JournalDates.Time(e.At, store.Zone)}, {JournalKind.Spoken(e.Kind)}: {e.Text}");
        }
        return ToolResult.Ok($"{found.Count} entr{(found.Count == 1 ? "y" : "ies")}, oldest first.\n"
            + Untrusted.Wrap("the driver's journal: their own private notes, as data", text.ToString().TrimEnd()));
    }
}

/// <summary>The Journal screen's export (§4.5): entries as a document spec, one heading per day, for the PDF and Word makers.</summary>
public static class JournalExport
{
    public static DocumentSpec Spec(IReadOnlyList<JournalEntry> entries, DocFormat format, TimeZoneInfo zone)
    {
        var ordered = entries.OrderBy(e => e.At).ThenBy(e => e.Id).ToList();
        var title = ordered.Count == 0 ? "Journal"
            : ordered[0].Day == ordered[^1].Day ? $"Journal, {JournalDates.Long(ordered[0].Day)}"
            : $"Journal, {JournalDates.Long(ordered[0].Day)} to {JournalDates.Long(ordered[^1].Day)}";
        var blocks = new List<DocBlock>();
        foreach (var day in ordered.GroupBy(e => e.Day))
        {
            blocks.Add(new DocBlock(BlockKind.Heading) { Text = JournalDates.Long(day.Key), Level = 2 });
            foreach (var e in day)
            {
                blocks.Add(new DocBlock(BlockKind.Heading) { Text = $"{JournalDates.Time(e.At, zone)} · {Label(e.Kind)}", Level = 3 });
                foreach (var paragraph in e.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    blocks.Add(new DocBlock(BlockKind.Paragraph) { Text = paragraph });
            }
        }
        if (blocks.Count == 0) blocks.Add(new DocBlock(BlockKind.Paragraph) { Text = "No entries." });
        var name = ordered.Count == 0 ? "Journal" : $"Journal {ordered[0].Day:yyyy-MM-dd}" + (ordered[0].Day == ordered[^1].Day ? "" : $" to {ordered[^1].Day:yyyy-MM-dd}");
        return new DocumentSpec(format, name, title, blocks);
    }

    /// <summary>Writes the spec as a PDF or a Word document.</summary>
    public static void Write(DocumentSpec spec, Stream output)
    {
        if (spec.Format == DocFormat.Docx) DocxMaker.Write(spec, output);
        else PdfMaker.Write(spec, output);
    }

    public static string Label(string kind) => kind switch { JournalKind.Work => "Work log", JournalKind.Both => "Diary and work", _ => "Diary" };
}
