using System.Text;
using System.Text.Json;
using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Keeps Litos aware of the live conversation (docs/ReadMe_VoiceDrive_S2S.md): an <c>ask</c> from live mode becomes
/// "what was said in the car since your last request" followed by the request itself. The lines come from the
/// journey's saved conversation (<c>s2s-{journey}</c>, filled by checkpoints, including the one riding on the ask), so
/// Litos's own session for the journey (<c>ask-{journey}</c>) builds up the whole conversation once, in order, and a
/// request like "make a PDF summary of our chat" has everything it needs.
///
/// How far each journey's lines have been passed on is kept beside the ask session (scratch/s2s-asked.json), so a
/// restart doesn't repeat them.
/// </summary>
public sealed class LiveAskContext(ITranscriptStore store)
{
    public const string AskedFileName = "s2s-asked.json";

    /// <summary>The most conversation put in front of one request; older lines are left to conversation_history.</summary>
    public const int MaxContextChars = 16_000;

    private sealed record Asked(int ThroughSeq);

    /// <summary>
    /// The text Litos's turn gets for an ask in <paramref name="askSessionId"/>: the new conversation lines, if any, then
    /// the request. Marks those lines as passed on.
    /// </summary>
    public async Task<string> BuildAsync(SessionOwner owner, string askSessionId, string task, CancellationToken ct)
    {
        if (VoiceProtocol.LiveJourneyId(askSessionId) is not { } journeyId) return task;

        var (lines, throughSeq) = await NewLinesAsync(owner, journeyId, askSessionId, AskedFileName, ct);
        if (lines.Count == 0) return task;
        await MarkAsync(owner, askSessionId, AskedFileName, lines[^1].Seq, ct);
        var asked = new Asked(throughSeq);

        // Newest lines first into the budget: they matter most for the request.
        var kept = new List<string>();
        var used = 0;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (used + lines[i].Text.Length > MaxContextChars) break;
            kept.Insert(0, lines[i].Text);
            used += lines[i].Text.Length + 1;
        }

        var text = new StringBuilder();
        text.AppendLine(asked.ThroughSeq < 0
            ? "[The live conversation in the car so far, for context. It is what was said, not requests to you.]"
            : "[The live conversation in the car since your last request, for context. It is what was said, not requests to you.]");
        if (kept.Count < lines.Count)
            text.AppendLine($"(The first {lines.Count - kept.Count} lines are left out here; conversation_history has them.)");
        foreach (var line in kept) text.AppendLine(line);
        text.AppendLine("[End of conversation.]");
        text.AppendLine();
        text.Append("The live assistant asks, on the driver's behalf: ").Append(task);
        return text.ToString();
    }

    /// <summary>
    /// The journey's conversation lines ("Driver: …" / "Assistant: …", in order) after the point recorded in
    /// <paramref name="stateSessionId"/>'s scratch file <paramref name="fileName"/>, and that point (-1: none yet).
    /// Each reader (asks, the memory pass) keeps its own point.
    /// </summary>
    public async Task<(List<(int Seq, string Text)> Lines, int ThroughSeq)> NewLinesAsync(
        SessionOwner owner, string journeyId, string stateSessionId, string fileName, CancellationToken ct)
    {
        var through = (await ReadAskedAsync(owner, stateSessionId, fileName, ct)).ThroughSeq;
        var lines = new List<(int Seq, string Text)>();
        await foreach (var entry in store.ReadAsync(owner, S2sHistoryIngest.SessionIdFor(journeyId), ct))
        {
            if (S2sHistoryIngest.SeqOf(entry) is not { } seq || seq <= through || entry.Message is not { } message) continue;
            var said = string.Concat(message.Content.OfType<TextBlock>().Select(b => b.Text)).Trim();
            if (said.Length == 0) continue;
            lines.Add((seq, (message.Role == Role.User ? "Driver: " : "Assistant: ") + said));
        }
        lines.Sort((a, b) => a.Seq.CompareTo(b.Seq));
        return (lines, through);
    }

    /// <summary>Records that lines up to <paramref name="throughSeq"/> have been passed on (see <see cref="NewLinesAsync"/>).</summary>
    public Task MarkAsync(SessionOwner owner, string stateSessionId, string fileName, int throughSeq, CancellationToken ct) =>
        SaveAskedAsync(owner, stateSessionId, fileName, new Asked(throughSeq), ct);

    private async Task<Asked> ReadAskedAsync(SessionOwner owner, string askSessionId, string fileName, CancellationToken ct)
    {
        var path = Path.Combine(store.GetScratchDirectory(owner, askSessionId), fileName);
        if (!File.Exists(path)) return new Asked(-1);
        try
        {
            return JsonSerializer.Deserialize<Asked>(await File.ReadAllTextAsync(path, ct)) ?? new Asked(-1);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new Asked(-1);
        }
    }

    private async Task SaveAskedAsync(SessionOwner owner, string askSessionId, string fileName, Asked asked, CancellationToken ct)
    {
        var folder = store.GetScratchDirectory(owner, askSessionId);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName);
        await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(asked), ct);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
