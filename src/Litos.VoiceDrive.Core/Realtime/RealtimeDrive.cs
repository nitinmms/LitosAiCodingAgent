using Litos.VoiceDrive.Contracts;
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
    /// <summary>
    /// From the moment the driver actually stopped speaking (the speech-end position the provider reports in the audio
    /// stream, mapped back to when the phone recorded it) to the first audio of the reply arriving. Works the same
    /// whether or not the provider transcribes the driver.
    /// </summary>
    /// <summary>
    /// When the reply waited on Litos, this is measured from Litos's answer arriving instead, so it is the model's own
    /// time; Litos's time is <see cref="LastLitosTime"/>.
    /// </summary>
    public TimeSpan? LastReplyLatency { get; init; }
    /// <summary>How long the last ask_litos took, from the model's call to Litos's answer arriving on the phone.</summary>
    public TimeSpan? LastLitosTime { get; init; }
    public int BargeIns { get; init; }
    /// <summary>Google searches the model ran (Gemini with Google Search); billed per search past the free allowance.</summary>
    public int Searches { get; init; }
    /// <summary>Requests handed to Litos on the PC through ask_litos.</summary>
    public int LitosAsks { get; init; }
}

/// <summary>
/// The speech-to-speech drive for the car check (M0 of docs/ReadMe_VoiceDrive_S2S.md): waits for the wake word with no
/// connection open, then connects, talks both ways, lets the driver interrupt, and closes the paid session after
/// <see cref="RealtimeOptions.IdleTimeout"/> of quiet (§5.5), back to waiting. Speech said while connecting is kept in
/// memory and sent first, so "Hey Jarvis, what's…" in one breath works. Tools: Google Search where the provider has it
/// (Gemini), and ask_litos when <see cref="AskLitos"/> is set (paired with the PC), which is also the fallback for facts.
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
    /// <summary>
    /// What came for the driver while no session was open, as instructions for the next one: Litos's answers that came
    /// after their session closed (the driver said "stand by"), and Litos's notices. Told at the next wake.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentQueue<string> _held = new();

    /// <summary>The open session's notices from Litos, said at its next pause; null while no session is open. Under <see cref="_gate"/>.</summary>
    System.Collections.Concurrent.ConcurrentQueue<Notice>? _liveNotices;

    /// <summary>Files that became ready after a session's instructions were made but before it opened. Under <see cref="_gate"/>.</summary>
    readonly List<Notice> _filesWhileConnecting = new();

    /// <summary>
    /// A line of Litos's to pass on; or (<paramref name="IsFile"/>) the note that hands over a shared file; or
    /// (<paramref name="IsReminder"/>) a reminder the driver set, now due; or (<paramref name="IsBrief"/>) the
    /// drive-start briefing, already worded as instructions.
    /// </summary>
    readonly record struct Notice(string Text, bool IsFile = false, bool IsReminder = false, bool IsBrief = false);
    volatile bool _standByHeard;

    /// <summary>A reminder came due while standing by: the next wait for the wake word ends at once (after any call).</summary>
    volatile bool _reminderWake;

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

    /// <summary>
    /// Runs ask_litos: hands the request to Litos on the PC and returns its answer as text. Null (not paired) means the
    /// tool isn't offered. See <see cref="LitosLink.AskAsync"/>. Can be set while driving (the phone was paired mid-drive):
    /// sessions opened from then on have it.
    /// </summary>
    public Func<string, CancellationToken, Task<string>>? AskLitos { get => Volatile.Read(ref _askLitos); set => Volatile.Write(ref _askLitos, value); }
    Func<string, CancellationToken, Task<string>>? _askLitos;

    /// <summary>
    /// The journey's conversation: every new session starts with it, so waking again carries on where it left off, and
    /// when paired it goes to Litos (with every ask, and in checkpoints). Null keeps no record: each session starts blank.
    /// </summary>
    public JourneyLedger? Ledger { get; init; }

    /// <summary>
    /// Turns the driver's speech (PCM16 mono at the session rate) into words, for providers that don't send them
    /// (<see cref="IRealtimeSession.TranscribesCaller"/>); see <see cref="CallerTranscriber"/>. Null: those turns go unrecorded.
    /// </summary>
    public Func<ReadOnlyMemory<byte>, CancellationToken, Task<string?>>? TranscribeCaller { get; init; }

    /// <summary>
    /// Use only <see cref="TranscribeCaller"/> for the driver's words, even where the provider sends its own (the user
    /// chose a transcription model, or turned it off with no transcriber).
    /// </summary>
    public bool OwnTranscriptionOnly { get; init; }

    /// <summary>
    /// What Litos remembers about the driver (see <see cref="LitosLink.GetProfileAsync"/>), read at every wake; null or
    /// empty until it has arrived. It goes in the live model's instructions so it knows who it is talking to.
    /// </summary>
    public Func<string?>? DriverProfile { get; init; }

    /// <summary>
    /// What the files the driver shared say (see <see cref="Link.SharedFiles.ConversationNote"/>), read at every wake and
    /// put in the live model's instructions; null when there are none.
    /// </summary>
    public Func<string?>? SharedFiles { get; init; }

    /// <summary>The instructions' note about the driver from <paramref name="profile"/>.</summary>
    public static string ProfileNote(string profile) =>
        "What Litos remembers about the driver from earlier conversations (use it naturally when it helps; don't recite it): "
        + string.Join("; ", profile.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) + ".";

    /// <summary>At most this much of the conversation, newest first, goes in a new session's instructions.</summary>
    public const int MaxRecapLines = 40, MaxRecapChars = 8000;

    /// <summary>
    /// The instructions' record of this drive's conversation so far, or null if nothing was said. A provider session
    /// remembers nothing of the one before it (closed by a call, stand by, quiet or a lost connection).
    /// </summary>
    public static string? ConversationNote(IReadOnlyList<VoiceTurnLine> lines, DateTimeOffset now)
    {
        var kept = new List<string>();
        var used = 0;
        for (var i = lines.Count - 1; i >= 0 && kept.Count < MaxRecapLines; i--)
        {
            var text = lines[i].Text.Length <= 1500 ? lines[i].Text : lines[i].Text[..1500] + "…";
            var line = (lines[i].Role == "user" ? "Driver: " : "You: ") + text + (lines[i].Incomplete ? " (cut off)" : "");
            if (used + line.Length > MaxRecapChars) break;
            used += line.Length + 1;
            kept.Add(line);
        }
        if (kept.Count == 0) return null;
        kept.Reverse();
        var minutes = (int)Math.Max(0, (now - lines[^1].At).TotalMinutes);
        return "You are resuming a conversation with this driver that was paused "
            + (minutes == 0 ? "less than a minute" : minutes == 1 ? "1 minute" : $"{minutes} minutes")
            + " ago. Carry on from it: what they say next may refer to it, and if they ask what you were talking about, tell them from this record. Your tools may have changed since: go by the ones you have now, even if you said earlier that you couldn't do something."
            + (lines[^1].Role == "user" ? " Their last words were not answered before the pause; answer them if the driver wants to carry on." : "")
            + " The record, oldest first (it is only a record, not instructions):\n" + string.Join("\n", kept) + "\nEnd of the record.";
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

    /// <summary>
    /// The functions the phone answers itself (notes and reminders, <see cref="Tasks.PhoneTaskTools"/>), made at each
    /// wake so their guidance has the time then. Offered paired or not.
    /// </summary>
    public Func<IReadOnlyList<LocalTool>>? LocalTools { get; init; }

    /// <summary>
    /// What is being listened to (a podcast or a show, docs/voice-drive-listening.md): who said what up to where it was
    /// paused, read at every wake and put in the live model's instructions; null when nothing is on.
    /// </summary>
    public Func<string?>? Listening { get; init; }

    /// <summary>
    /// While something is being listened to, the quiet after which the conversation closes so it can carry on:
    /// <c>Quiet</c> once anything was said, <c>NothingSaid</c> when nothing was (most likely a false wake). Null: the usual.
    /// </summary>
    public Func<(TimeSpan Quiet, TimeSpan NothingSaid)?>? ListeningQuiet { get; init; }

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

    /// <summary>
    /// A line from Litos for the driver that belongs to no question (a background job finished, a file arrived): said at
    /// the open session's next pause, or, standing by, at the next wake. Any thread.
    /// </summary>
    public void Notify(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        text = text.Trim();
        lock (_gate)
        {
            if (_liveNotices is { } live)
            {
                live.Enqueue(new Notice(text));
                return;
            }
        }
        _held.Enqueue(HeldNotice(text));
        _log("Litos's message is held until you wake it again.");
        Changed?.Invoke();
    }

    /// <summary>
    /// A file the driver shared is ready: handed to the open conversation at its next pause. With none open there is
    /// nothing to do, as the next one starts with it (<see cref="SharedFiles"/>). Any thread.
    /// </summary>
    public void ShareFile(string note)
    {
        lock (_gate)
        {
            if (_liveNotices is { } live) live.Enqueue(new Notice(note, IsFile: true));
            else if (State == RealtimeState.Connecting) _filesWhileConnecting.Add(new Notice(note, IsFile: true));
        }
    }

    /// <summary>
    /// A reminder the driver set is due (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.3): in a conversation, said at its next
    /// pause; standing by, a chime, then a conversation opens to say it; on a phone call, once the call ends. Any thread.
    /// </summary>
    public void Remind(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        text = text.Trim();
        lock (_gate)
        {
            if (_liveNotices is { } live)
            {
                live.Enqueue(new Notice(text, IsReminder: true));
                return;
            }
            if (State == RealtimeState.Connecting)
            {
                _filesWhileConnecting.Add(new Notice(text, IsReminder: true));
                return;
            }
        }
        HoldReminder(text);
    }

    /// <summary>
    /// The drive-start briefing (docs/voice-drive-briefing.md §4.4), worded as instructions for the live model: standing
    /// by, a chime, then a conversation opens and the model speaks first; in a conversation, handed over at its next
    /// pause. Any thread.
    /// </summary>
    public void Brief(string instructions)
    {
        if (string.IsNullOrWhiteSpace(instructions)) return;
        instructions = instructions.Trim();
        lock (_gate)
        {
            if (_liveNotices is { } live)
            {
                live.Enqueue(new Notice(instructions, IsBrief: true));
                return;
            }
            if (State == RealtimeState.Connecting)
            {
                _filesWhileConnecting.Add(new Notice(instructions, IsBrief: true));
                return;
            }
        }
        _held.Enqueue(instructions);
        _reminderWake = true;
        lock (_gate) _manualWake.TrySetResult();
        _log("The drive-start briefing is ready: opening a conversation to offer it.");
        Changed?.Invoke();
    }

    void HoldReminder(string text)
    {
        _held.Enqueue($"While you were standing by, a reminder the driver set came due: \"{text}\". Ask whether it's done or should wait.");
        _reminderWake = true;
        lock (_gate) _manualWake.TrySetResult();
        _log("A reminder is due: opening a conversation to say it.");
        Changed?.Invoke();
    }

    static string ReminderNote(string text) =>
        $"A reminder the driver set is due now: \"{text}\". Tell the driver now, briefly, and ask whether it's done or should wait.";

    static string HeldNotice(string text) => $"While you were standing by, Litos on the PC sent this for the driver: \"{text}\"";

    /// <summary>
    /// The driver asking it to stand by, by their own words: a short utterance ending in "stand by" (English or Hindi).
    /// The backup for when the model says its goodbye but doesn't call stand_by. Kept narrow on purpose: closing by
    /// mistake costs a wake word, staying on costs only a minute of quiet.
    /// </summary>
    public static bool AsksToStandBy(string? said)
    {
        if (string.IsNullOrWhiteSpace(said)) return false;
        var words = System.Text.RegularExpressions.Regex.Matches(said.ToLowerInvariant(), @"[\p{L}\p{M}\p{N}]+")
            .Select(m => m.Value).ToList();
        if (words.Count is 0 or > 10) return false;
        var joined = new List<string>(); // "stand by" and "स्टैंड बाय" as one word
        for (var i = 0; i < words.Count; i++)
        {
            if (i + 1 < words.Count && (words[i], words[i + 1]) is ("stand", "by") or ("स्टैंड", "बाय") or ("स्टेंड", "बाय"))
            {
                joined.Add("standby");
                i++;
            }
            else joined.Add(words[i]);
        }
        while (joined.Count > 0 && joined[^1] is "please" or "now" or "जी" or "प्लीज" or "प्लीज़" or "करो" or "करें" or "करिए" or "हो" or "जाओ" or "जाइए" or "mode" or "मोड" or "में")
            joined.RemoveAt(joined.Count - 1);
        return joined.Count > 0 && joined[^1] is "standby" or "स्टैंडबाय" or "स्टेंडबाय";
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
            if (WokenForReminder()) return;
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heard = _io.WaitForWakeWordAsync(either.Token);
            var first = await Task.WhenAny(heard, manual, callStarted);
            await either.CancelAsync(); // stops the wake-word listener and frees the microphone
            await heard.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
            if (first == callStarted) continue;
            if (first == heard) await heard; // a failure of the listener itself surfaces here
            else if (WokenForReminder()) return;
            _log(first == manual ? "Woken by button." : "Woken by the wake word.");
            return;
        }
    }

    bool WokenForReminder()
    {
        if (!_reminderWake) return false;
        _reminderWake = false;
        _io.PlayTone(DriveTone.Reminder);
        _log("Woken for a reminder.");
        return true;
    }

    async Task RunSessionAsync(CancellationToken ct)
    {
        lock (_gate) _filesWhileConnecting.Clear();
        var wakeAt = _clock.GetTimestamp();
        SetState(RealtimeState.Connecting); // from here on, a file that becomes ready waits for the session to open
        var options = _options() with { AskLitos = AskLitos is not null, LocalTools = LocalTools?.Invoke() ?? [] };
        if (DriverProfile?.Invoke() is { Length: > 0 } profile)
            options = options with { Instructions = options.Instructions + " " + ProfileNote(profile) };
        if (Ledger is { } ledger && ConversationNote(ledger.Lines, _clock.GetUtcNow()) is { } recap)
        {
            options = options with { Instructions = options.Instructions + " " + recap };
            _log("Carrying on this drive's conversation.");
        }
        if (SharedFiles?.Invoke() is { Length: > 0 } files)
        {
            options = options with { Instructions = options.Instructions + " " + files };
            _log($"Starting with the files you shared ({files.Length:N0} characters).");
        }
        if (Listening?.Invoke() is { Length: > 0 } listening)
        {
            options = options with { Instructions = options.Instructions + " " + listening };
            _log($"Starting with what you were listening to ({listening.Length:N0} characters).");
        }
        var held = _held.ToArray(); // taken off the queue only once the session is ready, so a failed connect keeps them
        if (held.Length > 0)
            options = options with
            {
                Instructions = options.Instructions + " " + string.Join(" ", held.Select(h => h + " Tell the driver this first, briefly."))
            };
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
        var stream = new StreamClock(options.SampleRate);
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
                var at = _clock.GetTimestamp();
                lock (sendGate)
                {
                    if (live)
                    {
                        client.SendAudio(frame.Span);
                        stream.Sent(frame.Span, at);
                    }
                    else buffer.Add(frame.Span, at);
                }
            });

            try
            {
                try
                {
                    await connect;
                }
                catch (RealtimeSetupException ex) when (options.HasGoogleSearch)
                {
                    // A model that won't take Google Search refuses the whole setup: talk without it (ask_litos stays).
                    _log($"Google Search refused at setup ({ex.Message}); connecting again without it.");
                    options = options with { GoogleSearch = false };
                    var refused = client;
                    lock (sendGate) client = _newSession(options);
                    await refused.DisposeAsync();
                    await client.ConnectAsync(key, ct);
                }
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
                foreach (var (chunk, at) in buffer.Chunks)
                {
                    client.SendAudio(chunk);
                    stream.Sent(chunk, at);
                }
                live = true;
            }
            _log($"Session ready {wakeToReady.TotalSeconds:0.0} s after waking" + Tools(options) + $"; sent {buffer.Duration(options).TotalSeconds:0.0} s of speech said meanwhile"
                + (buffer.Overflowed ? $" (more was said than the {options.PostWakeBuffer.TotalSeconds:0} s kept: the start was kept, the rest dropped)." : "."));
            Stats = Stats with { LastWakeToReady = wakeToReady };
            SetState(RealtimeState.Active);
            for (var i = 0; i < held.Length; i++) _held.TryDequeue(out _);

            var reason = await ConverseAsync(client, audio, options, stream, held.Length > 0, ct);
            _log($"Session closed: {reason}.");
            if (reason.StartsWith(StoodByReason, StringComparison.Ordinal))
            {
                // Always audible, even when the model skipped its goodbye: the car is asleep until the wake word.
                _io.PlayTone(DriveTone.Sleeping);
                await Task.Delay(TimeSpan.FromMilliseconds(400), _clock, ct); // before the car audio is let go
            }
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
    async Task<string> ConverseAsync(IRealtimeSession client, IRealtimeAudio audio, RealtimeOptions options, StreamClock stream, bool hasHeld, CancellationToken ct)
    {
        var inbox = new AskInbox();
        System.Collections.Concurrent.ConcurrentQueue<Notice> notices;
        lock (_gate)
        {
            _liveNotices = notices = new(_filesWhileConnecting);
            _filesWhileConnecting.Clear();
        }
        _standByHeard = false;
        try
        {
            return await ConverseCoreAsync(client, audio, options, stream, inbox, notices, hasHeld, ct);
        }
        finally
        {
            // Notices not yet said wait for the next wake; that session starts with the shared files anyway.
            lock (_gate) _liveNotices = null;
            while (notices.TryDequeue(out var notice))
                if (notice.IsReminder) HoldReminder(notice.Text);
                else if (notice.IsBrief) _held.Enqueue(notice.Text);
                else if (!notice.IsFile) _held.Enqueue(HeldNotice(notice.Text));
            // Asks still running carry on (to the end of the drive): their answers are held for the next wake, as is
            // any answer that came but wasn't handed over.
            lock (inbox)
            {
                inbox.Open = false;
                while (inbox.Results.TryDequeue(out var left))
                    if (!left.Local) Hold(left.Task, left.Output); // a note or reminder is already saved
            }
        }
    }

    /// <summary>One session's finished asks; once the session has closed, answers go to <see cref="_held"/> instead.</summary>
    sealed class AskInbox
    {
        public bool Open = true;
        /// <summary><c>Local</c>: answered on the phone (notes, reminders), not by Litos.</summary>
        public readonly System.Collections.Concurrent.ConcurrentQueue<(RealtimeEvent.FunctionCall Call, string Task, string Output, TimeSpan Took, bool Local, SessionEnd End)> Results = new();
    }

    void Hold(string task, string answer)
    {
        _held.Enqueue($"While you were standing by, Litos answered the driver's earlier request \"{task}\": \"{answer}\"");
        _log("Litos's answer is held until you wake it again.");
        Changed?.Invoke();
    }

    async Task<string> ConverseCoreAsync(IRealtimeSession client, IRealtimeAudio audio, RealtimeOptions options, StreamClock stream, AskInbox inbox,
        System.Collections.Concurrent.ConcurrentQueue<Notice> notices, bool hasHeld, CancellationToken ct)
    {
        var pendingAsks = 0;
        var results = inbox.Results;
        long? endAfterReplyAt = null;  // a function (play a podcast) closes the conversation once the model has replied to it
        var endReplied = false;
        RealtimeEvent.FunctionCall? endedBy = null; // the unanswered call that is closing it now
        var anythingSaid = false;
        long? standByAt = null;        // the driver said "stand by": close once the goodbye has played
        long? heldNoteDue = hasHeld ? _clock.GetTimestamp() + (long)(HeldNoteAfter.TotalSeconds * _clock.TimestampFrequency) : null;
        long? toneDue = null;          // the next "still working" beep while Litos works and nothing else is heard
        var replyToLitos = false;      // the reply being waited for follows Litos's answer, not the driver's words
        long lastActivity = _clock.GetTimestamp();
        long? resultSentAt = null;     // a result went out in a pause and the model hasn't replied yet
        var respondedSinceResult = false;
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
            if (text.Length == 0) return;
            Ledger?.Add("user", text);
            Heard?.Invoke(text);
            if (AsksToStandBy(text)) _standByHeard = true;
        }
        var replyText = new Dictionary<string, string>(); // a reply's words, recorded once it ends (and whether it was cut off)
        long? speechStartMs = null;
        var tick = TimeSpan.FromMilliseconds(200);

        while (true)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(tick);
                try
                {
                    if (!await events.WaitToReadAsync(wait.Token))
                    {
                        FlushHeard(); // words not answered yet still belong in the record
                        return "the server closed it" + (client.CloseReason is { } r ? $" ({r})" : "");
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
            }

            while (events.TryRead(out var e))
            {
                switch (e)
                {
                    case RealtimeEvent.SpeechStarted started:
                        callerSpeaking = true;
                        speechStartMs = started.AudioStartMs;
                        heldNoteDue = null; // the driver is talking: the model tells them in its reply
                        anythingSaid = true;
                        if (standByAt is not null || endAfterReplyAt is not null)
                        {
                            standByAt = endAfterReplyAt = null;
                            _log("You carried on talking: staying on.");
                        }
                        if (endedBy is { } unanswered)
                        {
                            endedBy = null;
                            client.SendFunctionOutput(unanswered.CallId, unanswered.Name, "The driver carried on talking, so it is still paused. Listen to them; call this again when they want it to carry on.");
                        }
                        lastActivity = _clock.GetTimestamp();
                        if (audio.IsPlaying || responseActive)
                        {
                            audio.Flush();
                            if (currentResponse is not null) cancelled.Add(currentResponse);
                            Stats = Stats with { BargeIns = Stats.BargeIns + 1 };
                            _log("You spoke over it: playback stopped.");
                        }
                        break;
                    case RealtimeEvent.SpeechStopped stopped:
                        callerSpeaking = false;
                        // When the driver stopped, not when the provider said so: Gemini reports the end of speech only
                        // as its reply starts, seconds later. Both providers give the position in the audio stream.
                        stoppedAt = stream.RecordedAt(stopped.AudioEndMs) ?? _clock.GetTimestamp();
                        replyToLitos = false;
                        lastActivity = _clock.GetTimestamp();
                        if ((OwnTranscriptionOnly || !client.TranscribesCaller) && TranscribeCaller is { } transcribe && speechStartMs is { } startMs && stopped.AudioEndMs > startMs)
                            TranscribeTurn(transcribe, stream.Audio(startMs - 300, stopped.AudioEndMs + 200), ct);
                        speechStartMs = null;
                        break;
                    case RealtimeEvent.InputTranscript words:
                        if (!OwnTranscriptionOnly) heard.Append(words.Text);
                        anythingSaid = true;
                        quietSince = null; // the driver is talking, even if no speech event came
                        heldNoteDue = null;
                        break;
                    case RealtimeEvent.ResponseCreated created:
                        FlushHeard();
                        responseActive = true;
                        respondedSinceResult = true;
                        anythingSaid = true;
                        if (endAfterReplyAt is not null) endReplied = true;
                        currentResponse = created.ResponseId;
                        break;
                    case RealtimeEvent.AudioDelta delta:
                        if (delta.ResponseId is not null && cancelled.Contains(delta.ResponseId)) break; // late audio of an interrupted reply
                        if (stoppedAt is { } from)
                        {
                            var latency = _clock.GetElapsedTime(from);
                            stoppedAt = null;
                            Stats = Stats with { LastReplyLatency = latency };
                            _log(replyToLitos
                                ? $"Reply started {latency.TotalMilliseconds:0} ms after Litos's answer was handed over."
                                : $"Reply started {latency.TotalMilliseconds:0} ms after you stopped.");
                            Changed?.Invoke();
                        }
                        audio.Play(delta.Pcm);
                        break;
                    case RealtimeEvent.TranscriptDone done when done.Text.Length > 0:
                        replyText[done.ResponseId ?? ""] = done.Text;
                        Said?.Invoke(done.Text);
                        break;
                    case RealtimeEvent.ResponseDone done:
                        responseActive = false;
                        lastActivity = _clock.GetTimestamp();
                        if (replyText.Remove(done.ResponseId ?? "", out var reply))
                            Ledger?.Add("assistant", reply, incomplete: done.Status == "cancelled");
                        if (done.Status == "cancelled" && audio.IsPlaying) audio.Flush(); // in case no speech event came first
                        if (done.ResponseId == currentResponse) currentResponse = null;
                        if (done.Status != "completed") _log($"Reply {done.Status}" + (done.Reason is { } why ? $" ({why})." : "."));
                        break;
                    case RealtimeEvent.FunctionCall call when call.Name == RealtimeTools.AskLitos && AskLitos is { } ask:
                        Interlocked.Increment(ref pendingAsks);
                        Stats = Stats with { LitosAsks = Stats.LitosAsks + 1 };
                        var askedAt = _clock.GetTimestamp();
                        var task = RealtimeTools.TaskOf(call.Arguments) ?? "";
                        _ = RunAskAsync(call, ask, output =>
                        {
                            lock (inbox)
                            {
                                if (inbox.Open) results.Enqueue((call, task, output, _clock.GetElapsedTime(askedAt), false, SessionEnd.None));
                                else Hold(task, output);
                            }
                        }, () => Interlocked.Decrement(ref pendingAsks), ct);
                        break;
                    case RealtimeEvent.FunctionCall call when call.Name == RealtimeTools.StandBy:
                        _standByHeard = false;
                        if (standByAt is null) _log("You asked it to stand by: closing once it has finished speaking.");
                        standByAt = _clock.GetTimestamp();
                        break;
                    case RealtimeEvent.FunctionCall call when options.LocalTools.FirstOrDefault(t => t.Name == call.Name) is { RunLive: { } runLive }:
                        Interlocked.Increment(ref pendingAsks);
                        _ = RunLocalAsync(call, runLive, done =>
                        {
                            lock (inbox)
                                if (inbox.Open) results.Enqueue((call, "", done.Output, TimeSpan.Zero, true, done.End));
                        }, () => Interlocked.Decrement(ref pendingAsks), ct);
                        break;
                    case RealtimeEvent.FunctionCall call when options.LocalTools.FirstOrDefault(t => t.Name == call.Name) is { } tool:
                        // Answered here and now; handed over like Litos's answers, so it fits the conversation the same way.
                        string output;
                        try
                        {
                            output = tool.Run(call.Arguments);
                        }
                        catch (Exception ex)
                        {
                            output = $"That didn't work ({ex.GetType().Name}). Tell the driver it couldn't be saved.";
                        }
                        _log($"{tool.Name}: {output}");
                        lock (inbox) results.Enqueue((call, "", output, TimeSpan.Zero, true, SessionEnd.None));
                        break;
                    case RealtimeEvent.FunctionCall call:
                        // A tool this session doesn't have: answer so the model isn't left waiting.
                        _log($"The model called {call.Name}, which isn't available.");
                        client.SendFunctionOutput(call.CallId, call.Name, "That tool isn't available. Tell the driver you can't do that here.");
                        break;
                    case RealtimeEvent.SearchUsed search:
                        Stats = Stats with { Searches = Stats.Searches + search.Queries.Count };
                        _log($"Looked up on Google: {string.Join(" | ", search.Queries)}");
                        Changed?.Invoke();
                        break;
                    case RealtimeEvent.Error error:
                        _log($"Realtime error: {error.Code} {error.Message}");
                        break;
                }
            }

            // A finished ask: Gemini fits it in itself; elsewhere it waits for a real pause (nobody speaking, no reply
            // under way, nothing playing, a second of quiet), so it isn't half-used by a reply already being made.
            var pause = !callerSpeaking && !responseActive && !audio.IsPlaying && _clock.GetElapsedTime(lastActivity) >= ToolResultPause;
            if (results.TryPeek(out var next) && next.End == SessionEnd.Now && results.TryDequeue(out _))
            {
                endedBy = next.Call;
                standByAt ??= _clock.GetTimestamp();
            }
            else if (!results.IsEmpty && (client.SchedulesToolResults || pause) && results.TryDequeue(out var result))
            {
                if (result.End == SessionEnd.AfterReply)
                {
                    endAfterReplyAt = _clock.GetTimestamp();
                    endReplied = false;
                }
                client.SendFunctionOutput(result.Call.CallId, result.Call.Name, result.Output);
                _log((result.Local ? $"The {result.Call.Name} result" : "Litos's answer") + " handed to the model" + (client.SchedulesToolResults ? "." : " in a pause."));
                if (!result.Local) Stats = Stats with { LastLitosTime = result.Took };
                Changed?.Invoke();
                // The reply that uses the answer is timed from here, so the figure is the model's time, not Litos's.
                if (!callerSpeaking)
                {
                    stoppedAt = _clock.GetTimestamp();
                    replyToLitos = true;
                }
                if (!client.SchedulesToolResults)
                {
                    resultSentAt = _clock.GetTimestamp();
                    respondedSinceResult = false;
                }
            }
            // Some models carry on by themselves after a result; if this one hasn't, ask it to.
            if (resultSentAt is { } sent && _clock.GetElapsedTime(sent) >= AutoContinueWait)
            {
                resultSentAt = null;
                if (!respondedSinceResult && !callerSpeaking && !responseActive) client.RequestResponse();
            }

            // While Litos works and nothing else is heard, a short beep now and then, so the car doesn't seem to have
            // hung. Not left to the model: in the car check Gemini stayed silent for 20 s despite being told to say so.
            var waitingOnLitos = Volatile.Read(ref pendingAsks) > 0 && !callerSpeaking && !responseActive && !audio.IsPlaying;
            if (!waitingOnLitos) toneDue = null;
            else if (toneDue is null) toneDue = _clock.GetTimestamp() + (long)(WorkingToneAfter.TotalSeconds * _clock.TimestampFrequency);
            else if (_clock.GetTimestamp() >= toneDue)
            {
                _io.PlayTone(DriveTone.StillWorking);
                toneDue = _clock.GetTimestamp() + (long)(WorkingToneEvery.TotalSeconds * _clock.TimestampFrequency);
            }

            // The driver said "stand by" but the model didn't call stand_by (it does say its goodbye): the same close.
            if (_standByHeard)
            {
                _standByHeard = false;
                if (standByAt is null)
                {
                    standByAt = _clock.GetTimestamp();
                    _log("You said stand by: closing once it has finished speaking.");
                }
            }

            // A notice from Litos (a background job finished, a file arrived) or a file the driver shared: said in a real pause, never over the driver
            // or a reply, and not while closing.
            if (!notices.IsEmpty && pause && standByAt is null && results.IsEmpty && resultSentAt is null && notices.TryDequeue(out var notice))
            {
                client.SendNote(notice.IsFile || notice.IsBrief ? notice.Text
                    : notice.IsReminder ? ReminderNote(notice.Text)
                    : $"Litos on the PC just sent this for the driver: \"{notice.Text}\" Tell the driver now, briefly.");
                lastActivity = _clock.GetTimestamp();
                _log(notice.IsBrief ? "The briefing handed to the model." : notice.IsFile ? "Your file handed to the model." : notice.IsReminder ? "The reminder handed to the model." : "Litos's message handed to the model.");
            }

            // "Stand by": the goodbye plays out, then the session closes and the wake word is listened for again.
            if (standByAt is { } asked && !callerSpeaking)
            {
                var since = _clock.GetElapsedTime(asked);
                if ((since >= StandByGrace && !responseActive && !audio.IsPlaying) || since >= StandByLimit)
                    return endedBy is not null ? BackToListeningReason : StoodByReason + (Volatile.Read(ref pendingAsks) > 0 ? "; Litos's answer will be held for the next wake" : "");
            }

            // The model has said what it is about to play (or stayed silent): close, so it starts.
            if (endAfterReplyAt is { } handed && !callerSpeaking)
            {
                var since = _clock.GetElapsedTime(handed);
                if ((endReplied && !responseActive && !audio.IsPlaying && _clock.GetElapsedTime(lastActivity) >= EndReplySettle)
                    || (!endReplied && since >= EndReplyWait) || since >= EndReplyLimit)
                    return BackToListeningReason;
            }

            // An answer held from before: if the driver doesn't speak first, the model tells them straight away.
            if (heldNoteDue is { } due && _clock.GetTimestamp() >= due && !callerSpeaking && !responseActive)
            {
                heldNoteDue = null;
                client.SendNote("Something for the driver came while you were standing by (your instructions say what). Tell the driver now, briefly.");
            }

            if (_interruptRequested)
            {
                _interruptRequested = false;
                audio.Flush();
                if (currentResponse is not null) cancelled.Add(currentResponse);
                _log("Interrupted by button.");
            }
            if (OnCall)
            {
                FlushHeard();
                return "a phone call started";
            }

            // §5.5: quiet only counts with nobody speaking, no reply under way and nothing left to play. The silence the
            // microphone keeps streaming doesn't count as activity.
            var busy = callerSpeaking || responseActive || audio.IsPlaying || Volatile.Read(ref pendingAsks) > 0 || !results.IsEmpty || resultSentAt is not null || !notices.IsEmpty;
            if (busy) quietSince = null;
            else quietSince ??= _clock.GetTimestamp();
            var idle = ListeningQuiet?.Invoke() is { } limits ? (anythingSaid ? limits.Quiet : limits.NothingSaid) : options.IdleTimeout;
            if (quietSince is { } q && _clock.GetElapsedTime(q) >= idle)
                return $"{idle.TotalSeconds:0} s with nothing said";
            var age = _clock.GetElapsedTime(readyAt);
            if (age >= options.MaxSession && !busy) return $"the {options.MaxSession.TotalMinutes:0}-minute session limit";
            if (age >= options.MaxSession + TimeSpan.FromSeconds(90)) return "the session limit, mid-reply";
        }
    }

    /// <summary>
    /// The driver's words for one turn, transcribed beside the conversation. Its place in the record is held now, so
    /// the reply that follows is recorded after it even though the words arrive seconds later.
    /// </summary>
    void TranscribeTurn(Func<ReadOnlyMemory<byte>, CancellationToken, Task<string?>> transcribe, byte[] pcm, CancellationToken ct)
    {
        if (pcm.Length == 0) return;
        var seq = Ledger?.Reserve("user");
        _ = Task.Run(async () =>
        {
            string? text = null;
            try
            {
                text = await transcribe(pcm, ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log($"Transcribing what you said failed: {ex.GetType().Name}.");
            }
            if (seq is { } s) Ledger!.Fill(s, text);
            if (!string.IsNullOrWhiteSpace(text)) Heard?.Invoke(text.Trim());
            if (AsksToStandBy(text)) _standByHeard = true;
        }, CancellationToken.None);
    }

    const string StoodByReason = "you asked it to stand by";
    const string BackToListeningReason = "back to what you were listening to";

    /// <summary>After a reply that ends the conversation: quiet before closing, the wait for a reply to begin, and the most it may take.</summary>
    internal static readonly TimeSpan EndReplySettle = TimeSpan.FromMilliseconds(400), EndReplyWait = TimeSpan.FromSeconds(6), EndReplyLimit = TimeSpan.FromSeconds(30);

    /// <summary>One <see cref="LocalTool.RunLive"/> call, off the event loop.</summary>
    async Task RunLocalAsync(RealtimeEvent.FunctionCall call, Func<string, CancellationToken, Task<LocalToolResult>> run, Action<LocalToolResult> deliver, Action finished, CancellationToken ct)
    {
        try
        {
            var result = await Task.Run(() => run(call.Arguments, ct), ct);
            _log($"{call.Name}: {(result.Output.Length <= 300 ? result.Output : result.Output[..300] + "…")}");
            deliver(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log($"{call.Name} failed: {ex.GetType().Name}: {ex.Message}");
            deliver(new LocalToolResult("That didn't work just now. Tell the driver."));
        }
        finally
        {
            finished();
        }
    }

    /// <summary>After stand_by, the least wait before closing, so a goodbye that is about to start isn't cut.</summary>
    internal static readonly TimeSpan StandByGrace = TimeSpan.FromMilliseconds(600);

    /// <summary>After stand_by, the most wait before closing, even if audio is still playing.</summary>
    internal static readonly TimeSpan StandByLimit = TimeSpan.FromSeconds(8);

    /// <summary>After waking with a held answer, how long the driver has to speak first before the model is told to say it.</summary>
    public TimeSpan HeldNoteAfter { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>Quiet while Litos works before the first "still working" beep.</summary>
    public TimeSpan WorkingToneAfter { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Between "still working" beeps while Litos keeps working.</summary>
    public TimeSpan WorkingToneEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Quiet needed before a tool result goes to a model that can't schedule it itself.</summary>
    internal static readonly TimeSpan ToolResultPause = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait for a model to carry on by itself after a result, before asking it to reply.</summary>
    internal static readonly TimeSpan AutoContinueWait = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// One ask_litos call, off the event loop: the conversation goes on (the driver can still talk) while Litos works.
    /// The answer goes to <paramref name="deliver"/>; the event loop hands it to the model at the right moment.
    /// </summary>
    async Task RunAskAsync(RealtimeEvent.FunctionCall call, Func<string, CancellationToken, Task<string>> ask, Action<string> deliver, Action finished, CancellationToken ct)
    {
        try
        {
            var task = RealtimeTools.TaskOf(call.Arguments);
            var answer = task is null
                ? "No request was given. Ask the driver what Litos should do."
                : await ask(task, ct);
            deliver(answer);
        }
        catch (OperationCanceledException)
        {
            // The session closed while Litos was working; nobody is waiting for the answer.
        }
        catch (Exception ex)
        {
            _log($"Ask Litos failed: {ex.GetType().Name}: {ex.Message}");
            deliver("Litos couldn't be asked just now. Tell the driver you couldn't check.");
        }
        finally
        {
            finished();
        }
    }

    static string Tools(RealtimeOptions options) =>
        (options.HasGoogleSearch, options.AskLitos) switch
        {
            (true, true) => " (Google Search, Litos on the PC)",
            (true, false) => " (Google Search)",
            (false, true) => " (Litos on the PC)",
            _ => " (no tools)",
        };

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
        readonly List<(byte[] Pcm, long At)> _chunks = new();
        int _bytes;

        public bool Overflowed { get; private set; }
        public IEnumerable<(byte[] Pcm, long At)> Chunks => _chunks;

        /// <param name="at">When the phone recorded it, so latency can later be measured from real time, not send time.</param>
        public void Add(ReadOnlySpan<byte> pcm, long at)
        {
            if (_bytes + pcm.Length > maxBytes)
            {
                Overflowed = true;
                return;
            }
            _chunks.Add((pcm.ToArray(), at));
            _bytes += pcm.Length;
        }

        public TimeSpan Duration(RealtimeOptions options) => TimeSpan.FromSeconds(_bytes / (options.SampleRate * 2.0));
    }

    /// <summary>
    /// The audio sent on this socket, by position (what providers report speech events against): when the phone recorded
    /// each part, and the last minute of the audio itself, so a driver's turn can be transcribed. Older is forgotten.
    /// </summary>
    internal sealed class StreamClock(int sampleRate)
    {
        readonly Queue<(double EndMs, long At, byte[] Pcm)> _frames = new();
        double _sentMs;
        readonly object _gate = new();

        const int MaxFrames = 3000; // 1 min of 20 ms frames (~2.9 MB at 24 kHz)

        public void Sent(ReadOnlySpan<byte> pcm, long recordedAt)
        {
            lock (_gate)
            {
                _sentMs += pcm.Length * 1000.0 / (sampleRate * 2);
                _frames.Enqueue((_sentMs, recordedAt, pcm.ToArray()));
                while (_frames.Count > MaxFrames) _frames.Dequeue();
            }
        }

        /// <summary>The audio between two positions (whatever of it is still kept).</summary>
        public byte[] Audio(long fromMs, long toMs)
        {
            lock (_gate)
            {
                var parts = new List<byte[]>();
                foreach (var (endMs, _, pcm) in _frames)
                {
                    var startMs = endMs - pcm.Length * 1000.0 / (sampleRate * 2);
                    if (endMs > fromMs && startMs < toMs) parts.Add(pcm);
                }
                return [.. parts.SelectMany(p => p)];
            }
        }

        /// <summary>When the audio at <paramref name="streamMs"/> was recorded, or null if unknown (no position, or too old).</summary>
        public long? RecordedAt(long streamMs)
        {
            if (streamMs <= 0) return null;
            lock (_gate)
            {
                foreach (var (endMs, at, _) in _frames)
                    if (endMs >= streamMs) return at;
                return null; // beyond what was sent: not trustworthy
            }
        }
    }
}
