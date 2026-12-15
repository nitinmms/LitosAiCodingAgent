using Litos.VoiceDrive.Contracts;

namespace Litos.VoiceDrive.Core.Link;

/// <summary>
/// What the phone keeps after scanning the pairing QR on Litos.Api's Voice page: the two queues, this phone's
/// device id and its own AWS key (the IAM user litos-voice-phone, which can only send requests and read replies).
/// The app stores it in SecureStorage, backed by the Android Keystore.
/// </summary>
public sealed record PhonePairing(
    string RequestQueueUrl,
    string ReplyQueueUrl,
    string DeviceId,
    string AccessKeyId,
    string SecretAccessKey,
    DateTimeOffset PairedAt)
{
    public string Region => VoiceProtocol.RegionFromQueueUrl(RequestQueueUrl)!;

    /// <summary>The key id with all but its last 4 characters hidden, for the settings screen.</summary>
    public string MaskedKeyId => AccessKeyId.Length <= 4 ? "****" : new string('*', AccessKeyId.Length - 4) + AccessKeyId[^4..];

    /// <summary>
    /// Reads a scanned pairing code. Returns null with a reason a person can act on when it isn't a usable
    /// Litos pairing code, rather than throwing: a camera can read any QR code.
    /// </summary>
    public static PhonePairing? FromQrText(string? text, DateTimeOffset now, out string? problem)
    {
        problem = null;
        var payload = string.IsNullOrWhiteSpace(text) ? null : VoiceProtocol.TryDeserialize<VoicePairingPayload>(text.Trim());
        if (payload is null || payload.RequestQueueUrl is null || payload.ReplyQueueUrl is null)
        {
            problem = "That isn't a Litos pairing code. On the PC, open the Litos admin page, then Voice, then Pair a phone.";
            return null;
        }
        if (payload.V != VoiceProtocol.Version)
        {
            problem = $"This pairing code is for a different version of Litos Voice Drive (code v{payload.V}, app v{VoiceProtocol.Version}). Update the app or Litos.";
            return null;
        }
        var requestRegion = VoiceProtocol.RegionFromQueueUrl(payload.RequestQueueUrl);
        var replyRegion = VoiceProtocol.RegionFromQueueUrl(payload.ReplyQueueUrl);
        if (requestRegion is null || replyRegion is null)
        {
            problem = "The queue addresses in this code aren't Amazon SQS queue URLs. Check the queues on the PC's Voice page.";
            return null;
        }
        if (requestRegion != replyRegion)
        {
            problem = $"The two queues are in different AWS regions ({requestRegion} and {replyRegion}). Create them in the same region.";
            return null;
        }
        if (string.IsNullOrWhiteSpace(payload.DeviceId))
        {
            problem = "This pairing code has no device id. Make a new code on the PC's Voice page.";
            return null;
        }
        if (string.IsNullOrWhiteSpace(payload.AccessKeyId) || string.IsNullOrWhiteSpace(payload.SecretAccessKey))
        {
            problem = "This code has no AWS key for the phone. On the PC's Voice page, fill in the phone's access key id and secret before showing the code.";
            return null;
        }
        return new PhonePairing(payload.RequestQueueUrl, payload.ReplyQueueUrl, payload.DeviceId,
            payload.AccessKeyId.Trim(), payload.SecretAccessKey.Trim(), now);
    }
}
