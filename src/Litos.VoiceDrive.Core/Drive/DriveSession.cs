using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Link;

namespace Litos.VoiceDrive.Core.Drive;

/// <summary>
/// One drive: from Start to Stop. Waits for the wake word (or the steering-wheel button), takes the question,
/// sends it to the PC and speaks the replies as they arrive, then listens for follow-ups before going back to
/// waiting. All timing rules of docs/ReadMe_VoiceDrive.md §5 live here; the audio is behind <see cref="IVoiceIo"/>.
/// </summary>
public sealed class DriveSession
{
    enum Trigger { WakeWord, Button }
    enum TurnOutcome { Answered, Interrupted, Failed }

    readonly IPhoneQueue _queue;
    readonly IVoiceIo _io;
    readonly DriveSettings _settings;
    readonly string _deviceId;
    readonly Action<string> _log;
    readonly ConcurrentDictionary<string, Channel<VoiceReply>> _inboxes = new();
    readonly object _gate = new();
    TaskCompletionSource _buttonWhileWaiting = NewSignal();
    CancellationTokenSource? _turnCts;
    DriveState _state = DriveState.Stopped;

    public DriveSession(IPhoneQueue queue, IVoiceIo io, DriveSettings settings, string deviceId, Action<string>? log = null)
    {
        _queue = queue;
        _io = io;
        _settings = settings;
        _deviceId = deviceId;
        _log = log ?? (_ => { });
    }

    /// <summary>A new session per drive (§6): the PC keeps one transcript per session.</summary>
    public string SessionId { get; } = "drive-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];

    public DriveState State { get { lock (_gate) return _state; } }

    /// <summary>Raised on whatever thread the change happened on.</summary>
    public event Action<DriveEvent>? Changed;

    /// <summary>
    /// The steering-wheel button or the screen's Talk/Interrupt button. While waiting: start listening, as if the
    /// wake word had been said. While sending, working or speaking: stop, cancel the turn on the PC and listen.
    /// Ignored while already listening.
    /// </summary>
    public void Press()
    {
        lock (_gate)
        {
            switch (_state)
            {
                case DriveState.Waiting:
                    _buttonWhileWaiting.TrySetResult();
                    break;
                case DriveState.Sending or DriveState.Working or DriveState.Speaking:
                    _turnCts?.Cancel();
                    break;
            }
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var poller = Task.Run(() => PollAsync(pollCts.Token), CancellationToken.None);
        _ = PingAsync(ct);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                SetState(DriveState.Waiting);
                try
                {
                    var trigger = await WaitForTriggerAsync(ct);
                    await ConverseAsync(trigger, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // One broken exchange, or a microphone that wouldn't open, must not end the drive.
                    _log($"Conversation failed: {ex.GetType().Name}: {ex.Message}");
                    await Task.Delay(_settings.PollRetryDelay, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            pollCts.Cancel();
            _io.ReleaseCarAudio();
            try { await poller; } catch (OperationCanceledException) { }
            SetState(DriveState.Stopped);
        }
    }

    /// <summary>Sends a ping and waits for its ack; raises PcOnline/PcOffline. Needs <see cref="RunAsync"/> running.</summary>
    public async Task<TimeSpan?> PingAsync(CancellationToken ct)
    {
        var turnId = NewTurnId();
        var inbox = OpenInbox(turnId);
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(_settings.SendAttempt);
            var clock = Stopwatch.StartNew();
            await _queue.SendAsync(VoiceRequest.Ping(_deviceId, SessionId, turnId, DateTimeOffset.UtcNow), attempt.Token);
            var reply = await ReadAsync(inbox, _settings.PingTimeout, ct);
            if (reply is null)
            {
                Raise(DriveEventKind.PcOffline);
                return null;
            }
            Raise(DriveEventKind.PcOnline, latency: clock.Elapsed);
            return clock.Elapsed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log($"Ping failed: {ex.GetType().Name}: {ex.Message}");
            Raise(DriveEventKind.PcOffline);
            return null;
        }
        finally
        {
            _inboxes.TryRemove(turnId, out _);
        }
    }

    async Task<Trigger> WaitForTriggerAsync(CancellationToken ct)
    {
        TaskCompletionSource button;
        lock (_gate)
        {
            if (_buttonWhileWaiting.Task.IsCompleted) _buttonWhileWaiting = NewSignal();
            button = _buttonWhileWaiting;
        }
        using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wake = _io.WaitForWakeWordAsync(wakeCts.Token);
        var first = await Task.WhenAny(wake, button.Task);
        if (first == wake)
        {
            await wake; // surfaces a broken wake-word engine, or the drive being stopped
            Raise(DriveEventKind.WakeWord);
            return Trigger.WakeWord;
        }
        wakeCts.Cancel();
        try { await wake; } catch (OperationCanceledException) { }
        ct.ThrowIfCancellationRequested();
        return Trigger.Button;
    }

    async Task ConverseAsync(Trigger trigger, CancellationToken ct)
    {
        string? text = null;
        if (trigger == Trigger.WakeWord)
        {
            SetState(DriveState.Listening);
            text = await _io.ListenAsync(ListenFrom.PhoneAfterWakeWord, _settings.AfterWakeWordStart, ct);
        }

        await _io.UseCarAudioAsync(ct);
        try
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                await SpeakAsync(SpokenLines.Yes, ct);
                SetState(DriveState.Listening);
                text = await _io.ListenAsync(ListenFrom.Car, _settings.ListenStart, ct);
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                await SpeakAsync(SpokenLines.DidNotCatch, ct);
                return;
            }

            while (true)
            {
                var outcome = await RunTurnAsync(text, ct);
                TimeSpan window;
                if (outcome == TurnOutcome.Interrupted) window = _settings.ListenStart;
                else if (outcome == TurnOutcome.Answered && _settings.FollowUpWindow > TimeSpan.Zero) window = _settings.FollowUpWindow;
                else break;

                SetState(DriveState.Listening);
                text = await _io.ListenAsync(ListenFrom.Car, window, ct);
                if (string.IsNullOrWhiteSpace(text)) break;
            }
        }
        finally
        {
            _io.ReleaseCarAudio();
        }
    }

