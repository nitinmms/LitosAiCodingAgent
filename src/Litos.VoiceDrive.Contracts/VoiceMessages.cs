using System.Text.Json;
using System.Text.Json.Serialization;

namespace Litos.VoiceDrive.Contracts;

/// <summary>
/// Phone → PC, on the requests queue (docs/ReadMe_VoiceDrive.md §5). One record for every
/// <see cref="VoiceRequestTypes"/> value. <see cref="Text"/> is the question of a turn, the task of an
/// <see cref="VoiceRequestTypes.Ask"/> or the query of a <see cref="VoiceRequestTypes.Recall"/>. The trailing fields
/// belong to live mode's requests (docs/ReadMe_VoiceDrive_S2S.md §6–8); they are left out of the JSON when null, so
/// older messages are unchanged and an older PC simply drops the new types.
/// </summary>
public sealed record VoiceRequest(
    int V,
    string Type,
    string DeviceId,
    string SessionId,
    string TurnId,
    string? Text,
    DateTimeOffset SentAt,
    bool? Background = null,
    int? Limit = null,
    VoiceCheckpoint? Checkpoint = null)
{
    /// <summary>
    /// Live mode's ask_litos: a task for Litos. Answered like a turn (ack, say…, done). With
    /// <paramref name="background"/> the work runs as a background job and its result comes later as a notice.
    /// </summary>
    public static VoiceRequest Ask(string deviceId, string sessionId, string turnId, string task, bool background, DateTimeOffset sentAt) =>
        new(VoiceProtocol.Version, VoiceRequestTypes.Ask, deviceId, sessionId, turnId, task, sentAt, Background: background);

    /// <summary>Live mode's recall_conversations: earlier conversations about <paramref name="query"/>, or the most recent ones when it's empty.</summary>
    public static VoiceRequest Recall(string deviceId, string sessionId, string turnId, string query, int limit, DateTimeOffset sentAt) =>
        new(VoiceProtocol.Version, VoiceRequestTypes.Recall, deviceId, sessionId, turnId, query, sentAt, Limit: limit);

    /// <summary>
    /// Live mode's conversation so far, to keep in Litos's history. Answered with an ack once it is saved. The phone
    /// resends until acked; each attempt needs its own <paramref name="turnId"/>, or SQS drops it as a duplicate.
    /// </summary>
    public static VoiceRequest ForCheckpoint(string deviceId, string sessionId, string turnId, VoiceCheckpoint checkpoint, DateTimeOffset sentAt) =>
        new(VoiceProtocol.Version, VoiceRequestTypes.Checkpoint, deviceId, sessionId, turnId, null, sentAt, Checkpoint: checkpoint);

    /// <summary>
    /// Live mode, at the start of a drive: what Litos remembers about the driver, for the live model's instructions.
    /// Answered with an ack, then one say with the facts (none when memory has nothing), then done.
    /// </summary>
    public static VoiceRequest Profile(string deviceId, string sessionId, string turnId, DateTimeOffset sentAt) =>
        new(VoiceProtocol.Version, VoiceRequestTypes.Profile, deviceId, sessionId, turnId, null, sentAt);

    public static VoiceRequest Turn(string deviceId, string sessionId, string turnId, string text, DateTimeOffset sentAt) =>
        new(VoiceProtocol.Version, VoiceRequestTypes.Turn, deviceId, sessionId, turnId, text, sentAt);

    public static VoiceRequest Cancel(string deviceId, string sessionId, string turnId, DateTimeOffset sentAt) =>
        new(VoiceProtocol.Version, VoiceRequestTypes.Cancel, deviceId, sessionId, turnId, null, sentAt);

    public static VoiceRequest Ping(string deviceId, string sessionId, string turnId, DateTimeOffset sentAt) =>
        new(VoiceProtocol.Version, VoiceRequestTypes.Ping, deviceId, sessionId, turnId, null, sentAt);

    /// <summary>The FIFO deduplication id: a resend of the same request is dropped by SQS, so a retry never runs a turn twice.</summary>
    public string DeduplicationId => Type == VoiceRequestTypes.Turn ? TurnId : $"{TurnId}:{Type}";
}

public static class VoiceRequestTypes
{
    public const string Turn = "turn";
    public const string Cancel = "cancel";
    public const string Ping = "ping";
    public const string Ask = "ask";
    public const string Recall = "recall";
    public const string Checkpoint = "checkpoint";
    public const string Profile = "profile";
}

/// <summary>
/// Live mode's conversation for Litos's history (docs/ReadMe_VoiceDrive_S2S.md §8.1): the turns so far, by stable
/// sequence number, so a resent or overlapping checkpoint adds nothing twice. One journey is one conversation in
/// history, however many times the live session was closed and reopened.
/// </summary>
public sealed record VoiceCheckpoint(string JourneyId, int Version, IReadOnlyList<VoiceTurnLine> Turns, string? Summary = null, VoiceCost? Cost = null)
{
    /// <summary>More turns than this go in more than one checkpoint (SQS messages are at most 256 KB).</summary>
    public const int MaxTurns = 200;
}

