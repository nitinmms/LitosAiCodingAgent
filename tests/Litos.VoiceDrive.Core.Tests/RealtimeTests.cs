using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>
/// The speech-to-speech car check (docs/ReadMe_VoiceDrive_S2S.md, M0): protocol, handshake, and the drive's wake →
/// connect → talk → idle close cycle. Server events are shaped as the live OpenRouter/Fish probe of 2026-12-18 sent them.
/// </summary>
public sealed class RealtimeTests
{
    // ---------- protocol ----------

    [Fact]
    public void SessionUpdate_NeverAsksForInputTranscription_AndSetsPcmBothWays()
    {
        // OpenRouter refuses audio.input.transcription with unsupported_option and then applies none of the update.
        var json = JsonDocument.Parse(RealtimeProtocol.SessionUpdate(new RealtimeOptions { Eagerness = "low" })).RootElement;
        var session = json.GetProperty("session");
        var input = session.GetProperty("audio").GetProperty("input");
        Assert.Equal("session.update", json.GetProperty("type").GetString());
        Assert.False(input.TryGetProperty("transcription", out _));
        Assert.Equal(24000, input.GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal("low", input.GetProperty("turn_detection").GetProperty("eagerness").GetString());
        Assert.Equal("audio/pcm", session.GetProperty("audio").GetProperty("output").GetProperty("format").GetProperty("type").GetString());
    }

    [Fact]
    public void Parse_ReadsTheProbesEvents()
    {
        Assert.Equal(new RealtimeEvent.SpeechStarted(526, "item_9c"),
            RealtimeProtocol.Parse("""{"type":"input_audio_buffer.speech_started","event_id":"e1","audio_start_ms":526,"item_id":"item_9c"}"""));
        Assert.Equal(new RealtimeEvent.ResponseCreated("resp_1"),
            RealtimeProtocol.Parse("""{"type":"response.created","response":{"id":"resp_1","status":"in_progress"}}"""));
        Assert.Equal(new RealtimeEvent.ResponseDone("resp_5", "cancelled", "turn_detected"),
            RealtimeProtocol.Parse("""{"type":"response.done","response":{"id":"resp_5","status":"cancelled","status_details":{"type":"cancelled","reason":"turn_detected"}}}"""));
        Assert.Equal(new RealtimeEvent.FunctionCall("call_28", "get_time", "{}"),
            RealtimeProtocol.Parse("""{"type":"response.function_call_arguments.done","call_id":"call_28","name":"get_time","arguments":"{}"}"""));
        var audio = Assert.IsType<RealtimeEvent.AudioDelta>(
            RealtimeProtocol.Parse("""{"type":"response.output_audio.delta","response_id":"resp_1","delta":"AQID"}"""));
        Assert.Equal([1, 2, 3], audio.Pcm);
        var error = Assert.IsType<RealtimeEvent.Error>(RealtimeProtocol.Parse(
            """{"type":"error","error":{"type":"invalid_request_error","code":"unsupported_option","message":"no","param":"session.audio.input.transcription"}}"""));
        Assert.Equal("unsupported_option", error.Code);
        Assert.IsType<RealtimeEvent.Other>(RealtimeProtocol.Parse("""{"type":"conversation.item.added"}"""));
    }

    [Fact]
    public void FunctionOutput_IsAStringOutput_ForTheSameCallId()
    {
        var item = JsonDocument.Parse(RealtimeProtocol.FunctionOutput("call_x", "{\"a\":1}")).RootElement.GetProperty("item");
        Assert.Equal("function_call_output", item.GetProperty("type").GetString());
        Assert.Equal("call_x", item.GetProperty("call_id").GetString());
        Assert.Equal(JsonValueKind.String, item.GetProperty("output").ValueKind);
    }

    // ---------- client ----------

    [Fact]
    public async Task Connect_DoesTheHandshake_ThenSendsAudio()
    {
        var server = new FakeServer();
        await using var client = new FishRealtimeClient(server, new RealtimeOptions(), _ => { });
        await client.ConnectAsync("sk-test", CancellationToken.None);

        Assert.Equal("sk-test", server.Bearer);
        Assert.Equal("session.update", server.SentTypes[0]);
        client.SendAudio(new byte[960]);
        await Wait.Until(() => server.SentTypes.Contains("input_audio_buffer.append"), "audio is sent");
    }

    [Fact]
    public async Task Connect_FailsWhenSetupIsRefused()
    {
        var server = new FakeServer { RefuseUpdate = true };
        await using var client = new FishRealtimeClient(server, new RealtimeOptions(), _ => { });
        var ex = await Assert.ThrowsAsync<RealtimeSetupException>(() => client.ConnectAsync("k", CancellationToken.None));
        Assert.Contains("unsupported_option", ex.Message);
    }

    // ---------- drive ----------

    [Fact]
    public async Task Wake_Connects_SendsSpeechSaidWhileConnectingFirst_AndPlaysTheReply()
    {
        var server = new FakeServer { HoldHandshake = true };
        await using var drive = new TestDrive(server).Start();

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Audio.Started, "the microphone starts while still connecting");
        drive.Audio.Speak(3); // said before the session is ready
        await Task.Delay(50);
        Assert.Empty(server.Appends);
        server.ReleaseHandshake();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "the session is ready");
        await Wait.Until(() => server.Appends.Count >= 3, "the buffered speech is sent");

