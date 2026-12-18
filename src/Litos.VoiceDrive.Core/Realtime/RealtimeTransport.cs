using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>The text WebSocket under a <see cref="IRealtimeSession"/>; tests replace it with recorded events.</summary>
public interface IRealtimeTransport : IAsyncDisposable
{
    /// <summary>Opens the socket; <paramref name="headers"/> carry the key, so they are never logged.</summary>
    Task ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct);

    /// <summary>Sends one whole message. Callers never overlap sends (the client has one writer).</summary>
    Task SendAsync(string message, CancellationToken ct);

    /// <summary>The next whole message, reassembled from its frames; null once the socket has closed.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);

    Task CloseAsync(CancellationToken ct);

    /// <summary>Why the server closed the socket, when it did ("4002 …", "1008 budget_exhausted").</summary>
    string? CloseReason { get; }
}

/// <summary>A connect refused with an HTTP status before the WebSocket opened (401 key, 402 credit, 403 access, 429 busy).</summary>
public sealed class RealtimeConnectException(HttpStatusCode? status, string message, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>Retrying with the same key won't help: wrong or revoked key, no credit, or no realtime access.</summary>
    public bool Fatal => Status is HttpStatusCode.Unauthorized or HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden;
}

public sealed class WebSocketTransport : IRealtimeTransport
{
    readonly ClientWebSocket _socket = new();
    readonly byte[] _buffer = new byte[64 * 1024];

    public string? CloseReason { get; private set; }

    public async Task ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        foreach (var (name, value) in headers) _socket.Options.SetRequestHeader(name, value);
        _socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await _socket.ConnectAsync(url, ct);
        }
        catch (WebSocketException ex) when (_socket.HttpStatusCode != 0 && _socket.HttpStatusCode != HttpStatusCode.SwitchingProtocols)
        {
            // Never put the key in the message.
            throw new RealtimeConnectException(_socket.HttpStatusCode, $"{url.Host} refused the connection: HTTP {(int)_socket.HttpStatusCode} {_socket.HttpStatusCode}.", ex);
        }
    }

    public Task SendAsync(string message, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, ct);

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await _socket.ReceiveAsync(_buffer, ct);
            }
            catch (WebSocketException)
            {
                CloseReason ??= "connection lost";
                return null;
            }
            if (result.MessageType == WebSocketMessageType.Close)
            {
                CloseReason = $"{(int?)_socket.CloseStatus} {_socket.CloseStatusDescription}".Trim();
                return null;
            }
            message.Write(_buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "client_closed", ct);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            _socket.Abort(); // a stuck close must not keep a billed session open
        }
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
