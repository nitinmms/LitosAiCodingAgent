using Litos.VoiceDrive.Core.Drive;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>
/// Microphone in and speaker out at the same time, for a live session. PCM16 mono at the session's sample rate.
/// Android: AudioRecord + AudioTrack on the voice-call path (echo cancellation); the CLI: the PC's sound card or WAV files.
/// </summary>
public interface IRealtimeAudio : IDisposable
{
    /// <summary>Starts the microphone; <paramref name="onFrame"/> gets about 20 ms of audio at a time, on any thread.</summary>
    void Start(Action<ReadOnlyMemory<byte>> onFrame);

    /// <summary>Queues audio to play straight away (no waiting for the whole reply).</summary>
    void Play(ReadOnlyMemory<byte> pcm);

    /// <summary>Drops everything queued or playing, at once (the caller interrupted).</summary>
    void Flush();

    /// <summary>True while queued audio hasn't finished playing.</summary>
    bool IsPlaying { get; }
}

public enum RealtimeState { Stopped, Standby, Connecting, Active }

/// <summary>Per-drive figures for the car check: how quick it was, and what it cost.</summary>
public sealed record RealtimeStats
{
    public int Sessions { get; init; }
    public TimeSpan Connected { get; init; }
    /// <summary>Connected time × the model's hourly price; null for a model billed by tokens (see the provider's usage page).</summary>
    public decimal? EstimatedUsd { get; init; }
    public TimeSpan? LastWakeToReady { get; init; }
    /// <summary>From the model deciding you'd stopped speaking to the first audio of its reply arriving.</summary>
    public TimeSpan? LastReplyLatency { get; init; }
    public int BargeIns { get; init; }
}

/// <summary>
/// The speech-to-speech drive for the car check (M0 of docs/ReadMe_VoiceDrive_S2S.md): waits for the wake word with no
/// connection open, then connects, talks both ways, lets the driver interrupt, and closes the paid session after
/// <see cref="RealtimeOptions.IdleTimeout"/> of quiet (§5.5), back to waiting. No tools or history yet. Speech said
/// while connecting is kept in memory and sent first, so "Hey Jarvis, what's…" in one breath works.
/// </summary>
public sealed class RealtimeDrive
{
    readonly IVoiceIo _io;
    readonly Func<IRealtimeAudio> _newAudio;
    readonly Func<RealtimeOptions, IRealtimeSession> _newSession;
    readonly Func<RealtimeProvider, CancellationToken, Task<string?>> _apiKey;
    readonly Func<RealtimeOptions> _options;
    readonly Action<string> _log;
    readonly TimeProvider _clock;
    readonly object _gate = new();
    TaskCompletionSource _manualWake = NewSignal();
    TaskCompletionSource _callOver = Done();
    TaskCompletionSource _callStarted = NewSignal();
    volatile bool _interruptRequested;

    /// <param name="newSession">Makes the session for the options' provider; usually <see cref="RealtimeSessionBase.Create"/> over a WebSocket.</param>
    /// <param name="apiKey">The saved key for a provider, or null.</param>
    public RealtimeDrive(IVoiceIo io, Func<IRealtimeAudio> newAudio, Func<RealtimeOptions, IRealtimeSession> newSession,
        Func<RealtimeProvider, CancellationToken, Task<string?>> apiKey, Func<RealtimeOptions> options, Action<string> log, TimeProvider? clock = null)
    {
        _io = io;
        _newAudio = newAudio;
        _newSession = newSession;
        _apiKey = apiKey;
        _options = options;
        _log = log;
        _clock = clock ?? TimeProvider.System;
    }

    public RealtimeState State { get; private set; } = RealtimeState.Stopped;
    public RealtimeStats Stats { get; private set; } = new();
    public string? LastProblem { get; private set; }

    /// <summary>State or figures changed (any thread).</summary>
    public event Action? Changed;

