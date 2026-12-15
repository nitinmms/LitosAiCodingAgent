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
/// </summary>
public sealed class VoiceReplyComposer(Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan MinToolLineGap = TimeSpan.FromSeconds(5);

    public const string NoAnswerText = "Sorry, I couldn't get an answer just now.";
    public const string ErrorText = "Sorry, something went wrong on the computer.";

    private readonly CodeFenceStripper _fences = new();
    private readonly SentenceChunker _chunker = new(clock);
    private DateTimeOffset? _lastToolLineAt;

    /// <summary>True once anything has been said for this turn, so the driver knows whether silence needs explaining.</summary>
    public bool SaidAnything { get; private set; }

    public IReadOnlyList<ComposedReply> OnEvent(AgentEvent evt)
    {
        var replies = new List<ComposedReply>();
        switch (evt)
        {
            case TextDelta delta:
                AddSentences(replies, _chunker.Append(_fences.Feed(delta.Text)));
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
                else if (_lastToolLineAt is null || now - _lastToolLineAt >= MinToolLineGap)
                {
                    replies.Add(new ComposedReply(VoiceReplyTypes.Tool, ToolLines.For(started.ToolName)));
                    _lastToolLineAt = now;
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

    /// <summary>Whatever is still buffered when the event stream ends.</summary>
    public IReadOnlyList<ComposedReply> Finish()
    {
        var replies = new List<ComposedReply>();
        AddSentences(replies, _chunker.Append(_fences.Finish()));
        AddSentences(replies, _chunker.Flush());
        return replies;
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
    public static string For(string toolName) => toolName switch
    {
        "shell" => "Let me work that out.",
        "read_file" => "Let me look at that file.",
        "list_directory" => "Let me check the folder.",
        "search_code" => "Let me search for that.",
        "write_file" or "edit_file" => "I'll update the file.",
        "web_search" => "Let me look that up.",
        "skill" => "Let me get the right instructions.",
        _ => "One moment.",
    };
}
