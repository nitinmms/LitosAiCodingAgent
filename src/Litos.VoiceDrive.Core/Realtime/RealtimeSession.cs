using System.Threading.Channels;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>Where a live session runs. Each has its own key and its own wire protocol.</summary>
public enum RealtimeProvider
{
    /// <summary>OpenRouter's realtime alpha (OpenAI Realtime events): Fish, Gemini, Qwen, GPT and others, on an OpenRouter key.</summary>
    OpenRouter,

    /// <summary>Google's Gemini Live API directly (BidiGenerateContent), on a Gemini API key.</summary>
    Gemini,
}

/// <summary>Setting up the session failed after the socket opened (the server refused the setup, or never answered).</summary>
public sealed class RealtimeSetupException(string message) : Exception(message);

/// <summary>
/// One live speech-to-speech session, whatever the provider: connect, send microphone audio, read events. Disposing
/// closes the socket, which ends the billing. A session is one socket: reconnecting means a new session.
/// </summary>
public interface IRealtimeSession : IAsyncDisposable
{
    Task ConnectAsync(string apiKey, CancellationToken ct);

    /// <summary>Server events after setup, in order, already translated to <see cref="RealtimeEvent"/>. Completes when the socket closes.</summary>
    ChannelReader<RealtimeEvent> Events { get; }

    /// <summary>Queues microphone audio (PCM16 mono at the session's sample rate). Never blocks.</summary>
    void SendAudio(ReadOnlySpan<byte> pcm);

    /// <summary>The result of a function call, sent once per call.</summary>
    void SendFunctionOutput(string callId, string name, string output);

    /// <summary>
    /// True when the provider itself fits a late tool result into the conversation (Gemini's non-blocking functions with
    /// WHEN_IDLE scheduling), so it can be sent the moment it's ready. False when the app must wait for a pause, send
    /// it, and ask for a reply (<see cref="RequestResponse"/>) if the model doesn't carry on by itself (OpenRouter).
    /// </summary>
    bool SchedulesToolResults { get; }

    /// <summary>Asks the model to speak now (after a tool result arrived in a pause). A no-op where the provider schedules results.</summary>
    void RequestResponse();

    /// <summary>
    /// Gives the model a note as a user turn and asks it to speak now (an answer from Litos that arrived while it was
    /// standing by). Not the driver's words: the note says what to tell them.
    /// </summary>
    void SendNote(string text);

    /// <summary>The provider sends the caller's words as <see cref="RealtimeEvent.InputTranscript"/> (Gemini); otherwise the app transcribes them itself.</summary>
    bool TranscribesCaller { get; }

    /// <summary>Why the session ended, once <see cref="Events"/> has completed.</summary>
    string? CloseReason { get; }
}

/// <summary>
/// The plumbing every provider shares: one loop reads and translates server events, one writer sends, so sends never
/// overlap on the socket; microphone audio is dropped rather than piling up if the network stalls.
/// </summary>
public abstract class RealtimeSessionBase : IRealtimeSession
{
    readonly CancellationTokenSource _life = new();
    readonly Channel<string> _outbox = Channel.CreateBounded<string>(new BoundedChannelOptions(200)
    {
        FullMode = BoundedChannelFullMode.DropOldest, // ~4 s of 20 ms frames
        SingleReader = true,
    });
    readonly Channel<RealtimeEvent> _events = Channel.CreateUnbounded<RealtimeEvent>(new UnboundedChannelOptions { SingleWriter = true });
    Task? _sender, _receiver;
    int _disposed;

    protected RealtimeSessionBase(IRealtimeTransport transport, RealtimeOptions options, Action<string> log)
    {
        Transport = transport;
        Options = options;
        Log = log;
    }

    protected IRealtimeTransport Transport { get; }
    protected RealtimeOptions Options { get; }
    protected Action<string> Log { get; }

    public ChannelReader<RealtimeEvent> Events => _events.Reader;
    public string? CloseReason => Transport.CloseReason;

    public async Task ConnectAsync(string apiKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Options.ConnectTimeout);
        try
        {
            await Transport.ConnectAsync(Options.Url, Headers(apiKey), timeout.Token);
            await HandshakeAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RealtimeSetupException($"No session within {Options.ConnectTimeout.TotalSeconds:0} s.");
        }
        _sender = Task.Run(SendLoopAsync);
        _receiver = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>How the key goes on the connection request.</summary>
    protected abstract IReadOnlyDictionary<string, string> Headers(string apiKey);

    /// <summary>Everything between the socket opening and the session being ready for audio.</summary>
    protected abstract Task HandshakeAsync(CancellationToken ct);

    /// <summary>One server message as zero or more events.</summary>
    protected abstract IEnumerable<RealtimeEvent> Translate(string json);

    protected abstract string AudioMessage(ReadOnlySpan<byte> pcm);

    protected abstract string FunctionOutputMessage(string callId, string name, string output);

    public abstract bool SchedulesToolResults { get; }

    public abstract bool TranscribesCaller { get; }

    /// <summary>The message that makes the model reply now, or null where there is none.</summary>
    protected virtual string? ResponseRequestMessage => null;

