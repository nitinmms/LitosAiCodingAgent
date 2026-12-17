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
    enum Trigger { WakeWord, Button, Announcement }
    enum TurnOutcome { Answered, Interrupted, Failed }

    readonly IPhoneQueue _queue;
    readonly IVoiceIo _io;
    readonly DriveSettings _settings;
    readonly string _deviceId;
    readonly Action<string> _log;
    readonly Action<VoiceFile>? _onFile;
    readonly ConcurrentQueue<string> _announcements = new();
    readonly ConcurrentDictionary<string, Channel<VoiceReply>> _inboxes = new();
    readonly object _gate = new();
    TaskCompletionSource _buttonWhileWaiting = NewSignal();
    TaskCompletionSource _announced = NewSignal();
    CancellationTokenSource? _turnCts;
    CancellationTokenSource? _conversationCts;
    CancellationToken _driveCt;
    bool _onCall;
    TaskCompletionSource _callEnded = NewSignal();
    DriveState _state = DriveState.Stopped;
    /// <summary>The current question is in Hindi or Hinglish: the phone's own fillers follow.</summary>
    bool _hindi;
    int _lineTurn;
    /// <summary>The driver has been told speech recognition isn't working; until a listen works again, a tone will do.</summary>
    bool _speechBrokenSaid;
    /// <summary>Names from Litos's answers, for the recogniser.</summary>
    readonly SpeechHints _hints = new();

    /// <param name="onFile">Called (on the polling thread; must not block) for every <c>file</c> reply: a file Litos
    /// sent to the phone. Files belong to no turn, so they are handed over whenever they arrive.</param>
    public DriveSession(IPhoneQueue queue, IVoiceIo io, DriveSettings settings, string deviceId, Action<string>? log = null,
        Action<VoiceFile>? onFile = null)
    {
        _queue = queue;
        _io = io;
        _settings = settings;
        _deviceId = deviceId;
        _log = log ?? (_ => { });
        _onFile = onFile;
    }

    /// <summary>
    /// Something the phone should say on its own at the next quiet moment, e.g. "I've saved … to your phone": straight
    /// away while waiting for the wake word, after the current answer during a conversation, and after a phone call.
    /// </summary>
    public void Announce(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _announcements.Enqueue(text);
        lock (_gate) _announced.TrySetResult();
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

    /// <summary>True between <see cref="CallStarted"/> and <see cref="CallEnded"/>.</summary>
    public bool OnCall { get { lock (_gate) return _onCall; } }

    /// <summary>
    /// A phone call is ringing or in progress. Whatever the drive was doing stops at once: speech and listening are
    /// cut, the PC is told to cancel the turn, and the car's hands-free link is let go so the call can have it.
    /// Nothing listens, not even for the wake word, until <see cref="CallEnded"/>. A repeat call is a no-op.
    /// </summary>
    public void CallStarted()
    {
        lock (_gate)
        {
            if (_onCall) return;
            _onCall = true;
            _callEnded = NewSignal();
            _conversationCts?.Cancel();
        }
        _log("Phone call: Litos paused.");
    }

    /// <summary>The call is over: back to waiting for the wake word. A no-op if no call was going on.</summary>
    public void CallEnded()
    {
        TaskCompletionSource ended;
        lock (_gate)
        {
            if (!_onCall) return;
            _onCall = false;
            ended = _callEnded;
        }
        _log("Phone call ended: waiting for the wake word again.");
        ended.TrySetResult();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _driveCt = ct;
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var poller = Task.Run(() => PollAsync(pollCts.Token), CancellationToken.None);
        _ = PingAsync(ct);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                SetState(DriveState.Waiting);
                await WaitWhileOnCallAsync(ct);
                using var conversation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (_gate)
                {
                    _conversationCts = conversation;
                    if (_onCall) conversation.Cancel(); // a call that began between the two lines above
                }
                try
                {
                    var trigger = await WaitForTriggerAsync(conversation.Token);
                    await ConverseAsync(trigger, conversation.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && conversation.IsCancellationRequested)
                {
                    // A phone call cut in (CallStarted); the loop now waits for it to end.
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // One broken exchange, or a microphone that wouldn't open, must not end the drive.
                    _log($"Conversation failed: {ex.GetType().Name}: {ex.Message}");
                    await Task.Delay(_settings.PollRetryDelay, ct);
                }
                finally
                {
                    lock (_gate) _conversationCts = null;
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

    async Task WaitWhileOnCallAsync(CancellationToken ct)
    {
        Task ended;
        lock (_gate)
        {
            if (!_onCall) return;
            ended = _callEnded.Task;
        }
        Raise(DriveEventKind.Notice, SpokenLines.PausedForCall);
        await ended.WaitAsync(ct);
    }

    async Task<Trigger> WaitForTriggerAsync(CancellationToken ct)
    {
        TaskCompletionSource button;
        Task announced;
        lock (_gate)
        {
            if (_buttonWhileWaiting.Task.IsCompleted) _buttonWhileWaiting = NewSignal();
            button = _buttonWhileWaiting;
            if (_announced.Task.IsCompleted) _announced = NewSignal();
            announced = _announcements.IsEmpty ? _announced.Task : Task.CompletedTask;
        }
        if (announced.IsCompleted) return Trigger.Announcement;
        using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wake = _io.WaitForWakeWordAsync(wakeCts.Token);
        var first = await Task.WhenAny(wake, button.Task, announced);
        if (first == wake)
        {
            await wake; // surfaces a broken wake-word engine, or the drive being stopped
            Raise(DriveEventKind.WakeWord);
            return Trigger.WakeWord;
        }
        wakeCts.Cancel();
        try { await wake; } catch (OperationCanceledException) { }
        ct.ThrowIfCancellationRequested();
        return first == announced ? Trigger.Announcement : Trigger.Button;
    }

    async Task ConverseAsync(Trigger trigger, CancellationToken ct)
    {
        string? text = null;
        var unavailable = false;
        if (trigger == Trigger.WakeWord)
        {
            SetState(DriveState.Listening);
            try
            {
                text = await ListenAsync(ListenFrom.PhoneAfterWakeWord, _settings.AfterWakeWordStart, ct);
                if (text is not null) text = WakePhrase.Strip(text); // "hey Jarvis hey Jarvis": still waiting for the question
            }
            catch (SpeechUnavailableException)
            {
                unavailable = true;
            }
        }

        await _io.UseCarAudioAsync(ct);
        try
        {
            if (trigger == Trigger.Announcement)
            {
                await SpeakAnnouncementsAsync(ct);
                return;
            }
            try
            {
                if (unavailable) throw new SpeechUnavailableException("after the wake word");
                if (string.IsNullOrWhiteSpace(text))
                {
                    await NoticeAsync(SpokenLines.Yes, ct);
                    SetState(DriveState.Listening);
                    text = await ListenInCarAsync(_settings.ListenStart, ct);
                }
                if (string.IsNullOrWhiteSpace(text))
                {
                    await NoticeAsync(SpokenLines.DidNotCatch, ct);
                    return;
                }
                if (StopPhrase.Matches(text))
                {
                    await NoticeAsync(SpokenLines.Okay, ct);
                    return;
                }

                while (true)
                {
                    var outcome = await RunTurnAsync(text, ct);
                    await SpeakAnnouncementsAsync(ct);
                    TimeSpan window;
                    if (outcome == TurnOutcome.Interrupted) window = _settings.ListenStart;
                    else if (outcome == TurnOutcome.Answered && _settings.FollowUpWindow > TimeSpan.Zero) window = _settings.FollowUpWindow;
                    else break;

                    SetState(DriveState.Listening);
                    text = await ListenInCarAsync(window, ct);
                    if (string.IsNullOrWhiteSpace(text)) break;
                    if (StopPhrase.Matches(text))
                    {
                        // "Stop" / "never mind" after an answer or a barge-in: end the conversation, don't ask Litos.
                        await NoticeAsync(SpokenLines.Okay, ct);
                        break;
                    }
                }
            }
            catch (SpeechUnavailableException)
            {
                await SayListeningIsBrokenAsync(ct);
            }
        }
        finally
        {
            _io.ReleaseCarAudio();
        }
    }

    /// <summary>
    /// Listens on the car for a question. Hearing only the wake word ("hey Jarvis" while already listening) gets a
    /// "Yes?" from the phone and one more listen, instead of going to Litos as the question.
    /// </summary>
    async Task<string?> ListenInCarAsync(TimeSpan window, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var heard = await ListenAsync(ListenFrom.Car, window, ct);
            if (string.IsNullOrWhiteSpace(heard)) return null;
            var question = WakePhrase.Strip(heard);
            if (question.Length > 0) return question;
            if (attempt > 0) return null;
            await NoticeAsync(SpokenLines.Yes, ct);
            SetState(DriveState.Listening);
            window = _settings.ListenStart;
        }
    }

    /// <summary><see cref="IVoiceIo.ListenAsync"/>, remembering whether speech recognition works, so a breakdown is announced once.</summary>
    async Task<string?> ListenAsync(ListenFrom from, TimeSpan startTimeout, CancellationToken ct)
    {
        _io.UseSpeechHints(_hints.Current);
        try
        {
            var heard = await _io.ListenAsync(from, startTimeout, ct);
            lock (_gate) _speechBrokenSaid = false;
            return heard;
        }
        catch (SpeechUnavailableException ex)
        {
            _log(ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Speech recognition can't start (2026-12-17: the wake word worked, then "Yes?", "Sorry, I didn't catch that" and
    /// silence, every time). Said once; after that a short tone, so the phone never just goes quiet.
    /// </summary>
    async Task SayListeningIsBrokenAsync(CancellationToken ct)
    {
        bool first;
        lock (_gate)
        {
            first = !_speechBrokenSaid;
            _speechBrokenSaid = true;
        }
        if (first)
        {
            await NoticeAsync(SpokenLines.SpeechUnavailable, ct);
            return;
        }
        Raise(DriveEventKind.Notice, "Speech recognition still isn't working.");
        _io.PlayTone(DriveTone.Unavailable);
        await Task.Delay(600, ct); // let the tone play before the car audio is released
    }

    async Task<TurnOutcome> RunTurnAsync(string text, CancellationToken ct)
    {
        var turnId = NewTurnId();
        var inbox = OpenInbox(turnId);
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate) _turnCts = turnCts;
        Raise(DriveEventKind.You, text);

        // Barge-in (§5.4): the wake word during the turn cuts Litos off, as the Talk button does.
        var bargedIn = 0;
        using var bargeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var barge = Task.Run(async () =>
        {
            try
            {
                await _io.WaitForBargeInAsync(bargeCts.Token);
                _log("Wake word while Litos was talking: interrupting.");
                Interlocked.Exchange(ref bargedIn, 1);
                turnCts.Cancel();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log($"Listening for the wake word during the answer failed: {ex.Message}"); }
        });
        try
        {
            SetState(DriveState.Sending);
            var request = VoiceRequest.Turn(_deviceId, SessionId, turnId, text, DateTimeOffset.UtcNow);
            if (!await SendWithRetryAsync(request, turnCts.Token)) return TurnOutcome.Failed;
            var sent = Stopwatch.StartNew();
            // The phone's own lines follow the language of the question (2026-12-17: an English question after a Hindi
            // answer got "अभी देखता हूँ।").
            var hindiQuestion = Hinglish.LooksHindi(text);
            lock (_gate) _hindi = hindiQuestion;

            // docs/ReadMe_VoiceDriveConversation.md §5.1: something audible within about 1.5 s, and no long silences.
            var acked = false;
            var warnedNoAck = false;
            TimeSpan? fillerDue = _settings.FillerAfter > TimeSpan.Zero ? _settings.FillerAfter : null;
            var lastSound = TimeSpan.Zero; // since `sent`
            var quietGaps = 0;
            var lastSeq = -1;

            while (true)
            {
                var deadline = fillerDue ?? _settings.GiveUpAfter;
                deadline = acked
                    ? Min(deadline, Min(lastSound + _settings.StillWorkingEvery, _settings.GiveUpAfter))
                    : Min(deadline, warnedNoAck ? _settings.AckHard : _settings.AckSoft);
                var reply = await ReadAsync(inbox, deadline - sent.Elapsed, turnCts.Token);

                if (reply is not null)
                {
                    if (!acked)
                    {
                        acked = true;
                        _io.PlayTone(DriveTone.Thinking);
                        SetState(DriveState.Working);
                    }
                    lastSound = sent.Elapsed;
                    if (reply.Seq <= lastSeq)
                    {
                        _log($"Ignored repeated reply {reply.Type} seq {reply.Seq} for {turnId}.");
                        continue;
                    }
                    lastSeq = reply.Seq;
                    switch (reply.Type)
                    {
                        case VoiceReplyTypes.Tool when !string.IsNullOrWhiteSpace(reply.Text):
                            fillerDue = null;
                            _hints.Add(reply.Text);
                            Raise(DriveEventKind.Tool, reply.Text);
                            await SpeakAsync(reply.Text, turnCts.Token);
                            SetState(DriveState.Working);
                            break;
                        case VoiceReplyTypes.Say when !string.IsNullOrWhiteSpace(reply.Text):
                            fillerDue = null;
                            _hints.Add(reply.Text);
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
                    lastSound = sent.Elapsed;
                    quietGaps = 0;
                    continue;
                }

                var now = sent.Elapsed;
                if (fillerDue is { } due && now >= due)
                {
                    fillerDue = null;
                    await NoticeAsync(NextLine(SpokenLines.Fillers, SpokenLines.HindiFillers), turnCts.Token);
                    SetState(acked ? DriveState.Working : DriveState.Sending);
                    lastSound = sent.Elapsed;
                    continue;
                }
                if (!acked)
                {
                    if (now >= _settings.AckHard)
                    {
                        await NoticeAsync(SpokenLines.NotAnswering, turnCts.Token);
                        return TurnOutcome.Failed;
                    }
                    if (!warnedNoAck && now >= _settings.AckSoft)
                    {
                        warnedNoAck = true;
                        await NoticeAsync(SpokenLines.StillTrying, turnCts.Token);
                    }
                    continue;
                }
                if (now >= _settings.GiveUpAfter)
                {
                    await NoticeAsync(SpokenLines.TakingAWhile, turnCts.Token);
                    return TurnOutcome.Failed;
                }
                if (now - lastSound >= _settings.StillWorkingEvery)
                {
                    quietGaps++;
                    if (quietGaps % 2 == 0)
                    {
                        await NoticeAsync(NextLine(SpokenLines.StillOnIt, SpokenLines.HindiStillOnIt), turnCts.Token);
                        SetState(DriveState.Working);
                    }
                    else
                    {
                        _io.PlayTone(DriveTone.StillWorking);
                    }
                    lastSound = sent.Elapsed;
                }
            }
        }
        catch (OperationCanceledException) when (turnCts.IsCancellationRequested && !ct.IsCancellationRequested
            && Volatile.Read(ref bargedIn) == 1)
        {
            // The driver is already saying the next thing: listen at once, tell the PC on the side.
            Raise(DriveEventKind.Notice, SpokenLines.Interrupted);
            _ = SendCancelAsync(turnId, _driveCt);
            return TurnOutcome.Interrupted;
        }
        catch (OperationCanceledException) when (turnCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The button: stop talking, tell the PC to stop too, then listen.
            Raise(DriveEventKind.Notice, "Stopped.");
            await SendCancelAsync(turnId, ct);
            return TurnOutcome.Interrupted;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !_driveCt.IsCancellationRequested)
        {
            // A phone call: the PC needn't keep working on an answer nobody will hear.
            await SendCancelAsync(turnId, _driveCt);
            throw;
        }
        finally
        {
            lock (_gate) _turnCts = null;
            _inboxes.TryRemove(turnId, out _);
            // Give the microphone back before anything listens again.
            bargeCts.Cancel();
            await barge;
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
                    if (reply.Type == VoiceReplyTypes.File)
                    {
                        if (reply.File is { } file) OfferFile(file);
                        continue;
                    }
                    if (reply.Type == VoiceReplyTypes.Notice)
                    {
                        // A background job finished: said at the next quiet moment, never over an answer.
                        if (!string.IsNullOrWhiteSpace(reply.Text))
                        {
                            _log($"Notice from Litos: {reply.Text}");
                            Announce(reply.Text);
                        }
                        continue;
                    }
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

    /// <summary>Speaks every pending announcement. One cut off (a call, the drive stopping) is lost, not repeated.</summary>
    void OfferFile(VoiceFile file)
    {
        _log($"File from Litos: {file.Name} ({file.Size:N0} bytes).");
        try
        {
            _onFile?.Invoke(file);
        }
        catch (Exception ex)
        {
            _log($"Taking the file failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    async Task SpeakAnnouncementsAsync(CancellationToken ct)
    {
        while (_announcements.TryDequeue(out var text))
        {
            Raise(DriveEventKind.Notice, text);
            await SpeakAsync(text, ct);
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

    static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>The next of the phone's own lines, taking turns; Hindi ones if the conversation is in Hindi.</summary>
    string NextLine(string[] english, string[] hindi)
    {
        lock (_gate)
        {
            var lines = _hindi ? hindi : english;
            return lines[_lineTurn++ % lines.Length];
        }
    }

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