    /// <summary>What the assistant said (its own transcript; may include words cut off by an interruption).</summary>
    public event Action<string>? Said;

    /// <summary>What the driver said, when the provider transcribes it (Gemini does; OpenRouter doesn't).</summary>
    public event Action<string>? Heard;

    /// <summary>Steering-wheel button or Talk on screen: wakes it without the wake word, or interrupts it while it talks.</summary>
    public void Press()
    {
        if (State == RealtimeState.Active) _interruptRequested = true;
        else lock (_gate) _manualWake.TrySetResult();
    }

    /// <summary>A phone call started: the live session closes and nothing listens until <see cref="CallEnded"/>.</summary>
    public void CallStarted()
    {
        lock (_gate)
        {
            if (_callOver.Task.IsCompleted) _callOver = NewSignal();
            _callStarted.TrySetResult();
        }
    }

    public void CallEnded()
    {
        lock (_gate) _callOver.TrySetResult();
    }

    bool OnCall { get { lock (_gate) return !_callOver.Task.IsCompleted; } }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SetState(RealtimeState.Standby);
                await WaitForWakeAsync(ct);
                await RunSessionAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            SetState(RealtimeState.Stopped);
        }
    }

    async Task WaitForWakeAsync(CancellationToken ct)
    {
        while (true)
        {
            Task callOver, callStarted, manual;
            lock (_gate)
            {
                callOver = _callOver.Task;
                _callStarted = NewSignal();
                callStarted = _callStarted.Task;
                _manualWake = NewSignal();
                manual = _manualWake.Task;
            }
            if (!callOver.IsCompleted)
            {
                _log("On a call: not listening until it ends.");
                await callOver.WaitAsync(ct);
                continue;
            }
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heard = _io.WaitForWakeWordAsync(either.Token);
            var first = await Task.WhenAny(heard, manual, callStarted);
            await either.CancelAsync(); // stops the wake-word listener and frees the microphone
            await heard.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
            if (first == callStarted) continue;
            if (first == heard) await heard; // a failure of the listener itself surfaces here
            _log(first == manual ? "Woken by button." : "Woken by the wake word.");
            return;
        }
    }

    async Task RunSessionAsync(CancellationToken ct)
    {
        var options = _options();
        var wakeAt = _clock.GetTimestamp();
        SetState(RealtimeState.Connecting);
        _interruptRequested = false;

        var key = await _apiKey(options.Provider, ct);
        if (string.IsNullOrWhiteSpace(key))
        {
            Problem($"No {options.Provider} key: add one in Settings.");
            return;
        }

        _log($"Connecting to {options.Model} on {options.Provider}.");
        var client = _newSession(options);
        IRealtimeAudio? audio = null;
        var buffer = new PostWakeBuffer(BytesFor(options, options.PostWakeBuffer));
        var live = false;
        var sendGate = new object();
        long? connectedAt = null;
        try
        {
            var connect = client.ConnectAsync(key, ct);
            await _io.UseCarAudioAsync(ct);
            _io.PlayTone(DriveTone.Thinking); // "listening": the driver can talk now
            await Task.Delay(TimeSpan.FromMilliseconds(200), _clock, ct); // keep the tone itself out of the microphone
            audio = _newAudio();
            audio.Start(frame =>
            {
                lock (sendGate)
                {
                    if (live) client.SendAudio(frame.Span);
                    else buffer.Add(frame.Span);
                }
            });

            try
            {
                await connect;
            }
            catch (RealtimeConnectException ex)
            {
                Problem(ex.Fatal ? ex.Message + $" Check the {options.Provider} key and its credit or access." : ex.Message);
                return;
            }
            catch (RealtimeSetupException ex)
            {
                Problem(ex.Message);
                return;
            }
            connectedAt = wakeAt; // billing starts at session.created; counting from the wake is the safe side
            var wakeToReady = _clock.GetElapsedTime(wakeAt);
            lock (sendGate)
            {
                foreach (var chunk in buffer.Chunks) client.SendAudio(chunk);
                live = true;
            }
            _log($"Session ready {wakeToReady.TotalSeconds:0.0} s after waking; sent {buffer.Duration(options).TotalSeconds:0.0} s of speech said meanwhile"
                + (buffer.Overflowed ? $" (more was said than the {options.PostWakeBuffer.TotalSeconds:0} s kept: the start was kept, the rest dropped)." : "."));
            Stats = Stats with { LastWakeToReady = wakeToReady };
            SetState(RealtimeState.Active);

            var reason = await ConverseAsync(client, audio, options, ct);
            _log($"Session closed: {reason}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Problem($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            audio?.Dispose();
            await client.DisposeAsync(); // closes the socket: billing stops here
            _io.ReleaseCarAudio();
            if (connectedAt is { } from)
            {
                var connected = _clock.GetElapsedTime(from);
                var total = Stats.Connected + connected;
                var price = options.HourlyPrice;
                Stats = Stats with
                {
                    Sessions = Stats.Sessions + 1,
                    Connected = total,
                    EstimatedUsd = price is { } p ? (Stats.EstimatedUsd ?? 0) + Math.Round((decimal)connected.TotalHours * p, 4) : Stats.EstimatedUsd,
                };
                _log($"Connected {connected.TotalSeconds:0} s this time" + (price is { } hourly ? $" (about ${(decimal)connected.TotalHours * hourly:0.000})" : " (billed by tokens: see the provider's usage page)")
                    + $"; this drive {total.TotalMinutes:0.0} min" + (Stats.EstimatedUsd is { } usd ? $", about ${usd:0.00} so far." : "."));
            }
            Changed?.Invoke();
        }
    }

    /// <summary>The live part: handles events until the session should close, and says why it closed.</summary>
    async Task<string> ConverseAsync(IRealtimeSession client, IRealtimeAudio audio, RealtimeOptions options, CancellationToken ct)
    {
        var events = client.Events;
        var readyAt = _clock.GetTimestamp();
        var callerSpeaking = false;
        var responseActive = false;
        string? currentResponse = null;
        var cancelled = new HashSet<string>();
        long? stoppedAt = null;
        long? quietSince = null;
        var heard = new System.Text.StringBuilder();
        void FlushHeard()
        {
            var text = heard.ToString().Trim();
            heard.Clear();
            if (text.Length > 0) Heard?.Invoke(text);
        }
        var tick = TimeSpan.FromMilliseconds(200);

        while (true)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(tick);
                try
                {
                    if (!await events.WaitToReadAsync(wait.Token)) return "the server closed it" + (client.CloseReason is { } r ? $" ({r})" : "");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
            }

            while (events.TryRead(out var e))
            {
                switch (e)
                {
                    case RealtimeEvent.SpeechStarted:
                        callerSpeaking = true;
                        if (audio.IsPlaying || responseActive)
                        {
                            audio.Flush();
                            if (currentResponse is not null) cancelled.Add(currentResponse);
                            Stats = Stats with { BargeIns = Stats.BargeIns + 1 };
                            _log("You spoke over it: playback stopped.");
                        }
                        break;
                    case RealtimeEvent.SpeechStopped:
                        callerSpeaking = false;
                        stoppedAt = _clock.GetTimestamp();
                        break;
                    case RealtimeEvent.InputTranscript words:
                        heard.Append(words.Text);
                        quietSince = null; // the driver is talking, even if no speech event came
                        break;
                    case RealtimeEvent.ResponseCreated created:
                        FlushHeard();
                        responseActive = true;
                        currentResponse = created.ResponseId;
                        break;
                    case RealtimeEvent.AudioDelta delta:
                        if (delta.ResponseId is not null && cancelled.Contains(delta.ResponseId)) break; // late audio of an interrupted reply
                        if (stoppedAt is { } from)
                        {
                            var latency = _clock.GetElapsedTime(from);
                            stoppedAt = null;
                            Stats = Stats with { LastReplyLatency = latency };
                            _log($"Reply started {latency.TotalMilliseconds:0} ms after you stopped.");
                            Changed?.Invoke();
                        }
                        audio.Play(delta.Pcm);
                        break;
                    case RealtimeEvent.TranscriptDone done when done.Text.Length > 0:
                        Said?.Invoke(done.Text);
                        break;
                    case RealtimeEvent.ResponseDone done:
                        responseActive = false;
                        if (done.Status == "cancelled" && audio.IsPlaying) audio.Flush(); // in case no speech event came first
                        if (done.ResponseId == currentResponse) currentResponse = null;
                        if (done.Status != "completed") _log($"Reply {done.Status}" + (done.Reason is { } why ? $" ({why})." : "."));
                        break;
                    case RealtimeEvent.FunctionCall call:
                        // No tools are offered in the car check; answer so the model isn't left waiting.
                        client.SendFunctionOutput(call.CallId, call.Name, "{\"status\":\"unavailable\",\"message\":\"Tools are not available yet.\"}");
                        break;
                    case RealtimeEvent.Error error:
                        _log($"Realtime error: {error.Code} {error.Message}");
                        break;
                }
            }

            if (_interruptRequested)
            {
                _interruptRequested = false;
                audio.Flush();
                if (currentResponse is not null) cancelled.Add(currentResponse);
                _log("Interrupted by button.");
            }
            if (OnCall) return "a phone call started";

            // §5.5: quiet only counts with nobody speaking, no reply under way and nothing left to play. The silence the
            // microphone keeps streaming doesn't count as activity.
            var busy = callerSpeaking || responseActive || audio.IsPlaying;
            if (busy) quietSince = null;
            else quietSince ??= _clock.GetTimestamp();
            if (quietSince is { } q && _clock.GetElapsedTime(q) >= options.IdleTimeout)
                return $"{options.IdleTimeout.TotalSeconds:0} s with nothing said";
            var age = _clock.GetElapsedTime(readyAt);
            if (age >= options.MaxSession && !busy) return $"the {options.MaxSession.TotalMinutes:0}-minute session limit";
            if (age >= options.MaxSession + TimeSpan.FromSeconds(90)) return "the session limit, mid-reply";
        }
    }

    void Problem(string message)
    {
        LastProblem = message;
        _log("Realtime: " + message);
        _io.PlayTone(DriveTone.Unavailable);
        Changed?.Invoke();
    }

    void SetState(RealtimeState state)
    {
        if (State == state) return;
        State = state;
        if (state == RealtimeState.Active) LastProblem = null;
        Changed?.Invoke();
    }

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static TaskCompletionSource Done()
    {
        var done = NewSignal();
        done.SetResult();
        return done;
    }

    static int BytesFor(RealtimeOptions options, TimeSpan span) => (int)(options.SampleRate * 2 * span.TotalSeconds);

    /// <summary>
    /// Speech after the wake word, in memory only (never stored), until the session is ready. When it fills up, the
    /// start of what was said is kept and the rest dropped: the beginning of a question matters more than its tail.
    /// </summary>
    sealed class PostWakeBuffer(int maxBytes)
    {
        readonly List<byte[]> _chunks = new();
        int _bytes;

        public bool Overflowed { get; private set; }
        public IEnumerable<byte[]> Chunks => _chunks;

        public void Add(ReadOnlySpan<byte> pcm)
        {
            if (_bytes + pcm.Length > maxBytes)
            {
                Overflowed = true;
                return;
            }
            _chunks.Add(pcm.ToArray());
            _bytes += pcm.Length;
        }

        public TimeSpan Duration(RealtimeOptions options) => TimeSpan.FromSeconds(_bytes / (options.SampleRate * 2.0));
    }
}
