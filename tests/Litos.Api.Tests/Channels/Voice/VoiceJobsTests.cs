using System.Runtime.CompilerServices;
using System.Text.Json;
using Litos.Agent;
using Litos.Agent.Messages;
using Litos.Agent.Providers;
using Litos.Agent.Session;
using Litos.Agent.Streaming;
using Litos.Agent.Tools;
using Litos.Api.Channels;
using Litos.Api.Channels.Voice;
using Litos.Api.Tests.Fakes;
using Litos.Host;
using Litos.VoiceDrive.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Litos.Api.Tests.Channels.VoiceDrive;

/// <summary>
/// Background jobs for a voice drive (docs/ReadMe_VoiceDriveConversation.md §4.3), over a real AgentWorker.
/// The voice session and the jobs get separate scripted providers, so their turns can't take each other's replies.
/// </summary>
public sealed class VoiceJobsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero);
    private const string Device = "dev-1";
    private const string Session = "ses-1";
    private const string JobMarker = "JOB:";

    private readonly FakeVoiceQueue _queue = new();
    private readonly FakeChatProvider _voiceModel = new();
    private readonly RoutingProvider _model;
    private readonly AgentWorker _worker;
    private readonly VoiceJobs _jobs;
    private readonly VoiceSessionDriver _driver;

    public VoiceJobsTests()
    {
        _jobs = new VoiceJobs(() => _worker!, _queue, NullLogger<VoiceJobs>.Instance, () => Now);
        ITool[] tools = [new StartBackgroundJobTool(_jobs), new ListBackgroundJobsTool(_jobs, () => Now.AddMinutes(3)), new StopBackgroundJobTool(_jobs)];
        var loopFactory = new AgentLoopFactory(
            new FakeTranscriptStore(), new ContextAccountant(), new NoopSystemPromptProvider(), new Compactor(new CompactionSettings()));
        var litosConfig = new LitosConfig(
            DefaultProvider: "fake", DefaultModel: "fake-model", LastWorkingDirectory: null,
            ApiKeys: new Dictionary<string, string> { ["fake"] = "unused" });
        _model = new RoutingProvider(_voiceModel);
        _worker = new AgentWorker(new RoutingFactory(_model), loopFactory,
            new ToolRegistryFactory(tools, []), new FakeTranscriptStore(), litosConfig);
        _driver = new VoiceSessionDriver(_worker, _queue, NullLogger<VoiceSessionDriver>.Instance, () => Now);
    }

    private sealed class NoopSystemPromptProvider : ISystemPromptProvider
    {
        public Task<SystemPromptSections?> BuildAsync(ToolRegistry tools, string? workingDirectory, CancellationToken ct) =>
            Task.FromResult<SystemPromptSections?>(null);
    }

    /// <summary>
    /// A turn whose first message carries <see cref="JobMarker"/> is a job: it waits for <see cref="JobGate"/>, then
    /// answers with <see cref="JobReply"/> (by default a driver line naming what it was asked to make). Stateless, so
    /// jobs running at once can't race. Every other turn goes to the scripted voice model.
    /// </summary>
    private sealed class RoutingProvider(FakeChatProvider voice) : IChatProvider
    {
        public TaskCompletionSource JobGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? JobReply { get; set; }

        public string ProviderName => "fake";

        public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => voice.ListModelsAsync(ct);

        public async IAsyncEnumerable<AgentEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            var first = request.Messages.SelectMany(m => m.Content.OfType<TextBlock>()).FirstOrDefault()?.Text ?? "";
            if (!first.Contains(JobMarker))
            {
                await foreach (var evt in voice.StreamAsync(request, ct))
                    yield return evt;
                yield break;
            }

            await JobGate.Task;
            ct.ThrowIfCancellationRequested();
            yield return Completed(JobReply ?? $"Done.\nFor the driver: {first[(first.IndexOf(JobMarker) + JobMarker.Length)..].Trim()} is done.");
        }
    }

    private sealed class RoutingFactory(IChatProvider provider) : IChatProviderFactory
    {
        public IChatProvider Resolve(string providerName) => provider;
    }

    private static MessageCompleted Completed(string text) =>
        new(ChatMessage.Assistant([new TextBlock(text)]), new UsageInfo(1, 1));

    private static AgentEvent[] CallsTool(string name, object args)
    {
        var json = JsonSerializer.SerializeToElement(args);
        return
        [
            new ToolCallStarted("call-1", name),
            new ToolCallCompleted("call-1", name, json),
            new MessageCompleted(ChatMessage.Assistant([new ToolUseBlock("call-1", name, json)]), new UsageInfo(1, 1)),
        ];
    }

    private IReadOnlyList<VoiceReply> Notices() =>
        _queue.Sent.Select(s => s.Reply).Where(r => r.Type == VoiceReplyTypes.Notice).ToList();

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition());
    }

    /// <summary>Runs <paramref name="action"/> as the voice session's own turn would see ChannelContext.</summary>
    private static async Task<T> InVoiceSession<T>(Func<Task<T>> action, SessionOwner? owner = null)
    {
        T result = default!;
        await ChannelContext.RunAsAsync(VoiceSessionDriver.ChannelName, Device, () =>
            ChannelContext.RunAsAsync(owner ?? VoiceSessionDriver.Owner, Session, async () => result = await action()));
        return result;
    }

    private Task<VoiceJobInfo?> StartJobAsync(string title) =>
        _jobs.StartAsync(title, $"{JobMarker} {title}", Session, Device);

    [Fact]
    public async Task VoiceTurn_HandsOffTheJob_EndsAtOnce_ThenTheNoticeArrives()
    {
        _voiceModel.Enqueue(CallsTool(VoiceJobTools.StartName, new { title = "the trip expenses PDF", instructions = $"{JobMarker} make a PDF of the trip expenses" }));
        _voiceModel.Enqueue(new TextDelta("I'll make the PDF in the background and tell you when it's ready."),
            Completed("I'll make the PDF in the background and tell you when it's ready."));
        _model.JobReply = "Made trip.pdf and sent it.\n\n**For the driver:** Your trip expenses PDF is ready. I've sent it to your phone.";

        await _driver.HandleAsync(VoiceRequest.Turn(Device, Session, "t1", "make me a PDF of the trip expenses", Now), CancellationToken.None);
        await _driver.WhenTurnCompleteAsync(Session).WaitAsync(TimeSpan.FromSeconds(5));

        var turn = _queue.RepliesFor("t1");
        Assert.Equal("ack,say,done", string.Join(",", turn.Select(r => r.Type)));
        Assert.Empty(Notices());
        Assert.Equal("the trip expenses PDF", Assert.Single(_jobs.Running(Device)).Title);

        _model.JobGate.SetResult();
        await EventuallyAsync(() => Notices().Count == 1);

        var notice = Notices().Single();
        Assert.Equal("Your trip expenses PDF is ready. I've sent it to your phone.", notice.Text);
        Assert.StartsWith("notice-", notice.TurnId);
        Assert.Equal(Session, _queue.Sent.Single(s => s.Reply == notice).SessionId);
        await EventuallyAsync(() => _jobs.Running(Device).Count == 0);
    }

    [Fact]
    public async Task AQuestionWhileAJobRuns_IsAnsweredNormally_NotSteeredIntoTheJob()
    {
        await StartJobAsync("the report");
        _voiceModel.Enqueue(new TextDelta("It's sunny in Delhi today."), Completed("It's sunny in Delhi today."));

        await _driver.HandleAsync(VoiceRequest.Turn(Device, Session, "t2", "what's the weather in Delhi", Now), CancellationToken.None);
        await _driver.WhenTurnCompleteAsync(Session).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["It's sunny in Delhi today."], _queue.RepliesFor("t2").Where(r => r.Type == VoiceReplyTypes.Say).Select(r => r.Text));
        _model.JobGate.SetResult();
        await EventuallyAsync(() => Notices().Count == 1);
    }

    [Fact]
    public async Task StoppedJob_SendsNoNotice()
    {
        await StartJobAsync("the trip PDF");

        var result = await InVoiceSession(() => new StopBackgroundJobTool(_jobs).InvokeAsync(
            JsonSerializer.SerializeToElement(new { which = "pdf" }), CancellationToken.None));

        Assert.Equal("Stopped the trip PDF.", result.Text);
        _model.JobGate.SetResult();
        await EventuallyAsync(() => _jobs.Running(Device).Count == 0);
        Assert.Empty(Notices());
    }

    [Fact]
    public async Task Stop_WithNoName_StopsTheOnlyJob_ButAsksWhichWhenThereAreTwo()
    {
        var first = await StartJobAsync("the PDF");
        Assert.Equal([first!], _jobs.Stop(Device, null));

        await StartJobAsync("the PDF");
        await StartJobAsync("the spreadsheet");
        Assert.Empty(_jobs.Stop(Device, null));
        Assert.Empty(_jobs.Stop("another-phone", "PDF"));
        _model.JobGate.SetResult();
    }

    [Fact]
    public async Task AtMostThreeJobsRunAtOnce()
    {
        for (var i = 0; i < VoiceJobs.MaxRunning; i++)
            Assert.NotNull(await StartJobAsync($"job {i}"));

        var result = await InVoiceSession(() => new StartBackgroundJobTool(_jobs).InvokeAsync(
            JsonSerializer.SerializeToElement(new { title = "one more", instructions = "x" }), CancellationToken.None));

        Assert.True(result.IsError);
        _model.JobGate.SetResult();
        await EventuallyAsync(() => Notices().Count == VoiceJobs.MaxRunning);
    }

    [Fact]
    public async Task AStoppedJob_FreesItsPlaceAtOnce()
    {
        for (var i = 0; i < VoiceJobs.MaxRunning; i++)
            await StartJobAsync($"job {i}");

        Assert.Single(_jobs.Stop(Device, "job 0"));

        Assert.NotNull(await StartJobAsync("one more"));
        _model.JobGate.SetResult();
    }

    [Fact]
    public async Task ListTool_NamesEachJobAndHowLongItHasRun()
    {
        var job = await StartJobAsync("the trip PDF");

        var result = await InVoiceSession(() => new ListBackgroundJobsTool(_jobs, () => Now.AddMinutes(3)).InvokeAsync(
            JsonSerializer.SerializeToElement(new { }), CancellationToken.None));

        Assert.Equal($"Running: the trip PDF (id {job!.Id}), running for 3 minutes.", result.Text);
        _model.JobGate.SetResult();
    }

    [Fact]
    public async Task JobTools_RefuseOutsideTheVoiceSession_AndInsideAJob()
    {
        var args = JsonSerializer.SerializeToElement(new { title = "t", instructions = "i" });
        var tool = new StartBackgroundJobTool(_jobs);

        Assert.True((await tool.InvokeAsync(args, CancellationToken.None)).IsError);
        Assert.True((await InVoiceSession(() => tool.InvokeAsync(args, CancellationToken.None), VoiceJobs.Owner)).IsError);
        Assert.Empty(_jobs.Running(Device));
    }

    [Theory]
    [InlineData("Done.\nFor the driver: Your PDF is ready.", false, "Your PDF is ready.")]
    [InlineData("For the driver: I couldn't finish the PDF because the folder was empty.\n", false, "I couldn't finish the PDF because the folder was empty.")]
    [InlineData("All done.\n\n**For the driver:**\nYour PDF is ready.", false, "Your PDF is ready.")]
    [InlineData("Made the file.", false, "The trip PDF is ready.")]
    [InlineData(null, false, "I couldn't finish the trip PDF.")]
    [InlineData("Half way.", true, "I couldn't finish the trip PDF.")]
    public void NoticeFor_PrefersTheJobsOwnLine(string? lastText, bool failed, string expected) =>
        Assert.Equal(expected, VoiceJobs.NoticeFor("the trip PDF", lastText, failed));
}
