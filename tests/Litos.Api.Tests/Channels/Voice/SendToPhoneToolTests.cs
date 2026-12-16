using System.Text.Json;
using Litos.Agent.Session;
using Litos.Agent.Tools;
using Litos.Api.Channels;
using Litos.Api.Channels.Voice;
using Litos.Api.Tests.Fakes;
using Litos.Tools.Shell;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Tests.Channels.VoiceDrive;

public sealed class SendToPhoneToolTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "litos-send-to-phone", Guid.NewGuid().ToString("n"));
    private readonly string? _previousWorkspace = Environment.GetEnvironmentVariable("LITOS_WORKSPACE");
    private readonly FakeVoiceQueue _queue = new();
    private readonly FakeFileStore _files = new();

    public SendToPhoneToolTests()
    {
        Directory.CreateDirectory(_workspace);
        Environment.SetEnvironmentVariable("LITOS_WORKSPACE", _workspace);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LITOS_WORKSPACE", _previousWorkspace);
        Directory.Delete(_workspace, recursive: true);
    }

    private sealed class FakeFileStore : IPhoneFileStore
    {
        public List<(string Path, string DeviceId)> Uploads { get; } = [];
        public Exception? Failure { get; set; }

        public Task<VoiceFile> UploadAsync(string path, string deviceId, CancellationToken ct)
        {
            if (Failure is not null) throw Failure;
            Uploads.Add((path, deviceId));
            var name = Path.GetFileName(path);
            return Task.FromResult(new VoiceFile("f1", name, new FileInfo(path).Length, "application/pdf",
                "https://bucket.s3.amazonaws.com/x?sig", DateTimeOffset.UnixEpoch));
        }
    }

    private sealed class FixedGate(ApprovalDecision decision) : IToolApprovalGate
    {
        public Task<ApprovalDecision> RequestAsync(ToolInvocationPreview preview, CancellationToken ct) => Task.FromResult(decision);
    }

    private SendToPhoneTool Tool(ApprovalDecision decision = ApprovalDecision.Approve) => new(_files, _queue, new FixedGate(decision));

    private static JsonElement Args(string path) => JsonSerializer.SerializeToElement(new { path });

    private static async Task<ToolResult> InVoiceDrive(Func<Task<ToolResult>> call)
    {
        ToolResult result = null!;
        await ChannelContext.RunAsAsync(new SessionOwner("voice"), "drive-1", () =>
            ChannelContext.RunAsAsync("voice", "phone-1", async () => result = await call()));
        return result;
    }

    private string WriteFile(string name, int bytes = 10)
    {
        var path = Path.Combine(_workspace, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Fact]
    public async Task InAVoiceDrive_UploadsForThatPhone_AndSendsAFileReplyOnTheSession()
    {
        WriteFile("strategy.pdf");

        var result = await InVoiceDrive(() => Tool().InvokeAsync(Args("strategy.pdf"), CancellationToken.None));

        Assert.False(result.IsError, result.Text);
        var upload = Assert.Single(_files.Uploads);
        Assert.Equal(Path.Combine(_workspace, "strategy.pdf"), upload.Path);
        Assert.Equal("phone-1", upload.DeviceId);
        var (reply, sessionId) = Assert.Single(_queue.Sent);
        Assert.Equal("drive-1", sessionId);
        Assert.Equal(VoiceReplyTypes.File, reply.Type);
        Assert.Equal("file-f1", reply.TurnId);
        Assert.Equal("strategy.pdf", reply.File!.Name);
        Assert.Contains("on its way", result.Text);
    }

    [Fact]
    public async Task OutsideAVoiceDrive_Refuses()
    {
        WriteFile("a.txt");

        var result = await Tool().InvokeAsync(Args("a.txt"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(_files.Uploads);
        Assert.Empty(_queue.Sent);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/etc/passwd")]
    public async Task PathsOutsideTheWorkspace_AreRefused(string path)
    {
        var result = await InVoiceDrive(() => Tool().InvokeAsync(Args(path), CancellationToken.None));

        Assert.True(result.IsError);
        Assert.Contains("outside the workspace", result.Text);
        Assert.Empty(_files.Uploads);
    }

    [Fact]
    public async Task MissingFile_TooBigFile_AndDeniedTool_SendNothing()
    {
        WriteFile("big.bin", (int)SendToPhoneTool.MaxFileSizeBytes + 1);
        WriteFile("ok.txt");

        var missing = await InVoiceDrive(() => Tool().InvokeAsync(Args("nope.pdf"), CancellationToken.None));
        var big = await InVoiceDrive(() => Tool().InvokeAsync(Args("big.bin"), CancellationToken.None));
        var denied = await InVoiceDrive(() => Tool(ApprovalDecision.Deny).InvokeAsync(Args("ok.txt"), CancellationToken.None));

        Assert.True(missing.IsError);
        Assert.Contains("25 MB", big.Text);
        Assert.Contains("turned off", denied.Text);
        Assert.Empty(_files.Uploads);
        Assert.Empty(_queue.Sent);
    }

    [Fact]
    public async Task UploadFailure_IsAToolError_AndNothingIsSent()
    {
        WriteFile("a.pdf");
        _files.Failure = new InvalidOperationException("No files bucket is set on the Voice page.");

        var result = await InVoiceDrive(() => Tool().InvokeAsync(Args("a.pdf"), CancellationToken.None));

        Assert.True(result.IsError);
        Assert.Contains("No files bucket", result.Text);
        Assert.Empty(_queue.Sent);
    }

    [Fact]
    public void FileReply_RoundTripsThroughTheWireFormat()
    {
        var file = new VoiceFile("abc", "plan.xlsx", 1234, "application/vnd.ms-excel", "https://x/y?z", DateTimeOffset.UnixEpoch);

        var back = VoiceProtocol.TryDeserialize<VoiceReply>(VoiceProtocol.Serialize(VoiceReply.ForFile(file)));

        Assert.Equal(VoiceReplyTypes.File, back!.Type);
        Assert.Equal(file, back.File);
        Assert.Equal("file-abc:0", back.DeduplicationId);
    }

    [Fact]
    public void NewConfigs_LetVoiceSendFiles()
    {
        Assert.Equal(ToolPermission.Full, VoiceConfig.Empty.PermissionFor(SendToPhoneTool.ToolName));
        Assert.Null(VoiceConfig.Empty.FilesBucket);
    }

    [Theory]
    [InlineData("report.PDF", "application/pdf")]
    [InlineData("data.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("noext", "application/octet-stream")]
    public void ContentTypes(string name, string expected) => Assert.Equal(expected, SendToPhoneTool.ContentTypeFor(name));
}
