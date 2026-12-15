using System.Collections.Concurrent;
using Amazon;
using Amazon.SQS;
using Amazon.SQS.Model;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Channels.Voice;

public sealed record ReceivedVoiceMessage(string Body, string ReceiptHandle);

/// <summary>
/// The two queues as the bridge sees them: read and delete requests, send replies. Kept this small
/// so the bridge and driver are tested against an in-memory fake, never real SQS.
/// </summary>
public interface IVoiceQueue
{
    /// <summary>Long-polls the requests queue; returns an empty list when nothing arrived in the wait time.</summary>
    Task<IReadOnlyList<ReceivedVoiceMessage>> ReceiveRequestsAsync(CancellationToken ct);

    Task DeleteRequestAsync(string receiptHandle, CancellationToken ct);

    /// <summary>Sends one reply; <paramref name="sessionId"/> is the FIFO group, so one session's replies stay in order.</summary>
    Task SendReplyAsync(VoiceReply reply, string sessionId, CancellationToken ct);

    /// <summary>Checks both queues exist and this PC's key can reach them. Null when fine, else a message for the admin page.</summary>
    Task<string?> TestAsync(CancellationToken ct);
}

/// <summary>
/// IVoiceQueue over AWS SQS. Queue URLs are read from VoiceConfigStore on every call, so changing
/// them on the Voice page takes effect without a restart; the region is read from the URL. The
/// AWS key is the litos-voice-pc user's, passed in explicitly (VoiceAwsCredentials), never the
/// SDK's default chain (docs/ReadMe_VoiceDrive.md §10).
/// </summary>
public sealed class SqsVoiceQueue(VoiceConfigStore store, Amazon.Runtime.AWSCredentials credentials) : IVoiceQueue, IDisposable
{
    private const int WaitTimeSeconds = 20;
    private const int MaxMessages = 10;

    private readonly ConcurrentDictionary<string, AmazonSQSClient> _clients = new();

    public async Task<IReadOnlyList<ReceivedVoiceMessage>> ReceiveRequestsAsync(CancellationToken ct)
    {
        var url = RequireUrl(store.Current.RequestQueueUrl);
        var response = await ClientFor(url).ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = url,
            WaitTimeSeconds = WaitTimeSeconds,
            MaxNumberOfMessages = MaxMessages,
        }, ct);

        // SDK v4 leaves collections null rather than empty when nothing came back.
        return response.Messages is { } messages
            ? messages.Select(m => new ReceivedVoiceMessage(m.Body, m.ReceiptHandle)).ToList()
            : [];
    }

    public Task DeleteRequestAsync(string receiptHandle, CancellationToken ct)
    {
        var url = RequireUrl(store.Current.RequestQueueUrl);
        return ClientFor(url).DeleteMessageAsync(url, receiptHandle, ct);
    }

    public Task SendReplyAsync(VoiceReply reply, string sessionId, CancellationToken ct)
    {
        var url = RequireUrl(store.Current.ReplyQueueUrl);
        return ClientFor(url).SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = url,
            MessageBody = VoiceProtocol.Serialize(reply),
            MessageGroupId = sessionId,
            MessageDeduplicationId = reply.DeduplicationId,
        }, ct);
    }

    public async Task<string?> TestAsync(CancellationToken ct)
    {
        var config = store.Current;
        if (!config.QueuesConfigured)
            return "Both queue URLs must be set, in the form https://sqs.<region>.amazonaws.com/<account>/<name>.fifo.";

        foreach (var (label, url) in new[] { ("Requests", config.RequestQueueUrl!), ("Replies", config.ReplyQueueUrl!) })
        {
            try
            {
                var attributes = await ClientFor(url).GetQueueAttributesAsync(
                    new GetQueueAttributesRequest { QueueUrl = url, AttributeNames = ["FifoQueue"] }, ct);
                if (attributes.Attributes?.GetValueOrDefault("FifoQueue") != "true")
                    return $"{label} queue is not a FIFO queue.";
            }
            catch (AmazonSQSException ex)
            {
                return $"{label} queue: {ex.Message}";
            }
            catch (Amazon.Runtime.AmazonClientException ex)
            {
                return $"{label} queue: {ex.Message}";
            }
        }

        return null;
    }

    private AmazonSQSClient ClientFor(string queueUrl)
    {
        var region = VoiceProtocol.RegionFromQueueUrl(queueUrl)!;
        return _clients.GetOrAdd(region, r => new AmazonSQSClient(credentials, RegionEndpoint.GetBySystemName(r)));
    }

    private static string RequireUrl(string? url) =>
        VoiceProtocol.RegionFromQueueUrl(url) is not null
            ? url!
            : throw new InvalidOperationException("Voice queue URLs are not configured.");

    public void Dispose()
    {
        foreach (var client in _clients.Values)
            client.Dispose();
    }
}
