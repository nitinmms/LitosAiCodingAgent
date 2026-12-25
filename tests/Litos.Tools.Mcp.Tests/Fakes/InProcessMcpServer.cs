using System.IO.Pipelines;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Litos.Tools.Mcp.Tests.Fakes;

/// <summary>
/// A real, in-process MCP server wired to a real McpClient over an in-memory duplex pipe pair
/// (StreamServerTransport/StreamClientTransport, both from the SDK) — no subprocess, no external
/// interpreter, but the exact same client/server protocol code every production stdio connection
/// runs. Used to exercise McpServerConnection.CallToolAsync's hard timeout against a tool that
/// genuinely never returns, the same "real hang, not a mock" approach ShellToolTests takes with a
/// real `ping` process for its own hard-timeout tests.
/// </summary>
public sealed class InProcessMcpServer : IAsyncDisposable
{
    private readonly McpServer _server;
    private readonly Task _serverRun;
    private readonly CancellationTokenSource _serverCts;
    private readonly Pipe _clientToServer;
    private readonly Pipe _serverToClient;
    private readonly GoneAwareStream _clientOutput;

    private InProcessMcpServer(
        McpServer server, Task serverRun, CancellationTokenSource serverCts, IClientTransport clientTransport,
        Pipe clientToServer, Pipe serverToClient, GoneAwareStream clientOutput)
    {
        _clientOutput = clientOutput;
        _server = server;
        _serverRun = serverRun;
        _serverCts = serverCts;
        ClientTransport = clientTransport;
        _clientToServer = clientToServer;
        _serverToClient = serverToClient;
    }

    public IClientTransport ClientTransport { get; }

    /// <summary>
    /// toolHandler backs a single tool named toolName — the tests only ever need one at a time
    /// (a fast-completing tool, or one that hangs forever until cancelled).
    /// </summary>
    public static InProcessMcpServer Start(
        string toolName, Func<CancellationToken, ValueTask<CallToolResult>> toolHandler)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        var tool = McpServerTool.Create(
            async (CancellationToken ct) => await toolHandler(ct),
            new McpServerToolCreateOptions { Name = toolName });

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "litos-test-fake-server", Version = "1.0.0" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            ToolCollection = [tool],
        };

        var serverTransport = new StreamServerTransport(
            clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), serverName: "fake");
        var server = McpServer.Create(serverTransport, options, loggerFactory: null, serviceProvider: null);

        var serverCts = new CancellationTokenSource();
        var serverRun = server.RunAsync(serverCts.Token);

        // StreamClientTransport's ctor order is (serverInput, serverOutput) — the stream the
        // client WRITES to (server's stdin) first, then the stream the client READS from
        // (server's stdout) second. clientToServer is what the server reads from (its "input"),
        // serverToClient is what the server writes to (its "output").
        var clientOutput = new GoneAwareStream(clientToServer.Writer.AsStream());
        var clientTransport = new StreamClientTransport(clientOutput, serverToClient.Reader.AsStream());

        return new InProcessMcpServer(server, serverRun, serverCts, clientTransport, clientToServer, serverToClient, clientOutput);
    }

    public async ValueTask DisposeAsync()
    {
        _clientOutput.Gone = true;
        _serverCts.Cancel();
        try { await _serverRun; } catch { /* expected once cancelled */ }
        _serverCts.Dispose();
        await _server.DisposeAsync();

        // Close both pipes, as a process that exits closes its stdin and stdout: the client then reads
        // end-of-stream and its pending call fails at once, instead of waiting for a server that is gone.
        await _serverToClient.Writer.CompleteAsync();
        await _clientToServer.Reader.CompleteAsync();
    }

    /// <summary>
    /// The client's side of the server's stdin. Once the server is gone a write fails with IOException, as
    /// writing to the stdin of a process that has exited does (a broken pipe). A plain Pipe accepts the write
    /// and drops it, so a call made after the client had already read end-of-stream waited for an answer
    /// that could never come.
    /// </summary>
    private sealed class GoneAwareStream(Stream inner) : Stream
    {
        public volatile bool Gone;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { ThrowIfGone(); inner.Flush(); }
        public override Task FlushAsync(CancellationToken cancellationToken) { ThrowIfGone(); return inner.FlushAsync(cancellationToken); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { ThrowIfGone(); inner.Write(buffer, offset, count); }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfGone();
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        private void ThrowIfGone()
        {
            if (Gone)
                throw new IOException("The server has exited (broken pipe).");
        }
    }
}
