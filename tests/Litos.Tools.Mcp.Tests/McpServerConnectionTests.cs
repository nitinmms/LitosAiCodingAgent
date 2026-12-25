using Litos.Tools.Mcp.Tests.Fakes;
using Litos.Tools.Shell;
using ModelContextProtocol.Protocol;

namespace Litos.Tools.Mcp.Tests;

public class McpServerConnectionTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(5);

    // Same rationale as McpToolProviderTests.BogusServer — a command guaranteed not to exist,
    // so ConnectAsync fails fast and deterministically without a real MCP server binary.
    private static McpServerDefinition BogusServer(string name = "bad") => new(
        Name: name,
        Transport: McpTransportKind.Stdio,
        Command: "litos-test-nonexistent-command-xyz",
        Args: [],
        Env: null,
        Url: null,
        Enabled: true,
        DefaultPermission: ToolPermission.Ask,
        ToolOverrides: null);

    private static McpServerConnection Create(int consecutiveFailures = 0) =>
        new(BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, consecutiveFailures);

    [Fact]
    public async Task ConnectAsync_FirstFailure_BacksOffByMinBackoff()
    {
        var connection = Create();
        var before = DateTimeOffset.UtcNow;

        await connection.ConnectAsync(ShortTimeout, CancellationToken.None);

        Assert.Equal(McpConnectionStatus.Unreachable, connection.Status);
        Assert.Equal(1, connection.ConsecutiveFailures);
        Assert.NotNull(connection.NextRetryAt);
        // MinBackoff is 15s (McpServerConnection) — assert within a tolerant window rather than
        // hardcoding the exact constant, so this test isn't coupled to internals it can't see.
        Assert.InRange(connection.NextRetryAt!.Value - before, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task ConnectAsync_ConsecutiveFailuresCarriedForward_BackoffGrows()
    {
        // This is the scenario McpToolProvider.RefreshAsync's retry path produces in production:
        // a replacement McpServerConnection constructed with the prior instance's
        // ConsecutiveFailures, rather than starting over at zero on every retry.
        var afterOneFailure = Create();
        await afterOneFailure.ConnectAsync(ShortTimeout, CancellationToken.None);

        var retry = Create(afterOneFailure.ConsecutiveFailures);
        var before = DateTimeOffset.UtcNow;
        await retry.ConnectAsync(ShortTimeout, CancellationToken.None);

        Assert.Equal(2, retry.ConsecutiveFailures);
        Assert.Equal(McpConnectionStatus.Unreachable, retry.Status);
        // Second consecutive failure should back off ~30s (double MinBackoff), not repeat ~15s.
        Assert.InRange(retry.NextRetryAt!.Value - before, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(35));
    }

    [Fact]
    public async Task ConnectAsync_ManyConsecutiveFailures_BackoffCapsAtMaxBackoff()
    {
        var connection = Create(consecutiveFailures: 5); // well past enough doublings to hit the 5-minute cap
        var before = DateTimeOffset.UtcNow;

        await connection.ConnectAsync(ShortTimeout, CancellationToken.None);

        Assert.Equal(McpConnectionStatus.Unreachable, connection.Status);
        Assert.InRange(connection.NextRetryAt!.Value - before, TimeSpan.FromSeconds(295), TimeSpan.FromSeconds(305));
    }

    [Fact]
    public async Task ConnectAsync_ReachesMaxConsecutiveFailures_StatusBecomesFailed_StopsSchedulingRetry()
    {
        // MaxConsecutiveFailures is 8 — starting at 7 means this one failure is the 8th.
        var connection = Create(consecutiveFailures: 7);

        await connection.ConnectAsync(ShortTimeout, CancellationToken.None);

        Assert.Equal(McpConnectionStatus.Failed, connection.Status);
        Assert.Equal(8, connection.ConsecutiveFailures);
        Assert.Null(connection.NextRetryAt);
        Assert.NotNull(connection.Error);
    }

    [Fact]
    public async Task ConnectAsync_HttpServerDownPastMaxConsecutiveFailures_KeepsRetryingAtMaxBackoff()
    {
        // An HTTP server (another team's service) can be down overnight; it must be picked up again by
        // itself when it returns, so it never reaches the terminal Failed state that stdio servers do.
        var server = new McpServerDefinition(
            Name: "remote",
            Transport: McpTransportKind.Http,
            Command: null,
            Args: null,
            Env: null,
            Url: "http://127.0.0.1:1/mcp", // nothing listens on port 1: the connect is refused at once
            Enabled: true,
            DefaultPermission: ToolPermission.Ask,
            ToolOverrides: null);
        var connection = new McpServerConnection(server, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, consecutiveFailures: 20);
        var before = DateTimeOffset.UtcNow;

        await connection.ConnectAsync(ShortTimeout, CancellationToken.None);

        Assert.Equal(McpConnectionStatus.Unreachable, connection.Status);
        Assert.Equal(21, connection.ConsecutiveFailures);
        Assert.InRange(connection.NextRetryAt!.Value - before, TimeSpan.FromSeconds(295), TimeSpan.FromSeconds(305));
    }

    [Theory]
    [InlineData(120, 120)] // a server users wait on (Ebyte's Ask AI) is tried every 2 minutes
    [InlineData(5, 15)]    // never more often than the first wait
    public async Task ConnectAsync_ServerWithRetryMaxSeconds_WaitsNoLongerThanThatBetweenAttempts(int configured, int expected)
    {
        var server = new McpServerDefinition(
            Name: "remote",
            Transport: McpTransportKind.Http,
            Command: null,
            Args: null,
            Env: null,
            Url: "http://127.0.0.1:1/mcp",
            Enabled: true,
            DefaultPermission: ToolPermission.Ask,
            ToolOverrides: null) { RetryMaxSeconds = configured };
        var connection = new McpServerConnection(server, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, consecutiveFailures: 20);
        var before = DateTimeOffset.UtcNow;

        await connection.ConnectAsync(ShortTimeout, CancellationToken.None);

        Assert.Equal(McpConnectionStatus.Unreachable, connection.Status);
        Assert.InRange(connection.NextRetryAt!.Value - before, TimeSpan.FromSeconds(expected - 5), TimeSpan.FromSeconds(expected + 5));
    }

    [Fact]
    public void RetryMaxSeconds_IsReadFromMcpJsonAndLeftOutWhenUnset()
    {
        var path = Path.Combine(Path.GetTempPath(), $"litos-mcp-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                { "Servers": [
                  { "Name": "ebyte", "Transport": "Http", "Url": "http://ebyte/mcp/sse", "Enabled": true, "DefaultPermission": "Full", "RetryMaxSeconds": 120 },
                  { "Name": "other", "Transport": "Http", "Url": "http://other/mcp", "Enabled": true, "DefaultPermission": "Full" } ] }
                """);

            var config = McpConfig.Load(path);
            Assert.Equal(120, config.Servers[0].RetryMaxSeconds);
            Assert.Null(config.Servers[1].RetryMaxSeconds);

            config.Save(path);
            var saved = File.ReadAllText(path);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(saved, "RetryMaxSeconds"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ConnectAsync_FailureCountPassedToConstructor_IsWhatIncrements()
    {
        // Proves MarkUnreachable increments from the constructor-supplied count rather than
        // always starting from zero — the core of the backoff-growth fix.
        var connection = Create(consecutiveFailures: 6);

        await connection.ConnectAsync(ShortTimeout, CancellationToken.None);

        Assert.Equal(7, connection.ConsecutiveFailures);
        Assert.Equal(McpConnectionStatus.Unreachable, connection.Status);
    }

    // --- CallToolAsync hard timeout ---
    //
    // Connects a real McpServerConnection to a real, in-process McpServer (InProcessMcpServer,
    // over an in-memory duplex pipe pair — same StreamClientTransport/StreamServerTransport
    // protocol code a real stdio server uses) so these exercise the actual handshake and
    // CallToolAsync path, not a mock. Mirrors ShellToolTests' own "real hang, short overridable
    // timeout" approach for its hardTimeout tests.

    [Fact]
    public async Task CallToolAsync_ToolNeverReturns_TimesOutAndThrows()
    {
        await using var server = InProcessMcpServer.Start("hang", async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new CallToolResult(); // unreachable
        });

        var connection = new McpServerConnection(
            BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            callTimeout: TimeSpan.FromMilliseconds(500));
        await connection.ConnectAsync(server.ClientTransport, ShortTimeout, CancellationToken.None);
        Assert.True(connection.Status == McpConnectionStatus.Connected, connection.Error);

        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => connection.CallToolAsync("hang", new Dictionary<string, object?>(), CancellationToken.None).AsTask());
        Assert.Contains("hang", ex.Message);
    }

    [Fact]
    public async Task CallToolAsync_ToolNeverReturns_DoesNotWaitLongerThanCallTimeout()
    {
        await using var server = InProcessMcpServer.Start("hang", async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new CallToolResult(); // unreachable
        });

        var connection = new McpServerConnection(
            BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            callTimeout: TimeSpan.FromMilliseconds(500));
        await connection.ConnectAsync(server.ClientTransport, ShortTimeout, CancellationToken.None);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(
            () => connection.CallToolAsync("hang", new Dictionary<string, object?>(), CancellationToken.None).AsTask());
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected early return, took {sw.Elapsed}");
    }

    [Fact]
    public async Task CallToolAsync_FastTool_CompletesNormally_CallTimeoutDoesNotInterfere()
    {
        await using var server = InProcessMcpServer.Start("echo", ct =>
            ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "hello" }] }));

        var connection = new McpServerConnection(
            BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            callTimeout: TimeSpan.FromSeconds(30));
        await connection.ConnectAsync(server.ClientTransport, ShortTimeout, CancellationToken.None);

        var result = await connection.CallToolAsync("echo", new Dictionary<string, object?>(), CancellationToken.None);

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("hello", text.Text);
    }

    [Fact]
    public async Task CallToolAsync_UserCancelsBeforeCallTimeout_PropagatesCancellation()
    {
        await using var server = InProcessMcpServer.Start("hang", async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new CallToolResult(); // unreachable
        });

        var connection = new McpServerConnection(
            BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            callTimeout: TimeSpan.FromMinutes(5));
        await connection.ConnectAsync(server.ClientTransport, ShortTimeout, CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var callTask = connection.CallToolAsync("hang", new Dictionary<string, object?>(), cts.Token).AsTask();
        cts.Cancel();

        // A genuine user cancel (ct itself, not the call's own timeout) should propagate as
        // cancellation, not be reinterpreted as a TimeoutException — matches ShellTool's own
        // "!ct.IsCancellationRequested" distinction between the two.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callTask);
    }

    // --- Reconnecting when the session is lost ---
    //
    // A server that restarts (an HTTP server redeployed, a stdio process that died) used to leave the
    // connection Connected for the life of the process, every later call failing ("Session ID not found"
    // from an SSE server). These restart a real in-process server under a connected McpServerConnection.

    private static ValueTask<CallToolResult> Echo(string text) =>
        ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = text }] });

    [Fact]
    public async Task CallToolAsync_ServerRestarted_ReconnectsOnceAndTheCallSucceeds()
    {
        var first = InProcessMcpServer.Start("echo", _ => Echo("first"));
        await using var second = InProcessMcpServer.Start("echo", _ => Echo("second"));
        var current = first;
        var transportsBuilt = 0;

        var connection = new McpServerConnection(BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        await connection.ConnectAsync(() => { transportsBuilt++; return current.ClientTransport; }, ShortTimeout, CancellationToken.None);
        Assert.Equal("first", Text(await connection.CallToolAsync("echo", new Dictionary<string, object?>(), CancellationToken.None)));

        await first.DisposeAsync(); // the server goes away under a Connected connection...
        current = second;           // ...and comes back as a new process with no memory of the session

        var result = await connection.CallToolAsync("echo", new Dictionary<string, object?>(), CancellationToken.None);

        Assert.Equal("second", Text(result));
        Assert.Equal(2, transportsBuilt);
        Assert.Equal(McpConnectionStatus.Connected, connection.Status);
    }

    [Fact]
    public async Task CallToolAsync_ServerStillGone_RethrowsAndMarksUnreachableForTheBackgroundRefresh()
    {
        var only = InProcessMcpServer.Start("echo", _ => Echo("only"));
        var connection = new McpServerConnection(BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, callTimeout: TimeSpan.FromSeconds(10));
        var connected = false;
        await connection.ConnectAsync(() => connected
            ? throw new HttpRequestException("No connection could be made.")
            : only.ClientTransport, ShortTimeout, CancellationToken.None);
        connected = true;
        Assert.Equal("only", Text(await connection.CallToolAsync("echo", new Dictionary<string, object?>(), CancellationToken.None)));
        await only.DisposeAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(
            async () => await connection.CallToolAsync("echo", new Dictionary<string, object?>(), CancellationToken.None));

        Assert.True(McpServerConnection.IsTransportFailure(error), error.GetType().FullName);
        Assert.Equal(McpConnectionStatus.Unreachable, connection.Status);
        Assert.NotNull(connection.NextRetryAt);
    }

    [Fact]
    public async Task CallToolAsync_ServerAnswersWithAProtocolError_DoesNotReconnect()
    {
        await using var server = InProcessMcpServer.Start("echo", _ => Echo("hello"));
        var transportsBuilt = 0;
        var connection = new McpServerConnection(BogusServer(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        await connection.ConnectAsync(() => { transportsBuilt++; return server.ClientTransport; }, ShortTimeout, CancellationToken.None);

        await Assert.ThrowsAnyAsync<ModelContextProtocol.McpException>(
            () => connection.CallToolAsync("no-such-tool", new Dictionary<string, object?>(), CancellationToken.None).AsTask());

        Assert.Equal(1, transportsBuilt);
        Assert.Equal(McpConnectionStatus.Connected, connection.Status);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException), true)]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(ObjectDisposedException), true)]
    [InlineData(typeof(ModelContextProtocol.McpException), false)]
    [InlineData(typeof(TimeoutException), false)]
    [InlineData(typeof(InvalidOperationException), false)]
    public void IsTransportFailure_OnlyForTheConnectionItself(Type type, bool expected)
    {
        var ex = type == typeof(ObjectDisposedException)
            ? new ObjectDisposedException("client")
            : (Exception)Activator.CreateInstance(type, "x")!;

        Assert.Equal(expected, McpServerConnection.IsTransportFailure(ex));
    }

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
}
