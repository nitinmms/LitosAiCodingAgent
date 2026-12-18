using Litos.Agent.Session;
using Litos.Agent.Tools;
using Litos.Api.Channels;
using Litos.Api.Channels.Voice;
using Litos.Tools.Shell;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Tests.Channels.VoiceDrive;

public sealed class VoiceConfigStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "litos-voice-tests", Guid.NewGuid().ToString("n"));
    private string FilePath => Path.Combine(_dir, "voice.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void NoFile_StartsDisabled_WithShellAndFileToolsFull()
    {
        var store = new VoiceConfigStore(FilePath);

        Assert.False(store.Current.Enabled);
        Assert.Equal(ToolPermission.Full, store.Current.PermissionFor("shell"));
        Assert.Equal(ToolPermission.Full, store.Current.PermissionFor("write_file"));
        Assert.Equal(ToolPermission.Full, store.Current.PermissionFor("edit_file"));
        Assert.Equal(ToolPermission.Deny, store.Current.PermissionFor("mcp__gmail__send"));
    }

    [Fact]
    public void Update_PersistsAndReloads()
    {
        var store = new VoiceConfigStore(FilePath);
        var device = new PairedDevice("dev-1", "Pixel", DateTimeOffset.UnixEpoch);

        store.Update(cfg => cfg with
        {
            Enabled = true,
            RequestQueueUrl = "https://sqs.us-east-1.amazonaws.com/1/req.fifo",
            ReplyQueueUrl = "https://sqs.us-east-1.amazonaws.com/1/rep.fifo",
            Devices = [device],
            ToolPermissions = new Dictionary<string, ToolPermission> { ["shell"] = ToolPermission.Deny },
        });

        var reloaded = new VoiceConfigStore(FilePath).Current;
        Assert.True(reloaded.Enabled);
        Assert.True(reloaded.QueuesConfigured);
        Assert.Equal([device], reloaded.Devices);
        Assert.Equal(ToolPermission.Deny, reloaded.PermissionFor("shell"));
    }

    [Fact]
    public void HandEditedFileMissingCollections_LoadsWithDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, """{ "Enabled": true }""");

        var config = new VoiceConfigStore(FilePath).Current;

        Assert.True(config.Enabled);
        Assert.Empty(config.Devices);
        Assert.Equal(ToolPermission.Full, config.PermissionFor("shell"));
    }

    [Fact]
    public void Memory_IsOffByDefault()
    {
        var config = new VoiceConfigStore(FilePath).Current;

        Assert.Equal(ToolPermission.Deny, config.MemoryPermission);
        Assert.All(VoiceConfig.MemoryTools, tool => Assert.Equal(ToolPermission.Deny, config.PermissionFor(tool)));
    }

    [Fact]
    public void Memory_SwitchedOn_OpensOnlyTheEverydayMemoryTools_AndSurvivesReload()
    {
        var store = new VoiceConfigStore(FilePath);
        store.Update(cfg => cfg with
        {
            ToolPermissions = new Dictionary<string, ToolPermission>(cfg.ToolPermissions)
                .Concat(VoiceConfig.MemoryTools.Select(t => KeyValuePair.Create(t, ToolPermission.Full)))
                .ToDictionary(),
        });

        var reloaded = new VoiceConfigStore(FilePath).Current;
        Assert.Equal(ToolPermission.Full, reloaded.MemoryPermission);
        Assert.Equal(ToolPermission.Full, reloaded.PermissionFor("mcp__memory__memory_search"));
        Assert.Equal(ToolPermission.Full, reloaded.PermissionFor("mcp__memory__memory_store"));
        Assert.Equal(ToolPermission.Deny, reloaded.PermissionFor("mcp__memory__memory_ingest"));
        Assert.Equal(ToolPermission.Deny, reloaded.PermissionFor("mcp__memory__memory_cleanup"));
        Assert.Equal(ToolPermission.Full, reloaded.PermissionFor("shell"));
    }

    [Fact]
    public void Memory_PartlyOpenByHand_ShowsAsDeny()
    {
        var config = VoiceConfig.Empty with
        {
            ToolPermissions = new Dictionary<string, ToolPermission> { ["mcp__memory__memory_search"] = ToolPermission.Full },
        };

        Assert.Equal(ToolPermission.Deny, config.MemoryPermission);
    }

    [Fact]
    public void CorruptFile_LoadsEmpty()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");

        Assert.Equal(VoiceConfig.Empty, new VoiceConfigStore(FilePath).Current);
    }

    [Theory]
    [InlineData(null, "https://sqs.us-east-1.amazonaws.com/1/b.fifo", false)]
    [InlineData("https://example.com/a", "https://sqs.us-east-1.amazonaws.com/1/b.fifo", false)]
    [InlineData("https://sqs.us-east-1.amazonaws.com/1/a.fifo", "https://sqs.us-east-1.amazonaws.com/1/b.fifo", true)]
    public void QueuesConfigured_NeedsTwoSqsUrls(string? requests, string? replies, bool expected) =>
        Assert.Equal(expected, (VoiceConfig.Empty with { RequestQueueUrl = requests, ReplyQueueUrl = replies }).QueuesConfigured);
}