        server.Push("""{"type":"input_audio_buffer.speech_stopped","audio_end_ms":900}""");
        server.Push("""{"type":"response.created","response":{"id":"r1"}}""");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        server.Push("""{"type":"response.output_audio_transcript.done","response_id":"r1","transcript":"Two plus two is four."}""");
        server.Push("""{"type":"response.done","response":{"id":"r1","status":"completed"}}""");
        await Wait.Until(() => drive.Audio.PlayedChunks == 1, "the reply plays");
        Assert.Contains("Two plus two is four.", drive.Said);
        Assert.NotNull(drive.Drive.Stats.LastReplyLatency);
        Assert.Equal(["car on", "tone Thinking"], drive.Io.Script.Skip(1).Take(2));
    }

    [Fact]
    public async Task SpeakingOverTheReply_FlushesPlayback_AndDropsTheRestOfThatReply()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        server.Push("""{"type":"response.created","response":{"id":"r1"}}""");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        await Wait.Until(() => drive.Audio.PlayedChunks == 1, "the reply starts");
        server.Push("""{"type":"input_audio_buffer.speech_started","audio_start_ms":2000}""");
        await Wait.Until(() => drive.Audio.Flushes == 1, "playback is flushed");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        server.Push("""{"type":"response.done","response":{"id":"r1","status":"cancelled","status_details":{"reason":"turn_detected"}}}""");
        server.Push("""{"type":"response.created","response":{"id":"r2"}}""");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r2","delta":"AAAA"}""");
        await Wait.Until(() => drive.Audio.PlayedChunks == 2, "the new reply plays");
        Assert.Equal(1, drive.Drive.Stats.BargeIns);
    }

    [Fact]
    public async Task Quiet_ClosesTheSession_AndGoesBackToTheWakeWord_WithoutReconnecting()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server, idle: TimeSpan.FromMilliseconds(500)).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        await Wait.Until(() => server.Closed, "the idle session is closed", 3000);
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "back to the wake word");

        Assert.Equal(1, server.Connects);
        Assert.False(drive.Io.CarOn);
        Assert.Equal(1, drive.Drive.Stats.Sessions);
        Assert.True(drive.Drive.Stats.FishUsd > 0);
        await Task.Delay(300);
        Assert.Equal(1, server.Connects); // no reconnect without a wake
    }

    [Fact]
    public async Task Quiet_DoesNotCountWhileTheReplyIsStillPlaying()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server, idle: TimeSpan.FromMilliseconds(400)).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        drive.Audio.Playing = true; // a long reply still coming out of the speaker
        await Task.Delay(900);
        Assert.False(server.Closed);
        drive.Audio.Playing = false;
        await Wait.Until(() => server.Closed, "closed once it has finished playing", 3000);
    }

    [Fact]
    public async Task ARefusedKey_IsReported_AndTheDriveKeepsWaitingForTheWakeWord()
    {
        var server = new FakeServer { RefuseWith = HttpStatusCode.Unauthorized };
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.LastProblem is not null, "the problem is reported");
        await Wait.Until(() => drive.Io.WakeWaits == 2, "back to the wake word");
        Assert.Contains("401", drive.Drive.LastProblem);
        Assert.Contains("tone Unavailable", drive.Io.Script);
        Assert.False(drive.Io.CarOn);
    }

    [Fact]
    public async Task NoKey_DoesNotConnect()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server, key: null).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.LastProblem is not null, "the problem is reported");
        Assert.Equal(0, server.Connects);
    }

    [Fact]
    public async Task Button_WakesItWithoutTheWakeWord()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "waiting");
        drive.Drive.Press();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.DoesNotContain("wake", drive.Io.Script);
    }

    [Fact]
    public async Task APhoneCall_ClosesTheSession_AndNothingListensUntilItEnds()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        drive.Drive.CallStarted();
        await Wait.Until(() => server.Closed, "the session closes for the call");
        await Task.Delay(200);
        Assert.Equal(1, drive.Io.WakeWaits); // not listening for the wake word during the call
        Assert.False(drive.Io.CarOn);

        drive.Drive.CallEnded();
        await Wait.Until(() => drive.Io.WakeWaits == 2, "listening again after the call");
    }

    // ---------- fakes ----------

    sealed class TestDrive : IAsyncDisposable
    {
        readonly CancellationTokenSource _stop = new();
        Task _run = Task.CompletedTask;

        public TestDrive(FakeServer server, TimeSpan? idle = null, string? key = "sk-test")
        {
            var options = new RealtimeOptions { IdleTimeout = idle ?? TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(5) };
            Drive = new RealtimeDrive(Io, () => Audio, () => server, _ => Task.FromResult(key), () => options, _ => { });
            Drive.Said += Said.Add;
        }

        public FakeVoiceIo Io { get; } = new();
        public FakeAudio Audio { get; } = new();
        public RealtimeDrive Drive { get; }
        public ConcurrentBag<string> Said { get; } = new();

        public TestDrive Start()
        {
            _run = Task.Run(() => Drive.RunAsync(_stop.Token));
            return this;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    sealed class FakeAudio : IRealtimeAudio
    {
        Action<ReadOnlyMemory<byte>>? _onFrame;
        public bool Started => _onFrame is not null;
        public volatile bool Playing;
        public int PlayedChunks, Flushes;

        public void Start(Action<ReadOnlyMemory<byte>> onFrame) => _onFrame = onFrame;
        public void Speak(int frames)
        {
            for (var i = 0; i < frames; i++) _onFrame!(new byte[960]);
        }
        public void Play(ReadOnlyMemory<byte> pcm) => Interlocked.Increment(ref PlayedChunks);
        public void Flush() => Interlocked.Increment(ref Flushes);
        public bool IsPlaying => Playing;
        public void Dispose() => _onFrame = null;
    }

    /// <summary>A scripted OpenRouter realtime endpoint. A drive may connect to it more than once; each connect starts afresh.</summary>
    sealed class FakeServer : IRealtimeTransport
    {
        Channel<string?> _toClient = Channel.CreateUnbounded<string?>();
        readonly ConcurrentQueue<string> _sent = new();
        readonly TaskCompletionSource _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RefuseUpdate, HoldHandshake;
        public HttpStatusCode? RefuseWith;
        public string? Bearer;
        public int Connects;
        public volatile bool Closed;

        public List<string> SentTypes => _sent.Select(m => JsonDocument.Parse(m).RootElement.GetProperty("type").GetString()!).ToList();
        public List<string> Appends => SentTypes.Where(t => t == "input_audio_buffer.append").ToList();
        public string? CloseReason => "1000 client_closed";

        public void Push(string json) => _toClient.Writer.TryWrite(json);
        public void ReleaseHandshake() => _handshake.TrySetResult();

        public async Task ConnectAsync(Uri url, string bearer, CancellationToken ct)
        {
            if (RefuseWith is { } status) throw new RealtimeConnectException(status, $"OpenRouter refused the connection: HTTP {(int)status} {status}.");
            Interlocked.Increment(ref Connects);
            Bearer = bearer;
            Closed = false;
            _toClient = Channel.CreateUnbounded<string?>();
            if (HoldHandshake) await _handshake.Task.WaitAsync(ct);
            Push("""{"type":"session.created","session":{}}""");
        }

        public Task SendAsync(string message, CancellationToken ct)
        {
            _sent.Enqueue(message);
            if (message.Contains("\"session.update\""))
                Push(RefuseUpdate
                    ? """{"type":"error","error":{"code":"unsupported_option","message":"not supported"}}"""
                    : """{"type":"session.updated","session":{}}""");
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveAsync(CancellationToken ct) => await _toClient.Reader.ReadAsync(ct);

        public Task CloseAsync(CancellationToken ct)
        {
            Closed = true;
            _toClient.Writer.TryWrite(null);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
