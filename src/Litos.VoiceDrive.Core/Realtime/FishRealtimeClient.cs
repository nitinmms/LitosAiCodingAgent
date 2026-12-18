using System.Threading.Channels;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>Setting up the session failed after the socket opened (the server answered session.update with an error, or never answered).</summary>
public sealed class RealtimeSetupException(string message) : Exception(message);

/// <summary>
/// One live session with the realtime model (docs/ReadMe_VoiceDrive_S2S.md §5.1–5.4). <see cref="ConnectAsync"/> opens
/// the socket and does the handshake (session.created → session.update → session.updated); after that one loop reads
/// events into <see cref="Events"/> and one writer sends, so sends never overlap on the socket. Disposing closes the
/// socket, which ends the billing. A client is one socket: reconnecting means a new client.
/// </summary>
public sealed class FishRealtimeClient : IAsyncDisposable
{
    readonly IRealtimeTransport _transport;
    readonly RealtimeOptions _options;
    readonly Action<string> _log;
    readonly CancellationTokenSource _life = new();
    // Bounded: if the network stalls, old microphone audio is dropped rather than piling up (~4 s at 20 ms frames).
    readonly Channel<string> _outbox = Channel.CreateBounded<string>(new BoundedChannelOptions(200)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    readonly Channel<RealtimeEvent> _events = Channel.CreateUnbounded<RealtimeEvent>(new UnboundedChannelOptions { SingleWriter = true });
    Task? _sender, _receiver;
    int _disposed;

    public FishRealtimeClient(IRealtimeTransport transport, RealtimeOptions options, Action<string> log)
    {
        _transport = transport;
        _options = options;
        _log = log;
    }

    /// <summary>Server events after the handshake, in order. Completes when the socket closes.</summary>
    public ChannelReader<RealtimeEvent> Events => _events.Reader;

    /// <summary>Why the session ended, once <see cref="Events"/> has completed.</summary>
    public string? CloseReason => _transport.CloseReason;

    public async Task ConnectAsync(string apiKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.ConnectTimeout);
        try
        {
            await _transport.ConnectAsync(_options.Url, apiKey, timeout.Token);
            await WaitForAsync<RealtimeEvent.SessionCreated>(timeout.Token);
            await _transport.SendAsync(RealtimeProtocol.SessionUpdate(_options), timeout.Token);
            await WaitForAsync<RealtimeEvent.SessionUpdated>(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RealtimeSetupException($"No session within {_options.ConnectTimeout.TotalSeconds:0} s.");
        }
        _sender = Task.Run(SendLoopAsync);
        _receiver = Task.Run(ReceiveLoopAsync);
    }

    async Task WaitForAsync<T>(CancellationToken ct) where T : RealtimeEvent
    {
        while (true)
        {
            var json = await _transport.ReceiveAsync(ct)
                ?? throw new RealtimeSetupException($"The server closed the session while setting up ({_transport.CloseReason}).");
            switch (RealtimeProtocol.Parse(json))
            {
                case T:
                    return;
                case RealtimeEvent.Error error:
                    // Any error during setup means the session isn't as asked (an unsupported option drops the whole update).
                    throw new RealtimeSetupException($"Setup refused: {error.Code} {error.Message}");
            }
        }
    }

    /// <summary>Queues microphone audio (PCM16 mono at <see cref="RealtimeOptions.SampleRate"/>). Never blocks.</summary>
    public void SendAudio(ReadOnlySpan<byte> pcm)
    {
        if (Volatile.Read(ref _disposed) == 0) _outbox.Writer.TryWrite(RealtimeProtocol.AppendAudio(pcm));
    }

    public void SendFunctionOutput(string callId, string output)
    {
        if (Volatile.Read(ref _disposed) == 0) _outbox.Writer.TryWrite(RealtimeProtocol.FunctionOutput(callId, output));
    }

    async Task SendLoopAsync()
    {
        try
        {
            await foreach (var message in _outbox.Reader.ReadAllAsync(_life.Token))
                await _transport.SendAsync(message, _life.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log($"Realtime send failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    async Task ReceiveLoopAsync()
    {
        try
        {
            while (await _transport.ReceiveAsync(_life.Token) is { } json)
            {
                RealtimeEvent e;
                try
                {
                    e = RealtimeProtocol.Parse(json);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
                {
                    _log($"Realtime: unreadable server event skipped ({ex.Message}).");
                    continue;
                }
                await _events.Writer.WriteAsync(e, _life.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log($"Realtime receive failed: {ex.GetType().Name}: {ex.Message}");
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
            await _transport.CloseAsync(closing.Token);
        await _life.CancelAsync();
        foreach (var loop in new[] { _sender, _receiver })
            if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _events.Writer.TryComplete();
        await _transport.DisposeAsync();
        _life.Dispose();
    }
}