public class VoiceRequestFilterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);

    private static readonly VoiceConfig Paired =
        VoiceConfig.Empty with { Devices = [new PairedDevice("dev", "Pixel", Now)] };

    private static VoiceRequest Turn(DateTimeOffset sentAt, string device = "dev", string text = "hello") =>
        VoiceRequest.Turn(device, "ses", "turn", text, sentAt);

    [Fact]
    public void FreshTurnFromPairedDevice_Accepted() =>
        Assert.Equal(VoiceRequestVerdict.Accept, VoiceRequestFilter.Classify(Turn(Now.AddSeconds(-25)), Paired, Now));

    [Fact]
    public void OlderThanSixtySeconds_Stale() =>
        Assert.Equal(VoiceRequestVerdict.Stale, VoiceRequestFilter.Classify(Turn(Now.AddSeconds(-61)), Paired, Now));

    [Fact]
    public void FarInTheFuture_Stale() =>
        Assert.Equal(VoiceRequestVerdict.Stale, VoiceRequestFilter.Classify(Turn(Now.AddMinutes(5)), Paired, Now));

    [Fact]
    public void UnpairedDevice_Rejected() =>
        Assert.Equal(VoiceRequestVerdict.UnknownDevice, VoiceRequestFilter.Classify(Turn(Now, device: "stranger"), Paired, Now));

    [Fact]
    public void TurnWithoutText_Malformed() =>
        Assert.Equal(VoiceRequestVerdict.Malformed, VoiceRequestFilter.Classify(Turn(Now, text: "  "), Paired, Now));

    [Fact]
    public void UnknownType_Malformed() =>
        Assert.Equal(VoiceRequestVerdict.Malformed, VoiceRequestFilter.Classify(Turn(Now) with { Type = "shell" }, Paired, Now));

    [Fact]
    public void OtherProtocolVersion_WrongVersion() =>
        Assert.Equal(VoiceRequestVerdict.WrongVersion, VoiceRequestFilter.Classify(Turn(Now) with { V = 2 }, Paired, Now));

    [Fact]
    public void Null_Malformed() =>
        Assert.Equal(VoiceRequestVerdict.Malformed, VoiceRequestFilter.Classify(null, Paired, Now));
}

public class VoiceGatingApprovalGateTests
{
    private sealed class RecordingGate(ApprovalDecision decision) : IToolApprovalGate
    {
        public int Calls { get; private set; }

        public Task<ApprovalDecision> RequestAsync(ToolInvocationPreview preview, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(decision);
        }
    }

    private static VoiceConfigStore Store(params (string Tool, ToolPermission Permission)[] permissions)
    {
        var store = new VoiceConfigStore(Path.Combine(Path.GetTempPath(), "litos-voice-tests", Guid.NewGuid().ToString("n"), "voice.json"));
        if (permissions.Length > 0)
            store.Update(cfg => cfg with { ToolPermissions = permissions.ToDictionary(p => p.Tool, p => p.Permission) });
        return store;
    }

    private static ToolInvocationPreview Preview(string tool) => new(tool, "summary", null);

