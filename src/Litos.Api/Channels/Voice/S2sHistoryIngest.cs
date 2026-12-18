using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Channels.Voice;

/// <summary>What a live-mode journey has cost and how it was summarised, kept beside its history (scratch/s2s-checkpoint.json).</summary>
public sealed record S2sJourneyState(string JourneyId, int Version, int ThroughSeq, string? Summary, VoiceCost? Cost, DateTimeOffset UpdatedAt);

/// <summary>
/// Keeps live-mode conversations in Litos's history (docs/ReadMe_VoiceDrive_S2S.md §8): each journey becomes the
/// voice-owned session <c>s2s-{journeyId}</c>, written through the ordinary transcript store, so conversation_history
/// finds a conversation that only Fish heard, with the same owner rules as every other voice drive.
///
/// The store is append-only, so saving is idempotent by turn sequence: every line carries <c>s2s:{seq}</c> in its
/// (otherwise unused) CallId, and a checkpoint adds only the sequences not already there, in order. A resent,
/// overlapping or out-of-date checkpoint therefore adds nothing twice. A line is never rewritten: a correction the
/// driver makes later is simply a later line. The summary and cost go in a small file beside the transcript, replaced
/// only by a newer checkpoint version.
/// </summary>
public sealed partial class S2sHistoryIngest(ITranscriptStore store)
{
    public const string SessionPrefix = "s2s-";
    public const string StateFileName = "s2s-checkpoint.json";
    private const string SeqPrefix = "s2s:";
    private const int MaxLineChars = 4000;
    private const string InterruptedMark = " [interrupted]";

    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public static string SessionIdFor(string journeyId) => SessionPrefix + journeyId;

    /// <summary>The turn sequence a saved line carries, or null for anything else in the session.</summary>
    public static int? SeqOf(TranscriptEntry entry) =>
        entry.CallId is { } id && id.StartsWith(SeqPrefix, StringComparison.Ordinal) && int.TryParse(id.AsSpan(SeqPrefix.Length), out var seq) ? seq : null;

    /// <summary>A journey id fit to become part of a folder name.</summary>
    public static bool IsValidJourneyId(string journeyId) => JourneyIdPattern().IsMatch(journeyId);

    /// <summary>Shape checks before anything is written. The journey id becomes a folder name, so it is strict.</summary>
    public static bool IsValid(VoiceCheckpoint checkpoint) =>
        JourneyIdPattern().IsMatch(checkpoint.JourneyId ?? "")
        && checkpoint.Version >= 0
        && checkpoint.Turns is { Count: <= VoiceCheckpoint.MaxTurns } turns
        && turns.All(t => t is not null && t.Seq >= 0 && t.Role is ("user" or "assistant") && !string.IsNullOrWhiteSpace(t.Text));

    /// <summary>Saves the checkpoint; returns how many lines were new. Safe to call again with the same or older data.</summary>
    public async Task<int> UpsertAsync(SessionOwner owner, VoiceCheckpoint checkpoint, CancellationToken ct)
    {
        if (!IsValid(checkpoint)) throw new ArgumentException("Malformed checkpoint.", nameof(checkpoint));
        var sessionId = SessionIdFor(checkpoint.JourneyId);
        var gate = _locks.GetOrAdd($"{owner.Value}/{sessionId}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var seen = new HashSet<int>();
            await foreach (var entry in store.ReadAsync(owner, sessionId, ct))
                if (SeqOf(entry) is { } seq) seen.Add(seq);

            var added = 0;
            foreach (var turn in checkpoint.Turns.Where(t => !seen.Contains(t.Seq)).DistinctBy(t => t.Seq).OrderBy(t => t.Seq))
            {
                var text = Clip(turn.Text.Trim(), MaxLineChars) + (turn.Incomplete && turn.Role == "assistant" ? InterruptedMark : "");
                var message = new ChatMessage(turn.Role == "assistant" ? Role.Assistant : Role.User, [new TextBlock(text)]);
                var entry = TranscriptEntry.FromMessage(message) with { Timestamp = turn.At, CallId = SeqPrefix + turn.Seq };
                await store.AppendAsync(owner, sessionId, entry, ct);
                added++;
            }

            await SaveStateAsync(owner, sessionId, checkpoint, seen.Concat(checkpoint.Turns.Select(t => t.Seq)).DefaultIfEmpty(-1).Max(), ct);
            return added;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The saved summary and cost of a journey's session, if it is a live-mode session and has any.</summary>
    public async Task<S2sJourneyState?> ReadStateAsync(SessionOwner owner, string sessionId, CancellationToken ct)
    {
        if (!sessionId.StartsWith(SessionPrefix, StringComparison.Ordinal)) return null;
        var path = Path.Combine(store.GetScratchDirectory(owner, sessionId), StateFileName);
        if (!File.Exists(path)) return null;
        try
        {
            await using var file = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<S2sJourneyState>(file, StateJson, ct);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private async Task SaveStateAsync(SessionOwner owner, string sessionId, VoiceCheckpoint checkpoint, int throughSeq, CancellationToken ct)
    {
        var existing = await ReadStateAsync(owner, sessionId, ct);
        if (existing is not null && existing.Version >= checkpoint.Version) return; // an older or repeated checkpoint
        var state = new S2sJourneyState(checkpoint.JourneyId, checkpoint.Version, throughSeq,
            string.IsNullOrWhiteSpace(checkpoint.Summary) ? existing?.Summary : Clip(checkpoint.Summary.Trim(), 8000),
            checkpoint.Cost ?? existing?.Cost, DateTimeOffset.UtcNow);
        var folder = store.GetScratchDirectory(owner, sessionId);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, StateFileName);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(state, StateJson), ct);
        File.Move(temp, path, overwrite: true);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")]
    private static partial Regex JourneyIdPattern();
}
