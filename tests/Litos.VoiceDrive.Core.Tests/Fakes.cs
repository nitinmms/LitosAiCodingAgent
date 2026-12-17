using System.Collections.Concurrent;
using System.Threading.Channels;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>
/// The PC end of the queues, scripted: <see cref="Respond"/> decides what comes back for each request.
/// Replies are delivered through a long-poll-like <see cref="ReceiveAsync"/>.
/// </summary>
sealed class FakePhoneQueue : IPhoneQueue
{
    readonly Channel<VoiceReply> _replies = Channel.CreateUnbounded<VoiceReply>();
    readonly ConcurrentQueue<VoiceRequest> _sent = new();
    readonly ConcurrentQueue<VoiceRequest> _attempted = new();
    int _attempts;

    /// <summary>Called for every successfully sent request; the default acks pings and answers turns with "done".</summary>
    public Func<VoiceRequest, FakePhoneQueue, Task> Respond { get; set; } = (request, queue) =>
    {
        queue.Reply(request.TurnId, VoiceReplyTypes.Ack, 0);
        if (request.Type == VoiceRequestTypes.Turn) queue.Reply(request.TurnId, VoiceReplyTypes.Done, 1);
        return Task.CompletedTask;
    };

    /// <summary>Send attempts (1-based) that throw, as a dead mobile signal would.</summary>
    public HashSet<int> FailingAttempts { get; } = new();

    public IReadOnlyList<VoiceRequest> Sent => _sent.ToArray();
    public IEnumerable<VoiceRequest> Turns => Sent.Where(r => r.Type == VoiceRequestTypes.Turn);
    public int Attempts => _attempts;

    /// <summary>Every send attempt, failed ones included.</summary>
    public IReadOnlyList<VoiceRequest> Attempted => _attempted.ToArray();

    public void Reply(string turnId, string type, int seq, string? text = null) =>
        _replies.Writer.TryWrite(new VoiceReply(VoiceProtocol.Version, type, turnId, seq, text));

    public void Reply(VoiceReply reply) => _replies.Writer.TryWrite(reply);

    public async Task SendAsync(VoiceRequest request, CancellationToken ct)
    {
        var attempt = Interlocked.Increment(ref _attempts);
        _attempted.Enqueue(request);
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        if (FailingAttempts.Contains(attempt)) throw new HttpRequestException("no signal");
        _sent.Enqueue(request);
        _ = Task.Run(() => Respond(request, this));
    }

    public async Task<IReadOnlyList<VoiceReply>> ReceiveAsync(CancellationToken ct)
    {
        var first = await _replies.Reader.ReadAsync(ct);
        var batch = new List<VoiceReply> { first };
        while (batch.Count < 10 && _replies.Reader.TryRead(out var more)) batch.Add(more);
        return batch;
    }
}

/// <summary>Scripted ears and mouth. Everything said and done is recorded in <see cref="Script"/>, in order.</summary>
sealed class FakeVoiceIo : IVoiceIo
{
    readonly Channel<bool> _wakeWords = Channel.CreateUnbounded<bool>();
    readonly Channel<bool> _bargeIns = Channel.CreateUnbounded<bool>();
    readonly ConcurrentQueue<string?> _utterances = new();
    readonly ConcurrentQueue<string> _script = new();
    volatile bool _carOn;

    /// <summary>How long each spoken line takes.</summary>
    public TimeSpan SpeakTime { get; set; } = TimeSpan.FromMilliseconds(5);

    public IReadOnlyList<string> Script => _script.ToArray();
    public IEnumerable<string> Spoken => Script.Where(s => s.StartsWith("say: ")).Select(s => s[5..]);
    public bool CarOn => _carOn;
    public int WakeWaits;

    public void SayWakeWord() => _wakeWords.Writer.TryWrite(true);

    /// <summary>The wake word while a turn is running (barge-in).</summary>
    public void SayWakeWordWhileLitosTalks() => _bargeIns.Writer.TryWrite(true);

    public async Task WaitForBargeInAsync(CancellationToken ct)
    {
        await _bargeIns.Reader.ReadAsync(ct);
        _script.Enqueue("barge-in");
    }

    /// <summary>In <see cref="WillHear"/>: that listen finds speech recognition can't start.</summary>
    public const string Broken = "<speech recognition broken>";

    /// <summary>What the next ListenAsync calls hear, in order; null = silence. With none queued, it hears silence.</summary>
    public void WillHear(params string?[] utterances)
    {
        foreach (var u in utterances) _utterances.Enqueue(u);
    }

    /// <summary>The next WaitForWakeWordAsync throws this, as a microphone that won't open would.</summary>
    public Exception? WakeFailure { get; set; }

    public async Task WaitForWakeWordAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref WakeWaits);
        if (WakeFailure is { } failure)
        {
            WakeFailure = null;
            throw failure;
        }
        await _wakeWords.Reader.ReadAsync(ct);
        _script.Enqueue("wake");
    }

    IReadOnlyList<string> _hints = [];
    readonly ConcurrentQueue<IReadOnlyList<string>> _hintsPerListen = new();

    /// <summary>The hints in force at each listen, in order.</summary>
    public IReadOnlyList<IReadOnlyList<string>> HintsPerListen => _hintsPerListen.ToArray();

    public void UseSpeechHints(IReadOnlyList<string> hints) => _hints = hints;

    public async Task<string?> ListenAsync(ListenFrom from, TimeSpan startTimeout, CancellationToken ct)
    {
        _hintsPerListen.Enqueue(_hints);
        if (_utterances.TryDequeue(out var heard))
        {
            if (heard == Broken)
            {
                _script.Enqueue($"listen {from}: (broken)");
                throw new SpeechUnavailableException("test");
            }
            _script.Enqueue($"listen {from}: {heard ?? "(silence)"}");
            if (heard is null) await Task.Delay(startTimeout, ct);
            return heard;
        }
        _script.Enqueue($"listen {from}: (silence)");
        await Task.Delay(startTimeout, ct);
        return null;
    }

    public async Task SpeakAsync(string text, CancellationToken ct)
    {
        _script.Enqueue("say: " + text);
        try
        {
            await Task.Delay(SpeakTime, ct);
        }
        catch (OperationCanceledException)
        {
            _script.Enqueue("speech cut off");
            throw;
        }
    }

    public Task UseCarAudioAsync(CancellationToken ct)
    {
        if (!_carOn) _script.Enqueue("car on");
        _carOn = true;
        return Task.CompletedTask;
    }

    public void ReleaseCarAudio()
    {
        if (_carOn) _script.Enqueue("car off");
        _carOn = false;
    }

    public void PlayTone(DriveTone tone) => _script.Enqueue("tone " + tone);
}

static class Wait
{
    public static async Task Until(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Timed out waiting until " + what);
            await Task.Delay(5);
        }
    }
}