    [Fact]
    public async Task NonVoiceTurn_DelegatesToInner()
    {
        var inner = new RecordingGate(ApprovalDecision.Deny);
        var gate = new VoiceGatingApprovalGate(inner, Store());

        var decision = await gate.RequestAsync(Preview("shell"), CancellationToken.None);

        Assert.Equal(ApprovalDecision.Deny, decision);
        Assert.Equal(1, inner.Calls);
    }

    [Theory]
    [InlineData("shell", ApprovalDecision.Approve)]
    [InlineData("write_file", ApprovalDecision.Approve)]
    [InlineData("mcp__gmail__send_email", ApprovalDecision.Deny)]
    [InlineData("send_file", ApprovalDecision.Deny)]
    public async Task VoiceTurn_DefaultPermissions(string tool, ApprovalDecision expected)
    {
        var inner = new RecordingGate(ApprovalDecision.Approve);
        var gate = new VoiceGatingApprovalGate(inner, Store());
        ApprovalDecision decision = default;

        await ChannelContext.RunAsAsync("voice", "dev", async () => decision = await gate.RequestAsync(Preview(tool), CancellationToken.None));

        Assert.Equal(expected, decision);
        Assert.Equal(0, inner.Calls);
    }

    [Theory]
    [InlineData("mcp__memory__memory_store", ApprovalDecision.Approve)]
    [InlineData("mcp__memory__memory_delete", ApprovalDecision.Approve)]
    [InlineData("mcp__memory__memory_harvest", ApprovalDecision.Deny)]
    [InlineData("mcp__gmail__send_email", ApprovalDecision.Deny)]
    public async Task VoiceTurn_MemorySwitchedOn_ApprovesOnlyMemoryTools(string tool, ApprovalDecision expected)
    {
        var gate = new VoiceGatingApprovalGate(
            new RecordingGate(ApprovalDecision.Approve),
            Store([.. VoiceConfig.MemoryTools.Select(t => (t, ToolPermission.Full))]));
        ApprovalDecision decision = default;

        await ChannelContext.RunAsAsync("voice", "dev", async () => decision = await gate.RequestAsync(Preview(tool), CancellationToken.None));

        Assert.Equal(expected, decision);
    }

    [Fact]
    public async Task VoiceTurn_AskIsTreatedAsDeny()
    {
        var gate = new VoiceGatingApprovalGate(new RecordingGate(ApprovalDecision.Approve), Store(("shell", ToolPermission.Ask)));
        ApprovalDecision decision = default;

        await ChannelContext.RunAsAsync("voice", "dev", async () => decision = await gate.RequestAsync(Preview("shell"), CancellationToken.None));

        Assert.Equal(ApprovalDecision.Deny, decision);
    }

    [Fact]
    public async Task TelegramTurn_StillGoesToInner()
    {
        var inner = new RecordingGate(ApprovalDecision.Approve);
        var gate = new VoiceGatingApprovalGate(inner, Store(("shell", ToolPermission.Deny)));
        ApprovalDecision decision = default;

        await ChannelContext.RunAsAsync("telegram", "1", async () => decision = await gate.RequestAsync(Preview("shell"), CancellationToken.None));

        Assert.Equal(ApprovalDecision.Approve, decision);
        Assert.Equal(1, inner.Calls);
    }
}

public class VoiceSystemPromptProviderTests
{
    private sealed class FixedProvider : ISystemPromptProvider
    {
        public Task<SystemPromptSections?> BuildAsync(ToolRegistry tools, string? workingDirectory, CancellationToken ct) =>
            Task.FromResult<SystemPromptSections?>(new SystemPromptSections("id", "tools", "Guidelines:\n- Be concise", null, [], "footer"));
    }

    [Fact]
    public async Task VoiceTurn_AddsVoiceGuidelines()
    {
        var provider = new VoiceSystemPromptProvider(new FixedProvider());
        SystemPromptSections? sections = null;

        await ChannelContext.RunAsAsync("voice", "dev", async () =>
            sections = await provider.BuildAsync(new ToolRegistry([]), null, CancellationToken.None));

        Assert.StartsWith("Guidelines:\n- Be concise", sections!.Guidelines);
        Assert.Contains(VoiceSystemPromptProvider.VoiceGuidelines, sections.Guidelines);
    }

