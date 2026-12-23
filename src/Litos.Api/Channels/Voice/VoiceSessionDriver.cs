using System.Collections.Concurrent;
using System.Threading.Channels;
using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.Agent.Streaming;
using Litos.Tools.Shell;
using Litos.VoiceDrive.Contracts;
using Microsoft.Extensions.Logging;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Turn-driving half of the voice bridge (docs/ReadMe_VoiceDrive.md §7), the counterpart of
/// TelegramSessionDriver: acknowledges each request at once, drives AgentWorker inside
/// ChannelContext "voice", and sends the composed replies back.
///
/// The turn's cancellation token belongs to this driver, not to any connection, so a phone in a
/// dead zone never cancels a turn (the reason SQS was chosen, §2). Only a <c>cancel</c> request
/// or host shutdown ends one early.
///
/// <see cref="HandleAsync"/> returns as soon as a turn is started; the replies are streamed in
/// the background. That keeps the bridge's receive loop free, so a <c>cancel</c> for a running
/// turn is picked up while that turn is still talking.
///
/// Live mode (docs/ReadMe_VoiceDrive_S2S.md §6–8) adds three requests: <c>ask</c> runs like a turn (or, with
/// Background, as a background job), <c>recall</c> searches history without an agent turn, and <c>checkpoint</c>
/// saves the live conversation into history and is acked only once it is saved. Long-term memory (<see cref="LiveMemory"/>):
/// <c>profile</c> answers with what Litos remembers about the driver, and a memory pass runs once a journey's conversation
/// has been quiet for <c>memoryPassAfter</c>.
/// </summary>
public sealed class VoiceSessionDriver(
    AgentWorker worker,
    IVoiceQueue queue,
    ILogger<VoiceSessionDriver> logger,
    Func<DateTimeOffset>? clock = null,
    ITranscriptStore? transcripts = null,
    VoiceJobs? jobs = null,
    string? sessionsRoot = null,
    VoiceConfigStore? voiceConfig = null,
    TimeSpan? memoryPassAfter = null,
    SharedFileIntake? sharedFiles = null,
    VoiceNotes? notes = null)
{
    public const string ChannelName = "voice";
    public static SessionOwner Owner { get; } = new(ChannelName);

    /// <summary>How often a quiet reply stream checks for stale text to release.</summary>
    internal static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, ActiveVoiceTurn> _active = new();

    // One of each per driver: the ingest's per-journey lock must be shared by every checkpoint of a journey.
    private readonly S2sHistoryIngest? _ingest = transcripts is null ? null : new S2sHistoryIngest(transcripts);
    private readonly LiveAskContext? _askContext = transcripts is null ? null : new LiveAskContext(transcripts);

    /// <summary>How long a journey's conversation must be quiet (no new lines) before Litos goes through it for memory.</summary>
    private readonly TimeSpan _memoryPassAfter = memoryPassAfter ?? TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _memoryPassTimers = new();
    private readonly SemaphoreSlim _oneMemoryPass = new(1, 1);
    private Task _housekeeping = Task.CompletedTask;

    /// <summary>The memory tools are on for voice turns (the Voice page's Long-term memory row); without them neither runs.</summary>
    private bool MemoryOn => voiceConfig is null || voiceConfig.Current.MemoryPermission == ToolPermission.Full;

    /// <summary>The last profile or memory pass started, for tests.</summary>
    internal Task WhenHousekeepingDoneAsync() => _housekeeping;

    public async Task HandleAsync(VoiceRequest request, CancellationToken ct)
    {
        switch (request.Type)
        {
            case VoiceRequestTypes.Ping:
                await SendAsync(request.SessionId, new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);
                return;

            case VoiceRequestTypes.Cancel:
                if (_active.TryGetValue(request.SessionId, out var running))
                {
                    logger.LogInformation("Voice cancel for session {SessionId}", request.SessionId);
                    await running.Cancellation.CancelAsync();
                }
                return;

            case VoiceRequestTypes.Turn:
            case VoiceRequestTypes.Ask when request.Background != true:
                await StartOrSteerAsync(request, ct);
                return;

            case VoiceRequestTypes.Ask:
                await StartBackgroundAskAsync(request, ct);
                return;

            case VoiceRequestTypes.Recall:
                await RecallAsync(request, ct);
                return;

            case VoiceRequestTypes.Checkpoint:
                await CheckpointAsync(request, ct);
                return;

            case VoiceRequestTypes.Profile:
                await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);
                _housekeeping = Task.Run(() => ProfileAsync(request), CancellationToken.None); // a turn: off the receive loop
                return;

            case VoiceRequestTypes.ShareUpload:
                var upload = sharedFiles is null
                    ? new VoiceUpload(request.Share!.FileId, null, null, default, SharedFileIntake.NoBucket)
                    : await sharedFiles.PrepareAsync(request.DeviceId, request.Share!, ct);
                if (upload is not null)
                    await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Upload, request.TurnId, 0, null) with { Upload = upload }, ct);
                return;

            case VoiceRequestTypes.ShareReady:
                sharedFiles?.Start(request.DeviceId, request.Share!); // reading it takes a while: off the receive loop
                return;
        }
    }

    /// <summary>What Litos remembers about the driver, and the open notes and to-dos, as one say (none when there's nothing), then done.</summary>
    private async Task ProfileAsync(VoiceRequest request)
    {
        string? profile = null;
        try
        {
            if (MemoryOn && VoiceProtocol.LiveJourneyId(request.SessionId) is { } journeyId)
            {
                var (ok, reply) = await RunQuietTurnAsync(LiveMemory.ProfileSessionId(journeyId), request.DeviceId, LiveMemory.ProfileRequest, TimeSpan.FromMinutes(2));
                if (ok) profile = LiveMemory.ProfileFrom(reply);
                logger.LogInformation("Voice profile for journey {JourneyId}: {Chars} characters", journeyId, profile?.Length ?? 0);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Voice profile for session {SessionId} failed", request.SessionId);
        }
        // The open notes and to-dos (§13.11), read straight from their files: no turn, and sent even with memory off.
        string? openNotes = null;
        try
        {
            if (notes is not null && VoiceProtocol.LiveJourneyId(request.SessionId) is not null)
                openNotes = await notes.OpenSummaryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Voice notes summary for session {SessionId} failed", request.SessionId);
        }
        profile = (profile, openNotes) switch
        {
            (null, null) => null,
            (null, _) => openNotes,
            (_, null) => profile,
            _ => profile + "\n" + openNotes,
        };
        var seq = 1;
        if (profile is not null) await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Say, request.TurnId, seq++, profile), CancellationToken.None);
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Done, request.TurnId, seq, null), CancellationToken.None);
    }

    /// <summary>
    /// New lines in a journey's conversation: (re)starts its quiet timer, so the memory pass runs once the conversation
    /// has gone quiet (the driver stood by, or stopped) rather than after every checkpoint.
    /// </summary>
    private void ScheduleMemoryPass(string journeyId, string deviceId)
    {
        if (_askContext is null || !MemoryOn) return;
        var timer = new CancellationTokenSource();
        if (_memoryPassTimers.TryRemove(journeyId, out var earlier)) earlier.Cancel();
        _memoryPassTimers[journeyId] = timer;
        _housekeeping = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_memoryPassAfter, timer.Token);
            }
            catch (OperationCanceledException)
            {
                return; // more was said: a later timer takes over
            }
            _memoryPassTimers.TryRemove(new KeyValuePair<string, CancellationTokenSource>(journeyId, timer));
            await MemoryPassAsync(journeyId, deviceId);
        }, CancellationToken.None);
    }

    /// <summary>Litos goes through the conversation it hasn't yet, a part at a time, and saves what lasts.</summary>
    private async Task MemoryPassAsync(string journeyId, string deviceId)
    {
        await _oneMemoryPass.WaitAsync();
        try
        {
            var session = LiveMemory.PassSessionId(journeyId);
            while (true)
            {
                var (lines, _) = await _askContext!.NewLinesAsync(Owner, journeyId, session, LiveMemory.RememberedFileName, CancellationToken.None);
                if (!lines.Any(l => l.Text.StartsWith("Driver: ", StringComparison.Ordinal))) return; // nothing the driver said

                // Oldest first, up to the budget; the rest goes in the next part.
                var part = new List<(int Seq, string Text)>();
                var used = 0;
                foreach (var line in lines)
                {
                    if (part.Count > 0 && used + line.Text.Length > LiveAskContext.MaxContextChars) break;
                    part.Add(line);
                    used += line.Text.Length + 1;
                }
                var (ok, reply) = await RunQuietTurnAsync(session, deviceId, LiveMemory.PassRequest([.. part.Select(l => l.Text)]), TimeSpan.FromMinutes(5));
                if (!ok)
                {
                    logger.LogWarning("Memory pass for journey {JourneyId} didn't finish; it runs again after the next new lines", journeyId);
                    return;
                }
                await _askContext.MarkAsync(Owner, session, LiveMemory.RememberedFileName, part[^1].Seq, CancellationToken.None);
                logger.LogInformation("Memory pass for journey {JourneyId} through line {Seq}: {Reply}", journeyId, part[^1].Seq, reply);
                if (part.Count == lines.Count) return;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Memory pass for journey {JourneyId} failed", journeyId);
        }
        finally
        {
            _oneMemoryPass.Release();
        }
    }

    /// <summary>
    /// A Litos turn nobody listens to (profile, memory pass), in the voice channel so voice.json gates its tools. Returns
    /// whether it finished and the text after its last tool call (its answer).
    /// </summary>
    private async Task<(bool Ok, string Text)> RunQuietTurnAsync(string sessionId, string deviceId, string text, TimeSpan limit)
    {
        using var cts = new CancellationTokenSource(limit);
        ChannelReader<AgentEvent>? events = null;
        TurnOutcome outcome = default;
        await ChannelContext.RunAsAsync(ChannelName, deviceId, () =>
        {
            events = worker.StartOrSteerTurn(Owner, sessionId, [new TextBlock(text)], cts.Token, out outcome);
            return Task.CompletedTask;
        });
        if (outcome != TurnOutcome.Started || events is null) return (false, "");

        var answer = new System.Text.StringBuilder();
        var failed = false;
        await foreach (var evt in events.ReadAllAsync(CancellationToken.None))
        {
            switch (evt)
            {
                case ToolCallStarted:
                    answer.Clear();
                    break;
                case TextDelta delta:
                    answer.Append(delta.Text);
                    break;
                case ErrorOccurred error:
                    failed = true;
                    logger.LogWarning(error.Exception, "Voice housekeeping turn in {SessionId} failed: {Message}", sessionId, error.Exception.Message);
                    break;
            }
        }
        return (!failed && !cts.IsCancellationRequested, answer.ToString().Trim());
    }

    /// <summary>ask_litos with background: a background job; the reply only says it started, the result comes as a notice.</summary>
    private async Task StartBackgroundAskAsync(VoiceRequest request, CancellationToken ct)
    {
        var task = await LiveContextAsync(request, ct); // a job working from the conversation needs it too
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);
        string line;
        if (jobs is null)
        {
            line = "Background tasks aren't available on this PC.";
        }
        else
        {
            var title = string.Join(' ', request.Text!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6));
            var job = await jobs.StartAsync(title, task, request.SessionId, request.DeviceId);
            line = job is null
                ? $"Not started: {VoiceJobs.MaxRunning} background tasks are already running."
                : $"Started background task {job.Id} (\"{job.Title}\"). Litos will report the result when it finishes.";
        }
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Say, request.TurnId, 1, line), ct);
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Done, request.TurnId, 2, null), ct);
    }

    /// <summary>recall_conversations: a history search, no agent turn, so it is quick and works whatever the model is doing.</summary>
    private async Task RecallAsync(VoiceRequest request, CancellationToken ct)
    {
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);
        if (transcripts is null)
        {
            await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Error, request.TurnId, 1, "History isn't available on this PC."), ct);
            await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Done, request.TurnId, 2, null), ct);
            return;
        }
        string text;
        try
        {
            text = await new History.ConversationHistoryTool(transcripts, sessionsRoot)
                .RecallAsync(Owner, request.Text, request.Limit ?? 3, VoiceProtocol.LiveJourneyId(request.SessionId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Voice recall failed for session {SessionId}", request.SessionId);
            text = "Couldn't search the history just now.";
        }
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Say, request.TurnId, 1, text), ct);
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Done, request.TurnId, 2, null), ct);
    }

    /// <summary>A live conversation checkpoint: saved into history, then acked. No ack means the phone keeps it and tries again.</summary>
    private async Task CheckpointAsync(VoiceRequest request, CancellationToken ct)
    {
        if (transcripts is null) return;
        try
        {
            var added = await _ingest!.UpsertAsync(Owner, request.Checkpoint!, ct);
            if (added > 0) ScheduleMemoryPass(request.Checkpoint!.JourneyId, request.DeviceId);
            logger.LogInformation("Voice checkpoint {Version} of journey {JourneyId}: {Added} new lines",
                request.Checkpoint!.Version, request.Checkpoint.JourneyId, added);
            await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Voice checkpoint for journey {JourneyId} could not be saved", request.Checkpoint!.JourneyId);
        }
    }

    private static VoiceReply Reply(string type, string turnId, int seq, string? text) => new(VoiceProtocol.Version, type, turnId, seq, text);

    /// <summary>
    /// A live-mode ask, with the conversation Litos hasn't seen yet in front of it: the checkpoint riding on the ask is
    /// saved first, then everything said since the last ask is added. If history isn't available, just the request.
    /// </summary>
    private async Task<string> LiveContextAsync(VoiceRequest request, CancellationToken ct)
    {
        if (_ingest is null || _askContext is null) return request.Text!;
        try
        {
            if (request.Checkpoint is { } checkpoint && await _ingest.UpsertAsync(Owner, checkpoint, ct) > 0)
                ScheduleMemoryPass(checkpoint.JourneyId, request.DeviceId);
            return await _askContext.BuildAsync(Owner, request.SessionId, request.Text!, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Live conversation context for {SessionId} could not be added", request.SessionId);
            return request.Text!;
        }
    }

    /// <summary>The background reply stream of the session's running turn, or a completed task. For tests and shutdown.</summary>
    internal Task WhenTurnCompleteAsync(string sessionId) =>
        _active.TryGetValue(sessionId, out var turn) ? turn.Streaming : Task.CompletedTask;

    private async Task StartOrSteerAsync(VoiceRequest request, CancellationToken ct)
    {
        var text = request.Text!;
        if (request.Type == VoiceRequestTypes.Ask)
            text = await LiveContextAsync(request, ct);

        // The ack goes first: it is what tells the phone the PC is alive (§5 timing rules). For an ask it also means
        // the conversation it carried is saved.
        await SendAsync(request.SessionId, new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);

        var turn = new ActiveVoiceTurn(request.TurnId, CancellationTokenSource.CreateLinkedTokenSource(ct));
        ChannelReader<AgentEvent>? events = null;
        TurnOutcome outcome = default;
        await ChannelContext.RunAsAsync(ChannelName, request.DeviceId, () =>
        {
            events = worker.StartOrSteerTurn(Owner, request.SessionId, [new TextBlock(text)], turn.Cancellation.Token, out outcome);
            return Task.CompletedTask;
        });

        if (outcome == TurnOutcome.Started && events is not null)
        {
            _active[request.SessionId] = turn;
            turn.Streaming = StreamRepliesAsync(request.SessionId, turn, events, request.Text);
            return;
        }

        turn.Cancellation.Dispose();

        // Steered into the session's running turn: its answer now belongs to this newer turn id,
        // which is the one the phone is waiting on.
        if (_active.TryGetValue(request.SessionId, out var existing))
        {
            existing.ReplyTurnId = request.TurnId;
            return;
        }

        // Steered into a turn this driver doesn't own (another channel on the same session id,
        // which pairing makes practically impossible): nothing will come back for this turn id.
        await SendAsync(request.SessionId, new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Done, request.TurnId, 1, null), ct);
    }

    private async Task StreamRepliesAsync(string sessionId, ActiveVoiceTurn turn, ChannelReader<AgentEvent> events, string? request)
    {
        var composer = new VoiceReplyComposer(_clock, request);
        try
        {
            // Wakes every TickInterval while no event comes, so text that stopped arriving
            // mid-sentence still goes out once stale (docs/ReadMe_VoiceDriveConversation.md §4.1).
            Task<bool>? waiting = null;
            while (true)
            {
                waiting ??= events.WaitToReadAsync(CancellationToken.None).AsTask();
                if (!waiting.IsCompleted && await Task.WhenAny(waiting, Task.Delay(TickInterval)) != waiting)
                {
                    foreach (var reply in composer.Tick())
                        await SendComposedAsync(sessionId, turn, reply);
                    continue;
                }

                if (!await waiting)
                    break;
                waiting = null;

                while (events.TryRead(out var evt))
                {
                    // The phone only hears "something went wrong on the computer", so the reason has to be here.
                    if (evt is ErrorOccurred error)
                        logger.LogWarning(error.Exception, "Voice turn {TurnId} in session {SessionId} failed: {Message}",
                            turn.ReplyTurnId, sessionId, error.Exception.Message);
                    foreach (var reply in composer.OnEvent(evt))
                        await SendComposedAsync(sessionId, turn, reply);
                }
            }

            foreach (var reply in composer.Finish())
                await SendComposedAsync(sessionId, turn, reply);

            if (!composer.SaidAnything && !turn.Cancellation.IsCancellationRequested)
                await SendComposedAsync(sessionId, turn, new ComposedReply(VoiceReplyTypes.Error, VoiceReplyComposer.NoAnswerText));

            await SendComposedAsync(sessionId, turn, new ComposedReply(VoiceReplyTypes.Done, null));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Voice reply stream failed for session {SessionId}", sessionId);
        }
        finally
        {
            _active.TryRemove(new KeyValuePair<string, ActiveVoiceTurn>(sessionId, turn));
            turn.Cancellation.Dispose();
        }
    }

    private Task SendComposedAsync(string sessionId, ActiveVoiceTurn turn, ComposedReply reply) =>
        SendAsync(sessionId, new VoiceReply(VoiceProtocol.Version, reply.Type, turn.ReplyTurnId, turn.NextSeq(), reply.Text), CancellationToken.None);

    private async Task SendAsync(string sessionId, VoiceReply reply, CancellationToken ct)
    {
        try
        {
            await queue.SendReplyAsync(reply, sessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A lost reply is a gap in what the phone hears, not a reason to stop the turn: the
            // whole answer is in the session transcript regardless.
            logger.LogWarning(ex, "Could not send voice reply {Type} for turn {TurnId}", reply.Type, reply.TurnId);
        }
    }

    private sealed class ActiveVoiceTurn(string turnId, CancellationTokenSource cancellation)
    {
        private int _seq; // 0 is every turn id's ack

        public CancellationTokenSource Cancellation { get; } = cancellation;

        /// <summary>The turn id the phone is currently waiting on: the original one, or the latest that steered into this turn.</summary>
        public volatile string ReplyTurnId = turnId;

        public Task Streaming { get; set; } = Task.CompletedTask;

        public int NextSeq() => Interlocked.Increment(ref _seq);
    }
}
