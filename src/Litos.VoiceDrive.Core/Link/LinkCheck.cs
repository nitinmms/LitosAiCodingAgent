using System.Diagnostics;
using Litos.VoiceDrive.Contracts;

namespace Litos.VoiceDrive.Core.Link;

/// <summary>
/// The Settings screen's "Test" button when no drive is running: one ping, waiting for its ack.
/// (During a drive, <see cref="Drive.DriveSession.PingAsync"/> is used instead, as the drive owns the replies queue.)
/// </summary>
public static class LinkCheck
{
    /// <summary>Round-trip time, or null if the PC didn't answer in time. Send failures throw.</summary>
    public static async Task<TimeSpan?> PingAsync(IPhoneQueue queue, string deviceId, TimeSpan timeout, CancellationToken ct)
    {
        var turnId = Guid.NewGuid().ToString("N");
        var sessionId = "check-" + turnId[..8];
        var clock = Stopwatch.StartNew();
        await queue.SendAsync(VoiceRequest.Ping(deviceId, sessionId, turnId, DateTimeOffset.UtcNow), ct);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            while (true)
            {
                // Anything else on the queue is a leftover from an earlier drive; reading it also clears it.
                var replies = await queue.ReceiveAsync(wait.Token);
                if (replies.Any(r => r.TurnId == turnId && r.Type == VoiceReplyTypes.Ack)) return clock.Elapsed;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