    [Fact]
    public async Task BackgroundJobTurn_GetsTheJobGuidelines_NotTheSpokenOnes()
    {
        var provider = new VoiceSystemPromptProvider(new FixedProvider());
        SystemPromptSections? sections = null;

        await ChannelContext.RunAsAsync("voice", "dev", () =>
            ChannelContext.RunAsAsync(VoiceJobs.Owner, "job-1", async () =>
                sections = await provider.BuildAsync(new ToolRegistry([]), null, CancellationToken.None)));

        Assert.Contains(VoiceJobs.Guidelines, sections!.Guidelines);
        Assert.DoesNotContain(VoiceSystemPromptProvider.VoiceGuidelines, sections.Guidelines);
    }

    [Fact]
    public async Task LiveModeAsk_GetsTheLiveAskGuidelines_NotTheSpokenOnes()
    {
        var provider = new VoiceSystemPromptProvider(new FixedProvider());
        SystemPromptSections? sections = null;

        await ChannelContext.RunAsAsync("voice", "dev", () =>
            ChannelContext.RunAsAsync(VoiceSessionDriver.Owner, "ask-journey-1234", async () =>
                sections = await provider.BuildAsync(new ToolRegistry([]), null, CancellationToken.None)));

        Assert.Contains(VoiceSystemPromptProvider.LiveAskGuidelines, sections!.Guidelines);
        Assert.DoesNotContain(VoiceSystemPromptProvider.VoiceGuidelines, sections.Guidelines);
    }

    [Theory]
    [InlineData("memprofile-journey-1234")]
    [InlineData("mempass-journey-1234")]
    public async Task MemoryHousekeeping_GetsItsOwnGuidelines(string session)
    {
        var provider = new VoiceSystemPromptProvider(new FixedProvider());
        SystemPromptSections? sections = null;

        await ChannelContext.RunAsAsync("voice", "dev", () =>
            ChannelContext.RunAsAsync(VoiceSessionDriver.Owner, session, async () =>
                sections = await provider.BuildAsync(new ToolRegistry([]), null, CancellationToken.None)));

        Assert.Contains(LiveMemory.Guidelines, sections!.Guidelines);
        Assert.DoesNotContain(VoiceSystemPromptProvider.VoiceGuidelines, sections.Guidelines);
    }

    [Fact]
    public async Task OtherTurns_Unchanged()
    {
        var provider = new VoiceSystemPromptProvider(new FixedProvider());

        var sections = await provider.BuildAsync(new ToolRegistry([]), null, CancellationToken.None);

        Assert.Equal("Guidelines:\n- Be concise", sections!.Guidelines);
    }
}

public class VoiceAwsCredentialsTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void DedicatedKeyPair_IsUsed()
    {
        var credentials = VoiceAwsCredentials.FromEnvironment(Env(
            (VoiceAwsCredentials.AccessKeyIdVariable, "AKIAVOICE"),
            (VoiceAwsCredentials.SecretAccessKeyVariable, "voice-secret")));

        var key = Assert.IsType<Amazon.Runtime.BasicAWSCredentials>(credentials).GetCredentials();
        Assert.Equal("AKIAVOICE", key.AccessKey);
        Assert.Equal("voice-secret", key.SecretKey);
    }

    [Fact]
    public void OnlyTheAmbientAwsVariables_AreIgnored()
    {
        var credentials = VoiceAwsCredentials.FromEnvironment(Env(
            ("AWS_ACCESS_KEY_ID", "AKIABROADER"),
            ("AWS_SECRET_ACCESS_KEY", "broader-secret"),
            ("AWS_PROFILE", "default")));

        Assert.Null(credentials);
    }

    [Fact]
    public void HalfAKeyPair_AndNoProfile_IsNotConfigured() =>
        Assert.Null(VoiceAwsCredentials.FromEnvironment(Env((VoiceAwsCredentials.AccessKeyIdVariable, "AKIAVOICE"))));

    [Fact]
    public void UnknownProfile_IsNotConfigured() =>
        Assert.Null(VoiceAwsCredentials.FromEnvironment(Env((VoiceAwsCredentials.ProfileVariable, "no-such-profile-" + Guid.NewGuid().ToString("n")))));
}