/// <summary>
/// One thing said. <paramref name="Role"/> is "user" or "assistant". <paramref name="Incomplete"/> marks an answer cut off
/// by the driver: <paramref name="Text"/> is then only what was heard (as far as the phone could tell).
/// </summary>
public sealed record VoiceTurnLine(int Seq, string Role, string Text, DateTimeOffset At, bool Incomplete = false);

/// <summary>What live mode has cost this journey so far: the Fish estimate from connected time, and transcription as billed.</summary>
public sealed record VoiceCost(double ConnectedSeconds, decimal FishUsd, decimal TranscriptionUsd);

/// <summary>
/// PC → phone, on the replies queue. <see cref="Seq"/> orders the replies of one turn. <see cref="File"/> is
/// set only on a <see cref="VoiceReplyTypes.File"/> reply, which belongs to no turn: its TurnId is
/// <c>file-{fileId}</c> and the phone handles it whenever it arrives (docs/ReadMe_VoiceDrive.md §13.5).
/// </summary>
public sealed record VoiceReply(int V, string Type, string TurnId, int Seq, string? Text, VoiceFile? File = null)
{
    public string DeduplicationId => $"{TurnId}:{Seq}";

    public static VoiceReply ForFile(VoiceFile file) =>
        new(VoiceProtocol.Version, VoiceReplyTypes.File, "file-" + file.FileId, 0, null, file);

    /// <summary>A <see cref="VoiceReplyTypes.Notice"/>: one spoken line that belongs to no turn.</summary>
    public static VoiceReply ForNotice(string text) =>
        new(VoiceProtocol.Version, VoiceReplyTypes.Notice, "notice-" + Guid.NewGuid().ToString("N"), 0, text);
}

/// <summary>
/// A file Litos sent to the phone: kept in S3 under a private key, fetched with <see cref="Url"/> (a pre-signed GET
/// that works until <see cref="ExpiresAt"/>, so the phone needs no S3 permission of its own).
/// </summary>
public sealed record VoiceFile(string FileId, string Name, long Size, string? ContentType, string Url, DateTimeOffset ExpiresAt);

public static class VoiceReplyTypes
{
    /// <summary>The bridge picked up the request; the PC is alive.</summary>
    public const string Ack = "ack";

    /// <summary>A short spoken line about a tool the agent just started.</summary>
    public const string Tool = "tool";

    /// <summary>One finished, speakable sentence of the answer.</summary>
    public const string Say = "say";

    /// <summary>The turn is over; the phone goes back to listening.</summary>
    public const string Done = "done";

    /// <summary>The turn failed or was refused; <see cref="VoiceReply.Text"/> is already fit to speak.</summary>
    public const string Error = "error";

    /// <summary>A file to download and keep; <see cref="VoiceReply.File"/> says where. Not part of any turn.</summary>
    public const string File = "file";

    /// <summary>
    /// A line for the phone to speak at its next quiet moment, not part of any turn: e.g. a background job finished
    /// (docs/ReadMe_VoiceDriveConversation.md §6). Its TurnId is <c>notice-{id}</c>; <see cref="VoiceReply.Text"/> is ready to speak.
    /// </summary>
    public const string Notice = "notice";
}

/// <summary>
/// What the pairing QR code on Litos.Api's Voice page carries to the phone. The phone's own AWS
/// key is included only when the admin pasted it on that page; it is never stored on the PC.
/// </summary>
public sealed record VoicePairingPayload(
    int V,
    string RequestQueueUrl,
    string ReplyQueueUrl,
    string DeviceId,
    string? AccessKeyId,
    string? SecretAccessKey);

public static class VoiceProtocol
{
    public const int Version = 1;

    /// <summary>
    /// Live mode sends all of a journey's requests on session <c>ask-{journeyId}</c>: it is the Litos session its
    /// ask_litos turns run in (so Litos keeps context across a drive), and it tells the PC which journey is asking.
    /// The journey's conversation itself is kept as <c>s2s-{journeyId}</c> (see <see cref="VoiceCheckpoint"/>).
    /// </summary>
    public const string LiveSessionPrefix = "ask-";

    public static string LiveSessionId(string journeyId) => LiveSessionPrefix + journeyId;

    /// <summary>The journey id of a live-mode session id, or null for a classic drive's.</summary>
    public static string? LiveJourneyId(string sessionId) =>
        sessionId.StartsWith(LiveSessionPrefix, StringComparison.Ordinal) ? sessionId[LiveSessionPrefix.Length..] : null;

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize<T>(T message) => JsonSerializer.Serialize(message, JsonOptions);

    /// <summary>Null for anything that isn't a well-formed message of this shape, never an exception: a queue can always hold junk.</summary>
    public static T? TryDeserialize<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The AWS region a queue lives in, read from its URL (https://sqs.{region}.amazonaws.com/{account}/{name}),
    /// so neither side needs the region configured separately. Null if the URL isn't an SQS queue URL.
    /// </summary>
    public static string? RegionFromQueueUrl(string? queueUrl)
    {
        if (!Uri.TryCreate(queueUrl, UriKind.Absolute, out var uri))
            return null;

        var parts = uri.Host.Split('.');
        return parts.Length >= 4 && parts[0] == "sqs" && parts[^2] == "amazonaws" ? parts[1] : null;
    }
}
