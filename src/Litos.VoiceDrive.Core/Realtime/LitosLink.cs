using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Link;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>
/// Live mode's line to Litos on the PC, over the paired queues:
/// <list type="bullet">
/// <item>ask_litos: an <c>ask</c> in session <c>ask-{journey}</c>, carrying the conversation the PC hasn't saved yet,
/// so Litos always knows what was said (the PC puts it in front of the request); returns what Litos said.</item>
/// <item>checkpoints: the same conversation, saved to Litos's history between asks (<see cref="RunCheckpointsAsync"/>).</item>
/// <item>the profile: at the start of a drive, what Litos remembers about the driver (<see cref="GetProfileAsync"/>).</item>
/// <item>what Litos sends on its own: files (<see cref="FileArrived"/>) and notices, such as a background job finishing
/// (<see cref="NoticeArrived"/>). They belong to no request, so <see cref="RunInboxAsync"/> keeps reading the queue between
/// requests, standing by included, and every read passes them on.</item>
/// </list>
/// One request at a time; the live drive owns the replies queue while it runs, so any other reply is a leftover and is
/// dropped.
/// </summary>
public sealed class LitosLink(IPhoneQueue queue, string deviceId, JourneyLedger ledger, Action<string> log, TimeProvider? clock = null)
{
    /// <summary>The PC must acknowledge within this long, or it counts as not answering.</summary>
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>The whole answer must arrive within this long; the live model is waiting.</summary>
    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Litos's answer is cut at this length: the model only has to retell it.</summary>
    public const int MaxAnswerChars = 4000;

    readonly SemaphoreSlim _one = new(1, 1);
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The profile can take a Litos turn with memory searches; it is only useful early in the drive.</summary>
    public TimeSpan ProfileTimeout { get; init; } = TimeSpan.FromSeconds(90);

    // The profile request in flight. Its replies can arrive while an ask or checkpoint is reading the queue, so every
    // read passes them here (ReceiveAsync); all of this is touched only while holding _one.
    string? _profileTurn;
    bool _profileAcked;
    readonly SortedDictionary<int, string> _profileSaid = new();
    TaskCompletionSource<string?>? _profileDone;

    public JourneyLedger Ledger => ledger;

    /// <summary>A file Litos sent to the phone (send_to_phone); raised on the reading thread.</summary>
    public event Action<VoiceFile>? FileArrived;

    /// <summary>A line Litos wants the driver to hear, not part of any request (a background job finished); raised on the reading thread.</summary>
    public event Action<string>? NoticeArrived;

    /// <summary>The PC's links for a file the driver is sharing; raised on the reading thread.</summary>
    public event Action<VoiceUpload>? UploadArrived;