    async Task<TurnOutcome> RunTurnAsync(string text, CancellationToken ct)
    {
        var turnId = NewTurnId();
        var inbox = OpenInbox(turnId);
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate) _turnCts = turnCts;
        Raise(DriveEventKind.You, text);
        try
        {
            SetState(DriveState.Sending);
            var request = VoiceRequest.Turn(_deviceId, SessionId, turnId, text, DateTimeOffset.UtcNow);
            if (!await SendWithRetryAsync(request, turnCts.Token)) return TurnOutcome.Failed;
            var sent = Stopwatch.StartNew();

            var reply = await ReadAsync(inbox, _settings.AckSoft, turnCts.Token);
            if (reply is null)
            {
                await NoticeAsync(SpokenLines.StillTrying, turnCts.Token);
                reply = await ReadAsync(inbox, Remaining(_settings.AckHard, sent), turnCts.Token);
                if (reply is null)
                {
                    await NoticeAsync(SpokenLines.NotAnswering, turnCts.Token);
                    return TurnOutcome.Failed;
                }
            }
            _io.PlayTone(DriveTone.Thinking);
            SetState(DriveState.Working);

            var lastSeq = -1;
            while (true)
            {
                if (reply is not null)
                {
                    if (reply.Seq > lastSeq)
                    {
                        lastSeq = reply.Seq;
                        switch (reply.Type)
                        {
                            case VoiceReplyTypes.Tool when !string.IsNullOrWhiteSpace(reply.Text):
                                Raise(DriveEventKind.Tool, reply.Text);
                                await SpeakAsync(reply.Text, turnCts.Token);
                                SetState(DriveState.Working);
                                break;
                            case VoiceReplyTypes.Say when !string.IsNullOrWhiteSpace(reply.Text):
                                Raise(DriveEventKind.Litos, reply.Text);
                                await SpeakAsync(reply.Text, turnCts.Token);
                                SetState(DriveState.Working);
                                break;
                            case VoiceReplyTypes.Error:
                                await NoticeAsync(reply.Text ?? "Sorry, something went wrong on the computer.", turnCts.Token);
                                return TurnOutcome.Answered;
                            case VoiceReplyTypes.Done:
                                return TurnOutcome.Answered;
                        }
                    }
                    else
                    {
                        _log($"Ignored repeated reply {reply.Type} seq {reply.Seq} for {turnId}.");
                    }
                }

                var left = Remaining(_settings.GiveUpAfter, sent);
                if (left <= TimeSpan.Zero)
                {
                    await NoticeAsync(SpokenLines.TakingAWhile, turnCts.Token);
                    return TurnOutcome.Failed;
                }
                reply = await ReadAsync(inbox, left < _settings.StillWorkingEvery ? left : _settings.StillWorkingEvery, turnCts.Token);
                if (reply is null && Remaining(_settings.GiveUpAfter, sent) > TimeSpan.Zero)
                    _io.PlayTone(DriveTone.StillWorking);
            }
        }
        catch (OperationCanceledException) when (turnCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The button: stop talking, tell the PC to stop too, then listen.
            Raise(DriveEventKind.Notice, "Stopped.");
            await SendCancelAsync(turnId, ct);
            return TurnOutcome.Interrupted;
        }
        finally
        {
            lock (_gate) _turnCts = null;
            _inboxes.TryRemove(turnId, out _);
        }
    }

    /// <summary>Retries with the same turn id, which the FIFO queue deduplicates, so a retry never runs a turn twice.</summary>
    async Task<bool> SendWithRetryAsync(VoiceRequest request, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var warned = false;
        while (true)
        {
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(_settings.SendAttempt);
                await _queue.SendAsync(request, attempt.Token);
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log($"Send failed after {started.Elapsed.TotalSeconds:0.0} s: {ex.GetType().Name}: {ex.Message}");
                if (!warned)
                {
                    warned = true;
                    await NoticeAsync(SpokenLines.SignalTrouble, ct);
                }
                if (started.Elapsed >= _settings.SendGiveUp)
                {
                    await NoticeAsync(SpokenLines.CouldNotSend, ct);
                    return false;
                }
                await Task.Delay(_settings.SendRetryDelay, ct);
            }
        }
    }

    async Task SendCancelAsync(string turnId, CancellationToken ct)
    {
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(_settings.SendAttempt);
            await _queue.SendAsync(VoiceRequest.Cancel(_deviceId, SessionId, turnId, DateTimeOffset.UtcNow), attempt.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log($"Cancel didn't reach the PC: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Takes replies off the queue for the whole drive and hands each to the turn (or ping) waiting for it.</summary>
    async Task PollAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var reply in await _queue.ReceiveAsync(ct))
                {
                    if (_inboxes.TryGetValue(reply.TurnId, out var inbox)) inbox.Writer.TryWrite(reply);
                    else _log($"Dropped {reply.Type} for {reply.TurnId}: no longer waiting for that turn.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log($"Receiving replies failed: {ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(_settings.PollRetryDelay, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    async Task SpeakAsync(string text, CancellationToken ct)
    {
        SetState(DriveState.Speaking);
        await _io.SpeakAsync(text, ct);
    }

    async Task NoticeAsync(string text, CancellationToken ct)
    {
        Raise(DriveEventKind.Notice, text);
        await SpeakAsync(text, ct);
    }

    static async Task<VoiceReply?> ReadAsync(Channel<VoiceReply> inbox, TimeSpan timeout, CancellationToken ct)
    {
        if (inbox.Reader.TryRead(out var ready)) return ready;
        if (timeout <= TimeSpan.Zero) return null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            return await inbox.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    Channel<VoiceReply> OpenInbox(string turnId)
    {
        var inbox = Channel.CreateUnbounded<VoiceReply>();
        _inboxes[turnId] = inbox;
        return inbox;
    }

    static TimeSpan Remaining(TimeSpan limit, Stopwatch since) => limit - since.Elapsed;

    static string NewTurnId() => Guid.NewGuid().ToString("N");

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    void SetState(DriveState state)
    {
        lock (_gate)
        {
            if (_state == state) return;
            _state = state;
        }
        Raise(DriveEventKind.State, state: state);
    }

    void Raise(DriveEventKind kind, string? text = null, DriveState? state = null, TimeSpan? latency = null)
    {
        try
        {
            Changed?.Invoke(new DriveEvent(DateTimeOffset.Now, kind, text, state, latency));
        }
        catch (Exception ex)
        {
            _log($"A DriveSession listener threw: {ex.Message}");
        }
    }
}
