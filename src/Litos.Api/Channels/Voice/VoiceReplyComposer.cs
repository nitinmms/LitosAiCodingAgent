using Litos.Agent.Streaming;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Channels.Voice;

/// <summary>A reply before the driver stamps it with the turn id and sequence number.</summary>
public sealed record ComposedReply(string Type, string? Text);

/// <summary>
/// Turns one turn's AgentEvent stream into what the phone should say (docs/ReadMe_VoiceDrive.md §5, §7):
/// code fences removed, text cut into sentences, each sentence made speakable, and a short spoken
/// line when a tool starts so the car is never silent for long. Pure apart from the clock, so the
/// whole mapping is unit-testable without SQS or a model.
/// A long task (making a PDF is several shell steps) used to repeat the same tool line every step
/// ("Let me work that out." five times in the 2026-12-16 file test). Now each tool's own line is said
/// once per turn; later steps get progress lines that name what is being made, when the user's
/// request says ("Still working on the PDF."), never the same line twice running, and at most one
/// every <see cref="MinProgressLineGap"/>.
/// </summary>
public sealed class VoiceReplyComposer(Func<DateTimeOffset> clock, string? request = null)
{
    public static readonly TimeSpan MinToolLineGap = TimeSpan.FromSeconds(5);

    /// <summary>The least time between two progress lines (the steps after a tool's first line).</summary>
    public static readonly TimeSpan MinProgressLineGap = TimeSpan.FromSeconds(12);

    public const string NoAnswerText = "Sorry, I couldn't get an answer just now.";
    public const string ErrorText = "Sorry, something went wrong on the computer.";

    private readonly CodeFenceStripper _fences = new();
    private readonly SentenceChunker _chunker = new(clock);
    private DateTimeOffset? _lastToolLineAt;
    private readonly string? _subject = ToolLines.SubjectOf(request);
    private readonly HashSet<string> _toolLinesSaid = new(StringComparer.Ordinal);
    private string? _lastToolLine;
    private int _progressLines;

    /// <summary>True once anything has been said for this turn, so the driver knows whether silence needs explaining.</summary>
    public bool SaidAnything { get; private set; }

    public IReadOnlyList<ComposedReply> OnEvent(AgentEvent evt)
    {
        var replies = new List<ComposedReply>();
        switch (evt)
        {
            case TextDelta delta:
                // A run-on sentence still streaming also goes out once stale, not only when a tool
                // runs or the message ends (docs/ReadMe_VoiceDriveConversation.md §4.1).
                AddSentences(replies, _chunker.Append(_fences.Feed(delta.Text)));
                AddSentences(replies, _chunker.FlushStale());
                break;

            case ToolCallStarted started:
                // What the model said before calling the tool is complete; say it first. If that
                // already told the user what is happening ("Let me check the file."), the generic
                // tool line would only repeat it, so it counts as this tool's line instead.
                var narrated = AddSentences(replies, FlushAll());
                var now = clock();
                if (narrated)
                {
                    _lastToolLineAt = now;
                }
                else if (ToolLines.IsQuiet(started.ToolName))
                {
                    // Returns at once; what the model says next is the news.
                }
                else if (NextToolLine(started.ToolName, now) is { } line)
                {
                    replies.Add(new ComposedReply(VoiceReplyTypes.Tool, line));
                    _lastToolLineAt = now;
                    _lastToolLine = line;
                    SaidAnything = true;
                }
                break;

            case MessageCompleted:
                AddSentences(replies, FlushAll());
                break;

            case ErrorOccurred:
                AddSentences(replies, FlushAll());
                replies.Add(new ComposedReply(VoiceReplyTypes.Error, ErrorText));
                SaidAnything = true;
                break;

            default:
                // Heartbeats and every other event are just a chance to release a long run-on sentence.
                AddSentences(replies, _chunker.FlushStale());
                break;
        }

        return replies;
    }

    /// <summary>
    /// Called by the driver when no event has come for a while: text that stopped arriving mid-sentence
    /// goes out once stale instead of waiting for the next event.
    /// </summary>
    public IReadOnlyList<ComposedReply> Tick()
    {
        var replies = new List<ComposedReply>();
        AddSentences(replies, _chunker.FlushStale());
        return replies;
    }

    /// <summary>Whatever is still buffered when the event stream ends.</summary>
    public IReadOnlyList<ComposedReply> Finish()
    {
        var replies = new List<ComposedReply>();
        AddSentences(replies, _chunker.Append(_fences.Finish()));
        AddSentences(replies, _chunker.Flush());
        return replies;
    }

