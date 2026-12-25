using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace Litos.Tools.Mcp;

public enum McpConnectionStatus
{
    Connecting,
    Connected,
    Unreachable,
    Failed,
}

/// <summary>
/// One configured server's connect/handshake/state lifecycle — a concrete class, not behind an
/// interface, matching this codebase's existing style (ShellTool itself isn't tested against a
/// fake process either). Crash and timeout both collapse to Unreachable (or, for a stdio server once
/// MaxConsecutiveFailures is reached, the terminal Failed state) with the distinguishing detail
/// preserved in Error, rather than a separate status per failure mode.
/// </summary>
public sealed class McpServerConnection(
    McpServerDefinition definition, ILoggerFactory loggerFactory, int consecutiveFailures = 0, TimeSpan? callTimeout = null)
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromMinutes(5);

    /// <summary>The longest wait between attempts: the server's RetryMaxSeconds, else 5 minutes, never under MinBackoff.</summary>
    private TimeSpan MaxBackoff => definition.RetryMaxSeconds is { } seconds
        ? TimeSpan.FromSeconds(Math.Max(seconds, MinBackoff.TotalSeconds))
        : DefaultMaxBackoff;

    /// <summary>
    /// Hard wall-clock cap on a single tool call, independent of the caller's CancellationToken —
    /// same reasoning and same default as ShellTool's own _hardTimeout (see its doc comment). Unlike
    /// ConnectAsync just below, which already wraps its handshake in a timeout, CallToolAsync used to
    /// await the underlying MCP client with no bound at all: a stdio server process that goes
    /// unresponsive mid-call (wedged, deadlocked, blocked on stdin) after a successful handshake left
    /// the caller's await parked forever, since the caller's own ct only fires on a genuine user
    /// cancel — which, for a face with no cancel UI wired up, may never come. That stalled AgentLoop
    /// inside InvokeToolSafelyAsync before it could ever reach the next provider request, matching
    /// "working indicator stuck on, zero requests reach the LLM, no amount of steering helps" (steering
    /// is only polled after a tool call returns). Overridable purely so tests can exercise the
    /// timeout path without a real 5-minute wait — production callers always get the default.
    /// </summary>
    private readonly TimeSpan _callTimeout = callTimeout ?? TimeSpan.FromMinutes(5);

    /// <summary>
    /// Once a stdio server has failed this many consecutive attempts, it stops being retried
    /// automatically (Status becomes Failed instead of Unreachable) rather than being polled
    /// forever — an admin must edit or toggle the server via /mcp to try again. At MinBackoff
    /// doubling to MaxBackoff, 8 attempts spans ~22 minutes of real time before giving up: a local
    /// process that crashes that often is broken, and respawning it forever only burns CPU.
    /// An HTTP server is never given up on: it is someone else's service, down overnight or for a
    /// deploy for longer than 22 minutes, and it must be picked up again by itself when it comes back,
    /// so it keeps being retried every MaxBackoff (a cheap refused connection) for as long as it takes.
    /// </summary>
    private const int MaxConsecutiveFailures = 8;

    private readonly ILogger _logger = loggerFactory.CreateLogger($"Litos.Tools.Mcp.{definition.Name}");
    private McpClient? _client;
    private int _consecutiveFailures = consecutiveFailures;

    /// <summary>
    /// How the last connect built its transport, and the handshake timeout it used, kept so a tool call
    /// that finds the session gone can reconnect the same way (see CallToolAsync). Null for a connection
    /// made from a single ready-made transport (a test seam), which cannot be rebuilt.
    /// </summary>
    private Func<IClientTransport>? _transportFactory;
    private TimeSpan _handshakeTimeout = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);

    public McpServerDefinition Definition => definition;
    public string ServerName => definition.Name;
    public McpConnectionStatus Status { get; private set; } = McpConnectionStatus.Connecting;
    public string? Error { get; private set; }
    public IReadOnlyList<McpClientTool> Tools { get; private set; } = [];

    /// <summary>
    /// Prompts this server declares, named with the same mcp__{server}__{name} convention
    /// McpToolProxy uses for tools (see McpConfig.cs remarks on "__"-rejection) even though a
    /// prompt is never an ITool/ToolRegistry entry — it's a GUI-only command-menu concept whose
    /// fetched result is injected as turn content (see MainWindow.HandleMcpPromptAsync), not
    /// invoked like a tool.
    /// </summary>
    public IReadOnlyList<McpClientPrompt> Prompts { get; private set; } = [];

    /// <summary>
    /// Earliest time McpToolRefreshService should retry this connection while it's Unreachable —
    /// null once Connected (nothing to retry) or once Failed (given up, no more automatic retries).
    /// Backoff doubles per consecutive failure, capped at MaxBackoff, so a consistently-down
    /// server is retried less and less often instead of hammered every poll tick.
    /// </summary>
    public DateTimeOffset? NextRetryAt { get; private set; }

    /// <summary>
    /// Read by McpToolProvider.RefreshAsync so a retry's replacement McpServerConnection can be
    /// constructed with this count carried forward — otherwise every retry would start a fresh
    /// instance at zero and the backoff below would never actually grow past MinBackoff.
    /// </summary>
    public int ConsecutiveFailures => _consecutiveFailures;

    public Task ConnectAsync(TimeSpan timeout, CancellationToken ct) =>
        ConnectAsync(() => definition.Transport == McpTransportKind.Stdio ? BuildStdioTransport() : BuildHttpTransport(), timeout, ct);

    /// <summary>
    /// Connects with a transport from <paramref name="transportFactory"/>, and keeps the factory so a
    /// call that finds the session gone can reconnect. Internal so tests can reconnect over in-process
    /// transports too.
    /// </summary>
    internal Task ConnectAsync(Func<IClientTransport> transportFactory, TimeSpan timeout, CancellationToken ct)
    {
        _transportFactory = transportFactory;
        _handshakeTimeout = timeout;
        return ConnectCoreAsync(transportFactory(), timeout, ct);
    }

    /// <summary>
    /// Internal seam so tests can connect over an in-process transport (e.g. StreamClientTransport
    /// over an in-memory pipe pair driving a real in-process McpServer) instead of a real external
    /// process/URL — exercises the exact same handshake/CallToolAsync code every production path
    /// runs, just without needing a real subprocess to spawn.
    /// </summary>
    internal Task ConnectAsync(IClientTransport transport, TimeSpan timeout, CancellationToken ct)
    {
        _transportFactory = null;
        _handshakeTimeout = timeout;
        return ConnectCoreAsync(transport, timeout, ct);
    }

    private async Task ConnectCoreAsync(IClientTransport transport, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            _client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions(),
                loggerFactory,
                linkedCts.Token);

            var listResult = await _client.ListToolsAsync(cancellationToken: linkedCts.Token);
            Tools = [.. listResult];
            Prompts = await TryListPromptsAsync(_client, linkedCts.Token);
            Status = McpConnectionStatus.Connected;
            Error = null;
            NextRetryAt = null;
            _consecutiveFailures = 0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Error = $"Timed out connecting within {timeout.TotalSeconds:0}s.";
            _logger.LogWarning("MCP server '{Server}' did not respond within {Timeout}s.", definition.Name, timeout.TotalSeconds);
            MarkUnreachable();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            _logger.LogWarning(ex, "MCP server '{Server}' failed to connect.", definition.Name);
            MarkUnreachable();
        }
    }

    /// <summary>
    /// Prompts are additive (most servers expose only tools), so — unlike ListToolsAsync just
    /// above, whose failure legitimately fails the whole connect attempt — a server that errors
    /// on ListPromptsAsync (e.g. one that never declared the prompts capability) contributes zero
    /// prompts rather than being marked Unreachable over a capability it never claimed to have.
    /// </summary>
    private async Task<IReadOnlyList<McpClientPrompt>> TryListPromptsAsync(McpClient client, CancellationToken ct)
    {
        try
        {
            var result = await client.ListPromptsAsync(cancellationToken: ct);
            return [.. result];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "MCP server '{Server}' has no usable prompts capability.", definition.Name);
            return [];
        }
    }

    private void MarkUnreachable()
    {
        _consecutiveFailures++;

        if (_consecutiveFailures >= MaxConsecutiveFailures && definition.Transport == McpTransportKind.Stdio)
        {
            Status = McpConnectionStatus.Failed;
            NextRetryAt = null;
            return;
        }

        Status = McpConnectionStatus.Unreachable;
        var backoff = TimeSpan.FromSeconds(Math.Min(
            MinBackoff.TotalSeconds * Math.Pow(2, _consecutiveFailures - 1), MaxBackoff.TotalSeconds));
        NextRetryAt = DateTimeOffset.UtcNow + backoff;
    }

    /// <summary>
    /// Calls a tool. If the call fails because the session or transport is gone, not because the server
    /// answered with an error, the connection reconnects once and the call is made again.
    /// </summary>
    /// <remarks>
    /// Before this, a server that restarted (an HTTP server redeployed, a stdio process that died) left
    /// the connection Connected for the life of the process: every later call failed, with "Session ID
    /// not found" from an SSE server or a refused connection, and McpToolProvider.RefreshAsync never
    /// retried it, since it only retries Unreachable connections. Reconnecting here keeps the tools of a
    /// turn already in progress working, because their McpToolProxy instances hold this same object. If
    /// the reconnect fails, ConnectCoreAsync marks the connection Unreachable and the background refresh
    /// takes over, as for any other unreachable server.
    /// </remarks>
    public async ValueTask<ModelContextProtocol.Protocol.CallToolResult> CallToolAsync(
        string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException($"MCP server '{definition.Name}' is not connected.");

        try
        {
            return await CallOnceAsync(client, toolName, arguments, ct);
        }
        catch (Exception ex) when (IsTransportFailure(ex) && !ct.IsCancellationRequested && _transportFactory is not null)
        {
            _logger.LogWarning(ex, "MCP server '{Server}' lost its session during '{Tool}'; reconnecting once.",
                definition.Name, toolName);

            if (!await ReconnectAsync(client, ct))
                throw;

            return await CallOnceAsync(_client!, toolName, arguments, ct);
        }
    }

    /// <summary>
    /// True for a failure of the connection itself: an HTTP request that failed or was refused (an SSE
    /// server answers a lost session with 400 "Session ID not found"), a closed transport
    /// (ClientTransportClosedException is an IOException), or a client already disposed. False for
    /// McpException and McpProtocolException: the server is there and answered, so reconnecting would
    /// not help.
    /// </summary>
    internal static bool IsTransportFailure(Exception ex) =>
        ex is HttpRequestException or IOException or ObjectDisposedException;

    /// <summary>
    /// Reconnects unless another call already did since <paramref name="failedClient"/> failed. True when
    /// the connection is usable again.
    /// </summary>
    private async Task<bool> ReconnectAsync(McpClient failedClient, CancellationToken ct)
    {
        await _reconnectLock.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(_client, failedClient))
                return Status == McpConnectionStatus.Connected && _client is not null;

            _client = null;
            try
            {
                await failedClient.DisposeAsync();
            }
            catch (Exception disposeError)
            {
                _logger.LogDebug(disposeError, "Disposing the lost MCP client of '{Server}' failed.", definition.Name);
            }

            IClientTransport transport;
            try
            {
                transport = _transportFactory!();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Building the transport can fail before any connect (a refused connection, a missing
                // command): that is a failed connect too, so the background refresh retries it.
                Error = ex.Message;
                _logger.LogWarning(ex, "MCP server '{Server}' failed to reconnect.", definition.Name);
                MarkUnreachable();
                return false;
            }

            await ConnectCoreAsync(transport, _handshakeTimeout, ct);
            return Status == McpConnectionStatus.Connected && _client is not null;
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    private async ValueTask<ModelContextProtocol.Protocol.CallToolResult> CallOnceAsync(
        McpClient client, string toolName, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(_callTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            return await client.CallToolAsync(toolName, arguments, cancellationToken: linkedCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"MCP tool '{toolName}' on server '{definition.Name}' did not respond within {_callTimeout.TotalMinutes:0}m.");
        }
    }

    public async ValueTask<ModelContextProtocol.Protocol.GetPromptResult> GetPromptAsync(
        McpClientPrompt prompt, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct) =>
        await prompt.GetAsync(arguments, cancellationToken: ct);

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
            await _client.DisposeAsync();
    }

    private StdioClientTransport BuildStdioTransport()
    {
        var options = new StdioClientTransportOptions
        {
            Name = definition.Name,
            Command = definition.Command ?? throw new InvalidOperationException(
                $"Stdio server '{definition.Name}' has no Command configured."),
            Arguments = definition.Args?.ToList() ?? [],
            InheritEnvironmentVariables = definition.InheritEnvironment,
            StandardErrorLines = line => _logger.LogInformation("[{Server} stderr] {Line}", definition.Name, line),
        };

        if (definition.Env is { Count: > 0 })
        {
            options.EnvironmentVariables ??= new Dictionary<string, string?>();
            foreach (var (key, value) in definition.Env)
                options.EnvironmentVariables[key] = value;
        }

        return new StdioClientTransport(options);
    }

    private HttpClientTransport BuildHttpTransport()
    {
        var url = definition.Url ?? throw new InvalidOperationException(
            $"HTTP server '{definition.Name}' has no Url configured.");

        return new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(url),
            Name = definition.Name,
        });
    }
}