    public void RequestResponse()
    {
        if (ResponseRequestMessage is { } message && Volatile.Read(ref _disposed) == 0) _outbox.Writer.TryWrite(message);
    }

    /// <summary>The messages that put a note to the model as a user turn and make it reply.</summary>
    protected abstract IEnumerable<string> NoteMessages(string text);

    public void SendNote(string text)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        foreach (var message in NoteMessages(text)) _outbox.Writer.TryWrite(message);
    }

    /// <summary>The next message during the handshake; throws if the server closes first.</summary>
    protected async Task<string> ReceiveDuringSetupAsync(CancellationToken ct) =>
        await Transport.ReceiveAsync(ct) ?? throw new RealtimeSetupException($"The server closed the session while setting up ({Transport.CloseReason}).");

    public void SendAudio(ReadOnlySpan<byte> pcm)
    {
        if (Volatile.Read(ref _disposed) == 0) _outbox.Writer.TryWrite(AudioMessage(pcm));
    }

    public void SendFunctionOutput(string callId, string name, string output)
    {
        if (Volatile.Read(ref _disposed) == 0) _outbox.Writer.TryWrite(FunctionOutputMessage(callId, name, output));
    }

    async Task SendLoopAsync()
    {
        try
        {
            await foreach (var message in _outbox.Reader.ReadAllAsync(_life.Token))
                await Transport.SendAsync(message, _life.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log($"Realtime send failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    async Task ReceiveLoopAsync()
    {
        try
        {
            while (await Transport.ReceiveAsync(_life.Token) is { } json)
            {
                List<RealtimeEvent> events;
                try
                {
                    events = Translate(json).ToList();
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or InvalidOperationException)
                {
                    Log($"Realtime: unreadable server event skipped ({ex.Message}).");
                    continue;
                }
                foreach (var e in events) await _events.Writer.WriteAsync(e, _life.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log($"Realtime receive failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _events.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _outbox.Writer.TryComplete();
        using (var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await Transport.CloseAsync(closing.Token);
        await _life.CancelAsync();
        foreach (var loop in new[] { _sender, _receiver })
            if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _events.Writer.TryComplete();
        await Transport.DisposeAsync();
        _life.Dispose();
    }

    /// <summary>The session for <paramref name="options"/>' provider.</summary>
    public static IRealtimeSession Create(RealtimeOptions options, IRealtimeTransport transport, Action<string> log) => options.Provider switch
    {
        RealtimeProvider.Gemini => new GeminiLiveSession(transport, options, log),
        _ => new OpenRouterRealtimeSession(transport, options, log),
    };
}

/// <summary>
/// OpenRouter's realtime alpha (docs/ReadMe_VoiceDrive_S2S.md §5.1–5.4): session.created → session.update →
/// session.updated, then OpenAI Realtime events both ways. Works for every speech-to-speech model OpenRouter lists.
/// </summary>
public sealed class OpenRouterRealtimeSession(IRealtimeTransport transport, RealtimeOptions options, Action<string> log)
    : RealtimeSessionBase(transport, options, log)
{
    protected override IReadOnlyDictionary<string, string> Headers(string apiKey) =>
        new Dictionary<string, string> { ["Authorization"] = "Bearer " + apiKey };

    protected override async Task HandshakeAsync(CancellationToken ct)
    {
        await WaitForAsync<RealtimeEvent.SessionCreated>(ct);
        await Transport.SendAsync(RealtimeProtocol.SessionUpdate(Options), ct);
        await WaitForAsync<RealtimeEvent.SessionUpdated>(ct);
    }

    async Task WaitForAsync<T>(CancellationToken ct) where T : RealtimeEvent
    {
        while (true)
        {
            switch (RealtimeProtocol.Parse(await ReceiveDuringSetupAsync(ct)))
            {
                case T:
                    return;
                case RealtimeEvent.Error error:
                    // Any error during setup means the session isn't as asked (an unsupported option drops the whole update).
                    throw new RealtimeSetupException($"Setup refused: {error.Code} {error.Message}");
            }
        }
    }

    protected override IEnumerable<RealtimeEvent> Translate(string json) => [RealtimeProtocol.Parse(json)];

    protected override string AudioMessage(ReadOnlySpan<byte> pcm) => RealtimeProtocol.AppendAudio(pcm);

    protected override string FunctionOutputMessage(string callId, string name, string output) => RealtimeProtocol.FunctionOutput(callId, output);

    /// <summary>OpenAI Realtime has no scheduling: a result sent mid-reply can be half-used and dropped (live probe, 2026-12-18).</summary>
    public override bool SchedulesToolResults => false;

    /// <summary>OpenRouter refuses audio.input.transcription (live probe, 2026-12-18).</summary>
    public override bool TranscribesCaller => false;

    protected override string? ResponseRequestMessage => """{"type":"response.create"}""";

    protected override IEnumerable<string> NoteMessages(string text) =>
    [
        new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "conversation.item.create",
            ["item"] = new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["type"] = "input_text", ["text"] = text }),
            },
        }.ToJsonString(),
        """{"type":"response.create"}""",
    ];
}
