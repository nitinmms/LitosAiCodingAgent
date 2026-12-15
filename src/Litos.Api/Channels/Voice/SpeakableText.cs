using System.Text;
using System.Text.RegularExpressions;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Makes one sentence fit to be read aloud (docs/ReadMe_VoiceDrive.md §7): drops markdown
/// syntax, keeps link text, says a bare URL as its site name, and flattens table rows. The voice
/// prompt already asks for plain speech; this catches what the model does anyway. Code blocks
/// span sentences, so they are removed earlier, from the raw stream, by <see cref="CodeFenceStripper"/>.
/// </summary>
public static partial class SpeakableText
{
    public static string Clean(string sentence)
    {
        var lines = sentence.Split('\n')
            .Select(CleanLine)
            .Where(line => line.Length > 0);
        var text = string.Join(' ', lines);

        text = MarkdownLink().Replace(text, "$1");
        text = BareUrl().Replace(text, m => SiteName(m.Value));
        text = text.Replace("**", "").Replace("__", "").Replace("`", "");
        text = EmphasisStar().Replace(text, "$1");
        text = Whitespace().Replace(text, " ").Trim();
        return text;
    }

    private static string CleanLine(string line)
    {
        var trimmed = line.Trim();

        // A horizontal rule (---, ***, ___) says nothing.
        if (HorizontalRule().IsMatch(trimmed))
            return "";

        // A table: |---|---| separator rows say nothing; data rows become a comma list.
        if (trimmed.StartsWith('|'))
        {
            if (TableSeparator().IsMatch(trimmed))
                return "";
            var cells = trimmed.Trim('|').Split('|').Select(c => c.Trim()).Where(c => c.Length > 0);
            return string.Join(", ", cells) + ".";
        }

        return LinePrefix().Replace(trimmed, "");
    }

    private static string SiteName(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host
            : url;

    // Headings, bullets, numbered items, quotes: "## ", "- ", "* ", "+ ", "1. ", "> ".
    [GeneratedRegex(@"^(#{1,6}\s+|[-*+]\s+|\d+[.)]\s+|>\s*)")]
    private static partial Regex LinePrefix();

    [GeneratedRegex(@"^([-*_])(\s*\1){2,}$")]
    private static partial Regex HorizontalRule();

    [GeneratedRegex(@"^\|?\s*:?-{2,}")]
    private static partial Regex TableSeparator();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"https?://[^\s)]+")]
    private static partial Regex BareUrl();

    [GeneratedRegex(@"\*([^*\s][^*]*)\*")]
    private static partial Regex EmphasisStar();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>
/// Removes fenced code blocks (```) from streamed text before it is split into sentences, so code
/// is never read aloud. The first block of a turn is replaced by one spoken pointer to the
/// conversation log; later blocks just vanish. Backticks at the very end of a delta are held back
/// until the next one, because a fence can arrive split across two deltas.
/// </summary>
public sealed class CodeFenceStripper
{
    public const string Placeholder = " I've put the details in the conversation log. ";

    private readonly StringBuilder _held = new();
    private bool _inFence;
    private bool _placeholderSaid;

    public string Feed(string delta)
    {
        _held.Append(delta);
        var text = _held.ToString();

        var trailingTicks = 0;
        while (trailingTicks < text.Length && trailingTicks < 2 && text[^(trailingTicks + 1)] == '`')
            trailingTicks++;
        var ready = text[..^trailingTicks];
        _held.Clear().Append(text[^trailingTicks..]);

        return Process(ready);
    }

    /// <summary>Whatever was held back at the end of the stream (a lone trailing backtick or two).</summary>
    public string Finish()
    {
        var rest = _held.ToString();
        _held.Clear();
        return _inFence ? "" : rest;
    }

    private string Process(string text)
    {
        var output = new StringBuilder();
        var position = 0;
        while (position < text.Length)
        {
            var fence = text.IndexOf("```", position, StringComparison.Ordinal);
            if (fence < 0)
            {
                if (!_inFence)
                    output.Append(text, position, text.Length - position);
                break;
            }

            if (!_inFence)
            {
                output.Append(text, position, fence - position);
                if (!_placeholderSaid)
                {
                    output.Append(Placeholder);
                    _placeholderSaid = true;
                }
            }

            _inFence = !_inFence;
            position = fence + 3;
        }

        return output.ToString();
    }
}
