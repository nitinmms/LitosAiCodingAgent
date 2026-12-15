using System.Collections.Concurrent;
using Litos.Api.Channels.Voice;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Tests.Fakes;

/// <summary>In-memory IVoiceQueue: tests put request bodies in and read the replies the bridge sent.</summary>
public sealed class FakeVoiceQueue : IVoiceQueue
{
    private readonly ConcurrentQueue<ReceivedVoiceMessage> _requests = new();
    private int _receipt;

    public ConcurrentQueue<(VoiceReply Reply, string SessionId)> Sent { get; } = new();
    public ConcurrentBag<string> Deleted { get; } = [];

    /// <summary>When set, every SendReplyAsync throws it (a network failure).</summary>
    public Exception? SendFailure { get; set; }

    public string? TestResult { get; set; }

    public void EnqueueRequest(VoiceRequest request) => EnqueueBody(VoiceProtocol.Serialize(request));

    public void EnqueueBody(string body) =>
        _requests.Enqueue(new ReceivedVoiceMessage(body, $"receipt-{Interlocked.Increment(ref _receipt)}"));

    public IReadOnlyList<VoiceReply> RepliesFor(string turnId) =>
        Sent.Select(s => s.Reply).Where(r => r.TurnId == turnId).OrderBy(r => r.Seq).ToList();

    public Task<IReadOnlyList<ReceivedVoiceMessage>> ReceiveRequestsAsync(CancellationToken ct)
    {
        var batch = new List<ReceivedVoiceMessage>();
        while (batch.Count < 10 && _requests.TryDequeue(out var message))
            batch.Add(message);
        return Task.FromResult<IReadOnlyList<ReceivedVoiceMessage>>(batch);
    }

    public Task DeleteRequestAsync(string receiptHandle, CancellationToken ct)
    {
        Deleted.Add(receiptHandle);
        return Task.CompletedTask;
    }

    public Task SendReplyAsync(VoiceReply reply, string sessionId, CancellationToken ct)
    {
        if (SendFailure is not null)
            throw SendFailure;
        Sent.Enqueue((reply, sessionId));
        return Task.CompletedTask;
    }

    public Task<string?> TestAsync(CancellationToken ct) => Task.FromResult(TestResult);
}
