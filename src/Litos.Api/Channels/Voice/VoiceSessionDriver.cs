using System.Collections.Concurrent;
using System.Threading.Channels;
using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.Agent.Streaming;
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
/// saves the live conversation into history and is acked only once it is saved.
/// </summary>
public sealed class VoiceSessionDriver(
    AgentWorker worker,
    IVoiceQueue queue,
    ILogger<VoiceSessionDriver> logger,
    Func<DateTimeOffset>? clock = null,
    ITranscriptStore? transcripts = null,
    VoiceJobs? jobs = null,
    string? sessionsRoot = null)
{
    public const string ChannelName = "voice";
    public static SessionOwner Owner { get; } = new(ChannelName);

    /// <summary>How often a quiet reply stream checks for stale text to release.</summary>
    internal static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, ActiveVoiceTurn> _active = new();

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
        }
    }

    /// <summary>ask_litos with background: a background job; the reply only says it started, the result comes as a notice.</summary>
    private async Task StartBackgroundAskAsync(VoiceRequest request, CancellationToken ct)
    {
        await SendAsync(request.SessionId, Reply(VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);
        string line;
        if (jobs is null)
        {
            line = "Background tasks aren't available on this PC.";
        }
        else
        {
            var title = string.Join(' ', request.Text!.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6));
            var job = await jobs.StartAsync(title, request.Text!, request.SessionId, request.DeviceId);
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
            var added = await new S2sHistoryIngest(transcripts).UpsertAsync(Owner, request.Checkpoint!, ct);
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

    /// <summary>The background reply stream of the session's running turn, or a completed task. For tests and shutdown.</summary>
    internal Task WhenTurnCompleteAsync(string sessionId) =>
        _active.TryGetValue(sessionId, out var turn) ? turn.Streaming : Task.CompletedTask;

    private async Task StartOrSteerAsync(VoiceRequest request, CancellationToken ct)
    {
        // The ack goes first: it is what tells the phone the PC is alive (§5 timing rules).
        await SendAsync(request.SessionId, new VoiceReply(VoiceProtocol.Version, VoiceReplyTypes.Ack, request.TurnId, 0, null), ct);

        var turn = new ActiveVoiceTurn(request.TurnId, CancellationTokenSource.CreateLinkedTokenSource(ct));
        ChannelReader<AgentEvent>? events = null;
        TurnOutcome outcome = default;
        await ChannelContext.RunAsAsync(ChannelName, request.DeviceId, () =>
        {
            events = worker.StartOrSteerTurn(Owner, request.SessionId, [new TextBlock(request.Text!)], turn.Cancellation.Token, out outcome);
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