    /// <summary>
    /// The line for a tool starting now, or null to stay quiet. A tool's own line is said once per turn
    /// (sending to the phone always, as it is real news); after that, progress lines.
    /// </summary>
    private string? NextToolLine(string toolName, DateTimeOffset now)
    {
        var sinceLast = _lastToolLineAt is null ? TimeSpan.MaxValue : now - _lastToolLineAt.Value;
        var own = ToolLines.For(toolName, _subject, first: !_toolLinesSaid.Contains(ToolLines.Kind("shell")));
        if (toolName == ToolLines.SendToPhone || !_toolLinesSaid.Contains(ToolLines.Kind(toolName)))
        {
            if (sinceLast < MinToolLineGap && toolName != ToolLines.SendToPhone) return null;
            _toolLinesSaid.Add(ToolLines.Kind(toolName));
            return own;
        }
        if (sinceLast < MinProgressLineGap) return null;
        var lines = ToolLines.Progress(_subject);
        var line = lines[_progressLines++ % lines.Count];
        if (line == _lastToolLine) line = lines[_progressLines++ % lines.Count];
        return line;
    }

    private IReadOnlyList<string> FlushAll()
    {
        var sentences = new List<string>(_chunker.Append(_fences.Finish()));
        sentences.AddRange(_chunker.Flush());
        return sentences;
    }

    /// <summary>Adds each sentence that still has something to say once cleaned; true if any did.</summary>
    private bool AddSentences(List<ComposedReply> replies, IReadOnlyList<string> sentences)
    {
        var added = false;
        foreach (var sentence in sentences)
        {
            var speakable = SpeakableText.Clean(sentence);
            if (speakable.Length == 0)
                continue;
            replies.Add(new ComposedReply(VoiceReplyTypes.Say, speakable));
            SaidAnything = true;
            added = true;
        }

        return added;
    }
}

/// <summary>What the phone says when a tool starts (docs/ReadMe_VoiceDrive.md §5 "tool").</summary>
public static class ToolLines
{
    public const string SendToPhone = "send_to_phone";

    /// <summary>A tool's own line. <paramref name="first"/>: the turn's first working step (after any memory or search look-ups), where a known subject reads better ("Working on the PDF now.").</summary>
    public static string For(string toolName, string? subject = null, bool first = false) => toolName switch
    {
        "shell" or "write_file" or "edit_file" when first && subject is not null => $"Working on {subject} now.",
        "shell" => "Let me work that out.",
        "read_file" => "Let me look at that file.",
        "list_directory" => "Let me check the folder.",
        "search_code" => "Let me search for that.",
        "write_file" or "edit_file" => "I'll update the file.",
        "web_search" => "Let me look that up.",
        "skill" => "Let me get the right instructions.",
        SendToPhone => $"Sending {subject ?? "it"} to your phone now.",
        "conversation_history" => "Let me look back at our conversations.",
        "mcp__memory__memory_search" or "mcp__memory__memory_list" => "Let me check what I remember.",
        "mcp__memory__memory_store" or "mcp__memory__memory_update" => "Let me remember that.",
        _ => "One moment.",
    };

    /// <summary>Tools that return at once (the background-job tools, notes), so a "working on it" line would only delay the model's own reply.</summary>
    public static bool IsQuiet(string toolName) => VoiceJobTools.Names.Contains(toolName) || toolName == VoiceNotesTool.ToolName;

    /// <summary>Tools that do the same kind of step share one line per turn: running commands and writing files are all "working on it".</summary>
    public static string Kind(string toolName) => toolName is "shell" or "write_file" or "edit_file" ? "work" : toolName;

    /// <summary>Lines for the later steps of a long task, said in turn.</summary>
    public static IReadOnlyList<string> Progress(string? subject) => subject is null
        ?
        [
            "Still working on it.",
            "Making progress.",
            "Still on it, thanks for waiting.",
        ]
        :
        [
            $"Still working on {subject}.",
            $"{Capitalised(subject)} is coming along.",
            $"Making progress on {subject}.",
            $"Still on {subject}, thanks for waiting.",
        ];

    private static readonly (string[] Words, string Subject)[] Subjects =
    [
        (["pdf"], "the PDF"),
        (["spreadsheet", "excel", "xlsx", "csv"], "the spreadsheet"),
        (["presentation", "slides", "slide", "powerpoint", "pptx", "deck"], "the slides"),
        (["chart", "graph"], "the chart"),
        (["picture", "image", "photo", "diagram"], "the picture"),
        (["document", "doc", "docx", "word", "report", "letter"], "the document"),
    ];

    /// <summary>What the user asked to have made, from their own words ("make a PDF of…" → "the PDF"), or null.</summary>
    public static string? SubjectOf(string? request)
    {
        if (string.IsNullOrWhiteSpace(request)) return null;
        var words = request.ToLowerInvariant().Split([' ', ',', '.', '?', '!', ';', ':', '"', '\'', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var (keys, subject) in Subjects)
            if (words.Any(w => keys.Contains(w)))
                return subject;
        return null;
    }

    private static string Capitalised(string text) => char.ToUpperInvariant(text[0]) + text[1..];
}
