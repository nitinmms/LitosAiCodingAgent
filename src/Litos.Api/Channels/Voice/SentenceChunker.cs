using System.Text;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Turns a stream of text deltas into sentences the phone can speak one at a time
/// (docs/ReadMe_VoiceDrive.md §7). A sentence ends at . ? or ! followed by whitespace, or at a line
/// break, once it is at least <c>minLength</c> characters; shorter pieces ("Sure.") wait for the
/// next sentence so the phone isn't fed fragments. If text has sat without a boundary for
/// <c>staleAfter</c>, <see cref="FlushStale"/> releases it up to the last whole word, so a long
/// run-on sentence still starts playing.
/// </summary>
public sealed class SentenceChunker(Func<DateTimeOffset> clock, int minLength = 20, TimeSpan? staleAfter = null)
{
    private readonly StringBuilder _buffer = new();
    private readonly TimeSpan _staleAfter = staleAfter ?? TimeSpan.FromSeconds(1.5);
    private DateTimeOffset _pendingSince;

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

    /// <summary>Everything still buffered, e.g. at the end of a message or before a tool line.</summary>
    public IReadOnlyList<string> Flush() => _buffer.Length == 0 ? [] : Emit(_buffer.Length);

    private List<string> TakeSentences()
    {
        var sentences = new List<string>();
        var start = 0;
        var text = _buffer.ToString();

        for (var i = 0; i < text.Length; i++)
        {
            var isBoundary = text[i] == '\n'
                || (text[i] is '.' or '?' or '!' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]));
            if (!isBoundary)
                continue;

            var candidate = text[start..(i + 1)].Trim();
            if (candidate.Length < minLength)
                continue;

            sentences.Add(candidate);
            start = i + 1;
        }

        if (start > 0)
        {
            _buffer.Remove(0, start);
            _pendingSince = clock();
        }

        return sentences;
    }

    private List<string> Emit(int length)
    {
        var piece = _buffer.ToString(0, length).Trim();
        _buffer.Remove(0, length);
        _pendingSince = clock();
        return piece.Length == 0 ? [] : [piece];
    }
}
