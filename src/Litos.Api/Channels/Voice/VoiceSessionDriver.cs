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
/// </summary>
public sealed class VoiceSessionDriver(
    AgentWorker worker,
    IVoiceQueue queue,
    ILogger<VoiceSessionDriver> logger,
    Func<DateTimeOffset>? clock = null)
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
                await StartOrSteerAsync(request, ct);
                return;
        }
    }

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