    /// <summary>
    /// How long one read waits while nothing else is using the queue. Short, because an ask that comes meanwhile waits for
    /// it to end (an SQS long poll can't be cut short without losing what it would have returned).
    /// </summary>
    public TimeSpan InboxPoll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Reads the replies queue for the whole drive while no ask, checkpoint or profile is, so files and notices from Litos
    /// arrive whenever they are sent: mid-conversation, or while standing by.
    /// </summary>
    public async Task RunInboxAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _one.WaitAsync(ct);
                try
                {
                    await ReceiveAsync(InboxPoll, ct); // anything left over after the files and notices is dropped
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log($"Reading Litos's messages failed ({ex.GetType().Name}); trying again.");
                    await Task.Delay(TimeSpan.FromSeconds(5), _clock, ct);
                }
                finally
                {
                    _one.Release();
                }
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct); // lets a waiting ask in
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Takes the files, notices and upload links out of a batch and passes them on; the rest are returned.</summary>
    IReadOnlyList<VoiceReply> TakeUnsolicited(IReadOnlyList<VoiceReply> replies)
    {
        if (!replies.Any(r => r.Type is VoiceReplyTypes.File or VoiceReplyTypes.Notice or VoiceReplyTypes.Upload)) return replies;
        var rest = new List<VoiceReply>(replies.Count);
        foreach (var reply in replies)
        {
            try
            {
                switch (reply.Type)
                {
                    case VoiceReplyTypes.File:
                        if (reply.File is { } file)
                        {
                            log($"File from Litos: {file.Name} ({file.Size:N0} bytes).");
                            FileArrived?.Invoke(file);
                        }
                        break;
                    case VoiceReplyTypes.Notice:
                        if (!string.IsNullOrWhiteSpace(reply.Text))
                        {
                            log($"Notice from Litos: {reply.Text}");
                            NoticeArrived?.Invoke(reply.Text.Trim());
                        }
                        break;
                    case VoiceReplyTypes.Upload:
                        if (reply.Upload is { } upload) UploadArrived?.Invoke(upload);
                        break;
                    default:
                        rest.Add(reply);
                        break;
                }
            }
            catch (Exception ex)
            {
                log($"Taking Litos's {reply.Type} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        return rest;
    }

    /// <summary>
    /// What Litos remembers about the driver, or null (memory has nothing, memory is off on the PC, or no answer). Doesn't
    /// hold up asks while it waits: it reads the queue in short turns.
    /// </summary>
    public async Task<string?> GetProfileAsync(CancellationToken ct)
    {
        var turnId = Guid.NewGuid().ToString("N");
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _one.WaitAsync(ct);
        try
        {
            await queue.SendAsync(VoiceRequest.Profile(deviceId, SessionId, turnId, _clock.GetUtcNow()), ct);
            _profileTurn = turnId;
            _profileAcked = false;
            _profileSaid.Clear();
            _profileDone = done;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log($"What Litos remembers: couldn't ask ({ex.GetType().Name}).");
            return null;
        }
        finally
        {
            _one.Release();
        }

        var started = _clock.GetTimestamp();
        try
        {
            while (!done.Task.IsCompleted)
            {
                var waited = _clock.GetElapsedTime(started);
                await _one.WaitAsync(ct);
                try
                {
                    if (done.Task.IsCompleted) break;
                    if (waited > ProfileTimeout || (!_profileAcked && waited > AckTimeout))
                    {
                        log("What Litos remembers: no answer from the PC.");
                        return null;
                    }
                    await ReceiveAsync(TimeSpan.FromSeconds(2), ct);
                }
                finally
                {
                    _one.Release();
                }
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct); // lets a waiting ask in
            }
            var profile = await done.Task;
            log(profile is null ? "Litos remembers nothing about you yet." : $"Litos remembers {profile.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length} things about you.");
            return profile;
        }
        finally
        {
            await _one.WaitAsync(CancellationToken.None);
            _profileTurn = null;
            _profileDone = null;
            _one.Release();
        }
    }

    /// <summary>Takes the profile's replies out of a batch (see <see cref="GetProfileAsync"/>); the rest are returned.</summary>
    IReadOnlyList<VoiceReply> TakeProfileReplies(IReadOnlyList<VoiceReply> replies)
    {
        if (_profileTurn is not { } turn || _profileDone is not { } done) return replies;
        var rest = new List<VoiceReply>(replies.Count);
        foreach (var reply in replies)
        {
            if (reply.TurnId != turn)
            {
                rest.Add(reply);
                continue;
            }
            _profileAcked = true;
            switch (reply.Type)
            {
                case VoiceReplyTypes.Say when !string.IsNullOrWhiteSpace(reply.Text):
                    _profileSaid[reply.Seq] = reply.Text!.Trim();
                    break;
                case VoiceReplyTypes.Error:
                    done.TrySetResult(null);
                    break;
                case VoiceReplyTypes.Done:
                    var text = string.Join("\n", _profileSaid.Values);
                    done.TrySetResult(text.Length > 0 ? Clip(text) : null);
                    break;
            }
        }
        return rest;
    }

    /// <summary>The Settings screen's Test during a drive (which owns the replies queue): the round trip, or null if the PC didn't answer.</summary>
    public async Task<TimeSpan?> PingAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var turnId = Guid.NewGuid().ToString("N");
            var started = _clock.GetTimestamp();
            await queue.SendAsync(VoiceRequest.Ping(deviceId, SessionId, turnId, _clock.GetUtcNow()), ct);
            while (_clock.GetElapsedTime(started) < AckTimeout)
            {
                var replies = await ReceiveAsync(AckTimeout - _clock.GetElapsedTime(started), ct);
                if (replies.Any(r => r.TurnId == turnId && r.Type == VoiceReplyTypes.Ack)) return _clock.GetElapsedTime(started);
            }
            return null;
        }
        finally
        {
            _one.Release();
        }
    }

    public string SessionId { get; } = VoiceProtocol.LiveSessionId(ledger.JourneyId);

    /// <summary>Litos's answer as plain text for the model; failures come back as a short explanation, never thrown (except cancellation).</summary>
    public async Task<string> AskAsync(string task, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var turnId = Guid.NewGuid().ToString("N");
            var context = ledger.Pending();
            try
            {
                await queue.SendAsync(VoiceRequest.Ask(deviceId, SessionId, turnId, task, background: false, _clock.GetUtcNow()) with { Checkpoint = context }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"Ask Litos: couldn't send ({ex.GetType().Name}).");
                return "Litos on the PC couldn't be reached (no network to it). Tell the driver you couldn't check.";
            }
            log(context is null ? "Asked Litos on the PC." : $"Asked Litos on the PC, with {context.Turns.Count} new lines of conversation.");

            var started = _clock.GetTimestamp();
            var acked = false;
            var said = new SortedDictionary<int, string>();
            {
                while (true)
                {
                    var elapsed = _clock.GetElapsedTime(started);
                    if (!acked && elapsed > AckTimeout)
                    {
                        log("Ask Litos: the PC didn't answer.");
                        return "Litos on the PC isn't answering right now (it may be off or offline). Tell the driver you couldn't check with Litos.";
                    }
                    if (elapsed > AnswerTimeout)
                    {
                        log("Ask Litos: no answer in time.");
                        var partial = string.Join(" ", said.Values);
                        return partial.Length > 0
                            ? "Litos was still working; what it had said so far: " + Clip(partial)
                            : "Litos is taking too long on this. Tell the driver it's still working and to ask again later.";
                    }
                    var replies = await ReceiveAsync((acked ? AnswerTimeout : AckTimeout) - elapsed, ct);
                    foreach (var reply in replies.Where(r => r.TurnId == turnId))
                    {
                        if (!acked)
                        {
                            acked = true;
                            if (context is not null) ledger.Acked(context.Turns[^1].Seq); // the PC saves the conversation before it acks
                        }
                        switch (reply.Type)
                        {
                            case VoiceReplyTypes.Say when !string.IsNullOrWhiteSpace(reply.Text):
                                said[reply.Seq] = reply.Text!.Trim();
                                break;
                            case VoiceReplyTypes.Error:
                                log("Ask Litos: Litos reported a problem.");
                                return "Litos couldn't do it: " + Clip(reply.Text ?? "unknown problem");
                            case VoiceReplyTypes.Done:
                                var answer = string.Join(" ", said.Values);
                                log($"Litos answered in {_clock.GetElapsedTime(started).TotalSeconds:0.0} s ({answer.Length} characters).");
                                return answer.Length > 0 ? Clip(answer) : "Litos finished but had nothing to say.";
                        }
                    }
                }
            }
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Saves the conversation the PC hasn't acknowledged into Litos's history. True if there was nothing to send or the PC
    /// acknowledged it; false if it didn't (the lines stay pending and go with the next checkpoint or ask).
    /// </summary>
    public async Task<bool> SendCheckpointAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            if (ledger.Pending() is not { } checkpoint) return true;
            var turnId = Guid.NewGuid().ToString("N");
            try
            {
                await queue.SendAsync(VoiceRequest.ForCheckpoint(deviceId, SessionId, turnId, checkpoint, _clock.GetUtcNow()), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"Conversation not saved to Litos yet ({ex.GetType().Name}); will try again.");
                return false;
            }
            var started = _clock.GetTimestamp();
            while (_clock.GetElapsedTime(started) < AckTimeout)
            {
                var replies = await ReceiveAsync(AckTimeout - _clock.GetElapsedTime(started), ct);
                if (replies.Any(r => r.TurnId == turnId && r.Type == VoiceReplyTypes.Ack))
                {
                    ledger.Acked(checkpoint.Turns[^1].Seq);
                    log($"Conversation saved to Litos ({checkpoint.Turns.Count} lines).");
                    return true;
                }
            }
            log("Conversation not saved to Litos yet (no answer from the PC); will try again.");
            return false;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Saves the conversation every <paramref name="interval"/> while the drive runs, and once more when it stops, so
    /// history has it even if nothing was asked of Litos.
    /// </summary>
    public async Task RunCheckpointsAsync(TimeSpan interval, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(interval, _clock, ct);
                if (ledger.HasUnsent) await SendCheckpointAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        if (!ledger.HasUnsent) return;
        using var last = new CancellationTokenSource(AckTimeout + TimeSpan.FromSeconds(3));
        try
        {
            await SendCheckpointAsync(last.Token);
        }
        catch (OperationCanceledException)
        {
            log("Conversation not saved to Litos before stopping.");
        }
    }

    /// <summary>
    /// One poll of at most <paramref name="within"/> (never more than SQS's 20 s); files, notices and the profile's replies
    /// are taken out.
    /// </summary>
    async Task<IReadOnlyList<VoiceReply>> ReceiveAsync(TimeSpan within, CancellationToken ct) =>
        TakeProfileReplies(TakeUnsolicited(await queue.ReceiveAsync(within > TimeSpan.FromSeconds(20) ? TimeSpan.FromSeconds(20) : within, ct)));

    static string Clip(string text) => text.Length <= MaxAnswerChars ? text : text[..MaxAnswerChars] + "…";
}
