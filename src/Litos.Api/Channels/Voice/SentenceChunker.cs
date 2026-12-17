using System.Text;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Turns a stream of text deltas into sentences the phone can speak one at a time
/// (docs/ReadMe_VoiceDrive.md §7). A sentence ends at . ? or ! followed by whitespace, at a line
/// break, or at the Devanagari danda । or ॥ (with or without a space after it: Hindi answers end
/// their sentences that way, and used to arrive as one block), once it is at least
/// <c>minLength</c> characters; shorter pieces ("Sure.") wait for the next sentence so the phone
/// isn't fed fragments. The first sentence of a message (anything said since the last
/// <see cref="Flush"/>) may be as short as <c>firstMinLength</c>, so "Sure, checking." plays at once
/// (docs/ReadMe_VoiceDriveConversation.md §4.1). If text has sat without a boundary for
/// <c>staleAfter</c>, <see cref="FlushStale"/> releases it up to the last whole word, so a long
/// run-on sentence still starts playing.
/// </summary>
public sealed class SentenceChunker(Func<DateTimeOffset> clock, int minLength = 20, TimeSpan? staleAfter = null, int firstMinLength = 8)
{
    private readonly StringBuilder _buffer = new();
    private readonly TimeSpan _staleAfter = staleAfter ?? TimeSpan.FromSeconds(1.5);
    private DateTimeOffset _pendingSince;
    private bool _first = true;

    public IReadOnlyList<string> Append(string text)
    {
        if (text.Length == 0)
            return [];

        if (_buffer.Length == 0)
            _pendingSince = clock();
        _buffer.Append(text);
        return TakeSentences();
    }

    /// <summary>Releases text that has waited too long without a sentence boundary, cut at the last space.</summary>
    public IReadOnlyList<string> FlushStale()
    {
        if (_buffer.Length == 0 || clock() - _pendingSince < _staleAfter)
            return [];

        var text = _buffer.ToString();
        var cut = text.TrimEnd().LastIndexOf(' ');
        if (cut <= 0)
            return [];

        return Emit(cut + 1);
    }

    /// <summary>Everything still buffered, e.g. at the end of a message or before a tool line. What follows starts a new message.</summary>
    public IReadOnlyList<string> Flush()
    {
        var pieces = _buffer.Length == 0 ? [] : Emit(_buffer.Length);
        _first = true;
        return pieces;
    }

    private List<string> TakeSentences()
    {
        var sentences = new List<string>();
        var start = 0;
        var text = _buffer.ToString();

        for (var i = 0; i < text.Length; i++)
        {
            var isBoundary = text[i] is '\n' or '\u0964' or '\u0965' // । ॥
                || (text[i] is '.' or '?' or '!' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])
                    && !IsListNumber(text, i));
            if (!isBoundary)
                continue;

            var candidate = text[start..(i + 1)].Trim();
            if (candidate.Length < (_first ? firstMinLength : minLength))
                continue;

            sentences.Add(candidate);
            _first = false;
            start = i + 1;
        }

        if (start > 0)
        {
            _buffer.Remove(0, start);
            _pendingSince = clock();
        }

        return sentences;
    }

    /// <summary>
    /// True when the full stop at <paramref name="dot"/> closes a list number at the start of a line ("1. Slow down"),
    /// which used to be cut off onto the end of the sentence before it ("Here are three tips: 1.").
    /// </summary>
    private static bool IsListNumber(string text, int dot)
    {
        var start = dot;
        while (start > 0 && char.IsAsciiDigit(text[start - 1]))
            start--;
        if (start == dot)
            return false;
        var lineStart = start;
        while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t')
            lineStart--;
        return lineStart == 0 || text[lineStart - 1] == '\n';
    }

    private List<string> Emit(int length)
    {
        var piece = _buffer.ToString(0, length).Trim();
        _buffer.Remove(0, length);
        _pendingSince = clock();
        if (piece.Length == 0)
            return [];
        _first = false;
        return [piece];
    }
}
