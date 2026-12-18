using Amazon;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using Litos.VoiceDrive.Contracts;

namespace Litos.VoiceDrive.Core.Link;

/// <summary>The phone's side of the two FIFO queues: send requests, take replies.</summary>
public interface IPhoneQueue
{
    Task SendAsync(VoiceRequest request, CancellationToken ct);

    /// <summary>
    /// Long-polls the replies queue (up to 20 s) and returns what arrived, deleting every message it read,
    /// junk included: a reply is acted on at most once, and an unreadable one would otherwise come back forever.
    /// </summary>
    Task<IReadOnlyList<VoiceReply>> ReceiveAsync(CancellationToken ct);

    /// <summary>
    /// Like <see cref="ReceiveAsync(CancellationToken)"/>, but waits at most <paramref name="wait"/>. To wait less than a
    /// full long poll, use this rather than cancelling one: SQS doesn't notice an abandoned poll and hands the next reply
    /// to it, so the reply is lost, and on a FIFO queue the replies after it in its group are held back until it times out.
    /// </summary>
    async Task<IReadOnlyList<VoiceReply>> ReceiveAsync(TimeSpan wait, CancellationToken ct)
    {
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        poll.CancelAfter(wait > TimeSpan.Zero ? wait + TimeSpan.FromMilliseconds(100) : TimeSpan.FromMilliseconds(100));
        try
        {
            return await ReceiveAsync(poll.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }
}

public sealed class SqsPhoneQueue : IPhoneQueue, IDisposable
{
    readonly PhonePairing _pairing;
    readonly AmazonSQSClient _client;

    public SqsPhoneQueue(PhonePairing pairing)
        : this(pairing, new BasicAWSCredentials(pairing.AccessKeyId, pairing.SecretAccessKey))
    {
    }

    /// <summary>For the CLI, which reads the phone's key from a named AWS profile instead of a pairing code.</summary>
    public SqsPhoneQueue(PhonePairing pairing, AWSCredentials credentials)
    {
        _pairing = pairing;
        _client = new AmazonSQSClient(credentials, RegionEndpoint.GetBySystemName(pairing.Region));
    }

    public Task SendAsync(VoiceRequest request, CancellationToken ct) =>
        _client.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = _pairing.RequestQueueUrl,
            MessageBody = VoiceProtocol.Serialize(request),
            MessageGroupId = request.SessionId,
            MessageDeduplicationId = request.DeduplicationId,
        }, ct);

    public Task<IReadOnlyList<VoiceReply>> ReceiveAsync(CancellationToken ct) => ReceiveAsync(20, ct);

    /// <summary>A long poll SQS itself ends after <paramref name="wait"/> (whole seconds, 1–20), so none is abandoned.</summary>
    public Task<IReadOnlyList<VoiceReply>> ReceiveAsync(TimeSpan wait, CancellationToken ct) =>
        ReceiveAsync((int)Math.Clamp(Math.Ceiling(wait.TotalSeconds), 1, 20), ct);

    async Task<IReadOnlyList<VoiceReply>> ReceiveAsync(int waitSeconds, CancellationToken ct)
    {
        var response = await _client.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = _pairing.ReplyQueueUrl,
            WaitTimeSeconds = waitSeconds,
            MaxNumberOfMessages = 10,
        }, ct);

        var replies = new List<VoiceReply>();
        foreach (var message in response.Messages ?? [])
        {
            await _client.DeleteMessageAsync(_pairing.ReplyQueueUrl, message.ReceiptHandle, ct);
            if (VoiceProtocol.TryDeserialize<VoiceReply>(message.Body) is { V: VoiceProtocol.Version } reply)
                replies.Add(reply);
        }
        return replies;
    }

    public void Dispose() => _client.Dispose();
}
