using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Channels.Voice;

public enum VoiceRequestVerdict
{
    Accept,
    Malformed,
    WrongVersion,
    UnknownDevice,
    Stale,
}

/// <summary>
/// Decides whether a request taken off the queue may run (docs/ReadMe_VoiceDrive.md §5 timing
/// rules, §12). The stale check matters most: the queue's 60 s retention is the first guard, this
/// is the second, so a command can never run when the PC wakes up hours after it was spoken.
/// A live-mode checkpoint the PC missed is not lost to this: the phone keeps it and resends it, freshly stamped,
/// until it is acked (docs/ReadMe_VoiceDrive_S2S.md §8.1).
/// </summary>
public static class VoiceRequestFilter
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    public static VoiceRequestVerdict Classify(VoiceRequest? request, VoiceConfig config, DateTimeOffset now)
    {
        if (request is null
            || string.IsNullOrWhiteSpace(request.DeviceId)
            || string.IsNullOrWhiteSpace(request.SessionId)
            || string.IsNullOrWhiteSpace(request.TurnId))
            return VoiceRequestVerdict.Malformed;

        if (request.V != VoiceProtocol.Version)
            return VoiceRequestVerdict.WrongVersion;

        var wellFormed = request.Type switch
        {
            VoiceRequestTypes.Turn => !string.IsNullOrWhiteSpace(request.Text),
            // An ask may carry the conversation since the last checkpoint; it must be well formed and for this journey.
            VoiceRequestTypes.Ask => !string.IsNullOrWhiteSpace(request.Text)
                && (request.Checkpoint is not { } context
                    || (S2sHistoryIngest.IsValid(context) && context.JourneyId == VoiceProtocol.LiveJourneyId(request.SessionId))),
            VoiceRequestTypes.Cancel or VoiceRequestTypes.Ping or VoiceRequestTypes.Recall => true,
            VoiceRequestTypes.Checkpoint => request.Checkpoint is { } cp && S2sHistoryIngest.IsValid(cp),
            VoiceRequestTypes.Profile => VoiceProtocol.LiveJourneyId(request.SessionId) is { Length: > 0 } journey && S2sHistoryIngest.IsValidJourneyId(journey),
            VoiceRequestTypes.ShareUpload or VoiceRequestTypes.ShareReady => request.Share is { } share
                && Guid.TryParseExact(share.FileId, "N", out _) // it becomes part of an S3 key
                && !string.IsNullOrWhiteSpace(share.Name) && share.Name.Length <= 300
                && share.Size is > 0 and <= VoiceShare.MaxSize,
            _ => false,
        };
        if (!wellFormed)
            return VoiceRequestVerdict.Malformed;

        if (!config.IsPaired(request.DeviceId))
            return VoiceRequestVerdict.UnknownDevice;

        // Both directions: a phone clock far ahead of the PC's is as untrustworthy as an old message.
        var age = now - request.SentAt;
        if (age > MaxAge || age < -MaxAge)
            return VoiceRequestVerdict.Stale;

        return VoiceRequestVerdict.Accept;
    }
}
