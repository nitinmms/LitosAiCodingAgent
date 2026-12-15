using Litos.Agent;
using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.Agent.Streaming;
using Litos.Agent.Tools;
using Litos.Api.Channels.Voice;
using Litos.Api.Tests.Fakes;
using Litos.Host;
using Litos.VoiceDrive.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Litos.Api.Tests.Channels.VoiceDrive;

/// <summary>
/// The bridge and driver end to end, with an in-memory queue and a real AgentWorker over a
/// scripted provider (docs/ReadMe_VoiceDrive.md §13 step 2).
/// </summary>
public sealed class SqsBridgeTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
    private const string Device = "dev-1";
    private const string Session = "ses-1";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "litos-voice-tests", Guid.NewGuid().ToString("n"));
    private readonly FakeVoiceQueue _queue = new();
    private readonly FakeChatProvider _provider = new();
    private readonly VoiceConfigStore _config;
    private readonly AgentWorker _worker;
    private readonly VoiceSessionDriver _driver;
    private readonly SqsBridge _bridge;

    private sealed class NoopSystemPromptProvider : ISystemPromptProvider
    {
        public Task<SystemPromptSections?> BuildAsync(ToolRegistry tools, string? workingDirectory, CancellationToken ct) =>
            Task.FromResult<SystemPromptSections?>(null);
    }

    public SqsBridgeTests()
    {
        _config = new VoiceConfigStore(Path.Combine(_dir, "voice.json"));
        _config.Update(cfg => cfg with
        {
            RequestQueueUrl = "https://sqs.us-east-1.amazonaws.com/1/req.fifo",
            ReplyQueueUrl = "https://sqs.us-east-1.amazonaws.com/1/rep.fifo",
            Devices = [new PairedDevice(Device, "Pixel", Now)],
        });

        var loopFactory = new AgentLoopFactory(
            new FakeTranscriptStore(), new ContextAccountant(), new NoopSystemPromptProvider(), new Compactor(new CompactionSettings()));
        var litosConfig = new LitosConfig(
            DefaultProvider: "fake", DefaultModel: "fake-model", LastWorkingDirectory: null,
            ApiKeys: new Dictionary<string, string> { ["fake"] = "unused" });
        _worker = new AgentWorker(new FakeChatProviderFactory(_provider), loopFactory, new ToolRegistryFactory([], []), new FakeTranscriptStore(), litosConfig);

        _driver = new VoiceSessionDriver(_worker, _queue, NullLogger<VoiceSessionDriver>.Instance, () => Now);
        _bridge = new SqsBridge(_queue, _config, _driver, NullLogger<SqsBridge>.Instance, () => Now);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static MessageCompleted Completed(string text) =>
        new(ChatMessage.Assistant([new TextBlock(text)]), new UsageInfo(1, 1));

    private async Task PollAndWaitAsync()
    {
        await _bridge.PollOnceAsync(CancellationToken.None);
        await _driver.WhenTurnCompleteAsync(Session).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string Types(IEnumerable<VoiceReply> replies) => string.Join(",", replies.Select(r => r.Type));

    [Fact]
    public async Task Ping_IsAcked()
    {
        _queue.EnqueueRequest(VoiceRequest.Ping(Device, Session, "p1", Now));

        await _bridge.PollOnceAsync(CancellationToken.None);

        var reply = Assert.Single(_queue.RepliesFor("p1"));
        Assert.Equal(new VoiceReply(1, VoiceReplyTypes.Ack, "p1", 0, null), reply);
        Assert.Equal(Session, _queue.Sent.Single().SessionId);
    }

    [Fact]
    public async Task Turn_AckThenSpokenSentencesThenDone_InSeqOrder()
    {
        _provider.Enqueue(
            new TextDelta("The total for March is 4,200 dollars. "),
            new TextDelta("That's **up** from February."),
            Completed("x"));
        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t1", "what's the March total", Now));

        await PollAndWaitAsync();

        var replies = _queue.RepliesFor("t1");
        Assert.Equal("ack,say,say,done", Types(replies));
        Assert.Equal([0, 1, 2, 3], replies.Select(r => r.Seq));
        Assert.Equal("The total for March is 4,200 dollars.", replies[1].Text);
        Assert.Equal("That's up from February.", replies[2].Text);
    }

    [Fact]
    public async Task Turn_RunsInTheVoiceChannel_UnderTheVoiceOwner()
    {
        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t1", "hello", Now));

        await PollAndWaitAsync();

        var sent = Assert.Single(_provider.ReceivedMessageLists);
        Assert.Contains(sent, m => m.Content.OfType<TextBlock>().Any(b => b.Text == "hello"));
    }

    [Fact]
    public async Task EveryMessage_IsDeleted_EvenOnesThatAreDropped()
    {
        _queue.EnqueueRequest(VoiceRequest.Ping(Device, Session, "fresh", Now));
        _queue.EnqueueRequest(VoiceRequest.Ping(Device, Session, "old", Now.AddMinutes(-5)));
        _queue.EnqueueRequest(VoiceRequest.Ping("stranger", Session, "unknown", Now));
        _queue.EnqueueBody("junk");

        await _bridge.PollOnceAsync(CancellationToken.None);

        Assert.Equal(4, _queue.Deleted.Count);
        Assert.Equal(["fresh"], _queue.Sent.Select(s => s.Reply.TurnId));
    }

    [Fact]
    public async Task StaleTurn_NeverReachesTheModel()
    {
        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t-old", "delete everything", Now.AddMinutes(-90)));

        await _bridge.PollOnceAsync(CancellationToken.None);

        Assert.Empty(_provider.ReceivedMessageLists);
        Assert.Empty(_queue.Sent);
    }

    [Fact]
    public async Task Cancel_StopsTheRunningTurn_AndSendsDone()
    {
        var gate = new TaskCompletionSource();
        _provider.EnqueueAwaiting(gate.Task, new TextDelta("This sentence should never be spoken at all. "), Completed("x"));
        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t1", "long job", Now));
        await _bridge.PollOnceAsync(CancellationToken.None);
        await WaitUntilAsync(() => _worker.IsTurnActiveFor(VoiceSessionDriver.Owner, Session));

        _queue.EnqueueRequest(VoiceRequest.Cancel(Device, Session, "t1", Now));
        await _bridge.PollOnceAsync(CancellationToken.None);
        gate.SetResult();
        await _driver.WhenTurnCompleteAsync(Session).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("ack,done", Types(_queue.RepliesFor("t1")));
    }

    [Fact]
    public async Task SecondTurnWhileRunning_Steers_AndTheAnswerGoesToTheNewTurnId()
    {
        var gate = new TaskCompletionSource();
        _provider.EnqueueAwaiting(gate.Task, new TextDelta("Here's the answer to both of your questions."), Completed("x"));
        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t1", "first", Now));
        await _bridge.PollOnceAsync(CancellationToken.None);
        await WaitUntilAsync(() => _worker.IsTurnActiveFor(VoiceSessionDriver.Owner, Session));

        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t2", "and also this", Now));
        await _bridge.PollOnceAsync(CancellationToken.None);
        gate.SetResult();
        await _driver.WhenTurnCompleteAsync(Session).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("ack", Types(_queue.RepliesFor("t1")));
        var t2 = _queue.RepliesFor("t2");
        Assert.Equal("ack", t2[0].Type);
        Assert.Contains(t2, r => r.Type == VoiceReplyTypes.Say && r.Text == "Here's the answer to both of your questions.");
        Assert.Equal(VoiceReplyTypes.Done, t2[^1].Type);
    }

    [Fact]
    public async Task TurnThatSaysNothing_GetsAnExplanationBeforeDone()
    {
        _provider.Enqueue(Completed(""));
        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t1", "hello", Now));

        await PollAndWaitAsync();

        var replies = _queue.RepliesFor("t1");
        Assert.Equal("ack,error,done", Types(replies));
        Assert.Equal(VoiceReplyComposer.NoAnswerText, replies[1].Text);
    }

    [Fact]
    public async Task ReplySendFailures_DoNotStopTheTurn()
    {
        _queue.SendFailure = new HttpRequestException("no signal");
        _provider.Enqueue(new TextDelta("A sentence long enough to be spoken aloud."), Completed("x"));
        _queue.EnqueueRequest(VoiceRequest.Turn(Device, Session, "t1", "hello", Now));

        await PollAndWaitAsync();

        // The turn still ran to completion: the model was called and the worker let the session go.
        Assert.Single(_provider.ReceivedMessageLists);
        await WaitUntilAsync(() => !_worker.IsTurnActiveFor(VoiceSessionDriver.Owner, Session));
    }

    [Fact]
    public void CreatePairing_AddsTheDevice_AndPutsTheKeyOnlyInTheCode()
    {
        var pairing = _bridge.CreatePairing("Work phone", "AKIAEXAMPLE", "secret-value");

        Assert.Contains(_config.Current.Devices, d => d.DeviceId == pairing.Device.DeviceId && d.Name == "Work phone");
        var payload = VoiceProtocol.TryDeserialize<VoicePairingPayload>(pairing.PayloadJson)!;
        Assert.Equal(pairing.Device.DeviceId, payload.DeviceId);
        Assert.Equal("AKIAEXAMPLE", payload.AccessKeyId);
        Assert.Equal(_config.Current.RequestQueueUrl, payload.RequestQueueUrl);
        Assert.NotEmpty(pairing.QrPng);
        Assert.DoesNotContain("secret-value", File.ReadAllText(Path.Combine(_dir, "voice.json")));
    }

    [Fact]
    public void CreatePairing_WithoutQueues_Throws()
    {
        _config.Update(cfg => cfg with { ReplyQueueUrl = null });

        Assert.Throws<InvalidOperationException>(() => _bridge.CreatePairing("Phone", null, null));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }
}
