using System.Globalization;
using System.Text;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Tools;

namespace Litos.VoiceDrive.Agent.History;

/// <summary>
/// conversation_history on the phone: the earlier drives' conversations, with the PC tool's list and read actions,
/// plus search. Times are the phone's own.
/// </summary>
public sealed class ConversationHistoryTool(HistoryStore history, TimeProvider? clock = null) : PhoneTool("conversation_history",
    "Earlier drives' conversations in the car, for \"what did we talk about yesterday?\" or \"what was that restaurant you mentioned?\". "
    + "Actions: list (drives, newest first, optionally on one day), read (one drive's conversation by its id from list, or \"latest\"), "
    + "search (lines containing all the words given).",
    new
    {
        type = "object",
        properties = new
        {
            action = new { type = "string", @enum = new[] { "list", "read", "search" } },
            day = new { type = "string", description = "For list: today, yesterday, or a date as YYYY-MM-DD." },
            id = new { type = "string", description = "For read: the drive's id from list, or latest." },
            words = new { type = "string", description = "For search." },
        },
        required = new[] { "action" },
    })
{
    const int MaxRead = 12_000;
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    protected override Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        var zone = _clock.LocalTimeZone;
        string When(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("ddd d MMM, h:mm tt", CultureInfo.InvariantCulture);
        switch (args.Str("action")?.ToLowerInvariant())
        {
            case "list":
            {
                DateTimeOffset? from = null, to = null;
                if (args.Str("day") is { } day)
                {
                    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), zone).DateTime);
                    var date = day.Trim().ToLowerInvariant() switch
                    {
                        "today" => today,
                        "yesterday" => today.AddDays(-1),
                        var d when DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) => parsed,
                        _ => throw new ToolProblem("day must be today, yesterday or YYYY-MM-DD."),
                    };
                    var start = date.ToDateTime(TimeOnly.MinValue);
                    from = new DateTimeOffset(start, zone.GetUtcOffset(start));
                    to = from.Value.AddDays(1);
                }
                var journeys = history.Journeys(20, from, to);
                return Task.FromResult(ToolResult.Ok(journeys.Count == 0 ? "No conversations saved for then."
                    : string.Join("\n", journeys.Select(j => $"{j.JourneyId}: {When(j.Started)}, {j.Lines} lines, starts \"{j.FirstWords}\""))));
            }
            case "read":
            {
                var id = args.Str("id") ?? "latest";
                if (id.Equals("latest", StringComparison.OrdinalIgnoreCase)) id = history.Journeys(1).FirstOrDefault()?.JourneyId ?? "";
                var lines = history.Lines(id);
                if (lines.Count == 0) return Task.FromResult(ToolResult.Error($"No conversation \"{id}\". Use list to see them."));
                var text = new StringBuilder($"Drive of {When(lines[0].At)}:\n");
                foreach (var line in lines) text.Append(line.Role == "user" ? "Driver: " : "Assistant: ").Append(line.Text).Append('\n');
                var all = text.ToString();
                return Task.FromResult(ToolResult.Ok(all.Length <= MaxRead ? all : all[..MaxRead] + "\n(The rest is left out: search for what you need.)"));
            }
            case "search":
            {
                var found = history.Search(args.Required("words"));
                return Task.FromResult(ToolResult.Ok(found.Count == 0 ? "Nothing said matches."
                    : string.Join("\n", found.Select(f => $"{When(f.Line.At)} ({f.JourneyId}) {(f.Line.Role == "user" ? "Driver" : "Assistant")}: {f.Line.Text}"))));
            }
            default:
                throw new ToolProblem("'action' must be list, read or search.");
        }
    }
}
