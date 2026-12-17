using System.Text.Json;
using System.Text.Json.Serialization;

namespace Litos.VoiceDrive.Contracts;

/// <summary>
/// Phone → PC, on the requests queue (docs/ReadMe_VoiceDrive.md §5). One record for every
/// <see cref="VoiceRequestTypes"/> value; <see cref="Text"/> is only set for a turn.
/// </summary>
public sealed record VoiceRequest(
    int V,
    string Type,
    string DeviceId,
    string SessionId,
    string TurnId,
    string? Text,
    DateTimeOffset SentAt)
{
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
}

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
