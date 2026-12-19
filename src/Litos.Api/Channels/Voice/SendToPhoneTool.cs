using System.Text.Json;
using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using Litos.Agent.Tools;
using Litos.Tools.Shell;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Channels.Voice;

/// <summary>Where a file for the phone is put so the phone can fetch it (docs/ReadMe_VoiceDrive.md §13.5).</summary>
public interface IPhoneFileStore
{
    /// <summary>Uploads <paramref name="path"/> and returns what the phone needs to download it.</summary>
    Task<VoiceFile> UploadAsync(string path, string deviceId, CancellationToken ct);
}

/// <summary>
/// IPhoneFileStore over S3: the bucket is VoiceConfig.FilesBucket, in the reply queue's region; objects go under
/// <c>files/{deviceId}/{fileId}/{name}</c> with S3-managed encryption, and the phone gets a 7-day pre-signed GET.
/// The bucket's own lifecycle rule deletes them after 7 days. Same explicit litos-voice-pc key as the queues.
/// </summary>
/// <remarks>
/// Files the other way (§13.9) use the same bucket: the phone puts one at <c>files/{deviceId}/{fileId}/upload</c> and reads
/// <c>files/{deviceId}/{fileId}/result.json</c>, both through links made here.
/// </remarks>
public sealed class S3PhoneFileStore(VoiceConfigStore store, Amazon.Runtime.AWSCredentials credentials) : IPhoneFileStore, ISharedFileStore, IDisposable
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(7);

    private readonly Lock _lock = new();
    private (string Region, AmazonS3Client Client)? _client;

    public async Task<VoiceFile> UploadAsync(string path, string deviceId, CancellationToken ct)
    {
        var (client, bucket) = Open();

        var fileId = Guid.NewGuid().ToString("N");
        var name = Path.GetFileName(path);
        var key = $"files/{deviceId}/{fileId}/{name}";
        var contentType = SendToPhoneTool.ContentTypeFor(name);
        await client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            FilePath = path,
            ContentType = contentType,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
        }, ct);

        var expiresAt = DateTimeOffset.UtcNow.Add(LinkLifetime).AddMinutes(-5);
        var url = await LinkAsync(client, bucket, key, HttpVerb.GET, expiresAt.AddMinutes(5));
        return new VoiceFile(fileId, name, new FileInfo(path).Length, contentType, url, expiresAt);
    }

    // ---------- shared from the phone ----------

    /// <summary>Long enough for a phone that loses its signal for the day.</summary>
    public static readonly TimeSpan ShareLinkLifetime = TimeSpan.FromDays(2);

    public bool CanTakeFiles => store.Current.FilesBucket is not null;

    public async Task<VoiceUpload> PrepareAsync(string deviceId, string fileId, CancellationToken ct)
    {
        var (client, bucket) = Open();
        var expiresAt = DateTimeOffset.UtcNow.Add(ShareLinkLifetime);
        return new VoiceUpload(fileId,
            await LinkAsync(client, bucket, UploadKey(deviceId, fileId), HttpVerb.PUT, expiresAt),
            await LinkAsync(client, bucket, ResultKey(deviceId, fileId), HttpVerb.GET, expiresAt),
            expiresAt.AddMinutes(-5));
    }

    public async Task DownloadAsync(string deviceId, string fileId, string path, CancellationToken ct)
    {
        var (client, bucket) = Open();
        using var response = await client.GetObjectAsync(bucket, UploadKey(deviceId, fileId), ct);
        if (response.ContentLength > VoiceShare.MaxSize) // what was really uploaded, whatever the phone said
            throw new SharedFileException("It's bigger than 25 MB.");
        await using var target = File.Create(path);
        await response.ResponseStream.CopyToAsync(target, ct);
    }

    public async Task SaveResultAsync(string deviceId, VoiceShareResult result, CancellationToken ct)
    {
        var (client, bucket) = Open();
        await client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = ResultKey(deviceId, result.FileId),
            ContentBody = VoiceProtocol.Serialize(result),
            ContentType = "application/json",
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256,
        }, ct);
    }

    private static string UploadKey(string deviceId, string fileId) => $"files/{deviceId}/{fileId}/upload";
    private static string ResultKey(string deviceId, string fileId) => $"files/{deviceId}/{fileId}/result.json";

    private static Task<string> LinkAsync(AmazonS3Client client, string bucket, string key, HttpVerb verb, DateTimeOffset expiresAt) =>
        client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key,
            Verb = verb,
            Protocol = Protocol.HTTPS,
            Expires = expiresAt.UtcDateTime,
        });

    private (AmazonS3Client Client, string Bucket) Open()
    {
        var config = store.Current;
        var bucket = config.FilesBucket ?? throw new InvalidOperationException("No files bucket is set on the Voice page.");
        var region = VoiceProtocol.RegionFromQueueUrl(config.ReplyQueueUrl)
            ?? throw new InvalidOperationException("Voice queue URLs are not configured.");
        return (ClientFor(region), bucket);
    }

    private AmazonS3Client ClientFor(string region)
    {
        lock (_lock)
        {
            if (_client is { } existing && existing.Region == region)
                return existing.Client;
            _client?.Client.Dispose();
            var client = new AmazonS3Client(credentials, RegionEndpoint.GetBySystemName(region));
            _client = (region, client);
            return client;
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _client?.Client.Dispose();
    }
}

/// <summary>
/// Lets the model hand a file to the user during a voice drive: uploads it (IPhoneFileStore) and sends a
/// <c>file</c> reply, which the phone downloads into Download/Litos and announces once it is saved. Voice-only,
/// like send_file is Telegram-only; gated by voice.json like every voice tool.
/// </summary>
public sealed class SendToPhoneTool(IPhoneFileStore files, IVoiceQueue queue, IToolApprovalGate approvalGate) : ITool
{
    public const string ToolName = "send_to_phone";

    /// <summary>Big enough for any report or spreadsheet; a mobile download in a car stays reasonable.</summary>
    public const long MaxFileSizeBytes = VoiceShare.MaxSize;

    public string Name => ToolName;

    public string Description =>
        "Send a file from the workspace to the user's phone during a voice drive. The phone downloads it into its "
        + "Download/Litos folder and its Files list, and tells the user when it's saved, so the user can open it "
        + "after the drive. Use it whenever the user asks for a file, document, PDF or sheet to be sent, shared or "
        + "given to them. Only available in a voice drive.";

    public JsonElement ParameterSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            path = new { type = "string", description = "Path to the file, inside the workspace." },
        },
        required = new[] { "path" },
    });

    public async Task<ToolResult> InvokeAsync(JsonElement arguments, CancellationToken ct)
    {
        if (ChannelContext.Current != VoiceSessionDriver.ChannelName
            || ChannelContext.ChannelId is not { } deviceId
            || ChannelContext.SessionId is not { } sessionId)
            return ToolResult.Error("send_to_phone is only available during a voice drive.");

        var path = arguments.GetStringOrNull("path");
        if (string.IsNullOrWhiteSpace(path))
            return ToolResult.Error("The 'path' argument is required.");

        var fullPath = ResolveInWorkspace(path, WorkspaceRoot());
        if (fullPath is null)
            return ToolResult.Error($"{path} is outside the workspace; only workspace files can be sent.");
        if (!File.Exists(fullPath))
            return ToolResult.Error($"File not found: {path}");

        var length = new FileInfo(fullPath).Length;
        if (length > MaxFileSizeBytes)
            return ToolResult.Error($"{path} is {length / (1024 * 1024)} MB; the limit for the phone is 25 MB.");

        var decision = await approvalGate.RequestAsync(new ToolInvocationPreview(Name, $"Send {path} to the phone", null), ct);
        if (decision == ApprovalDecision.Deny)
            return ToolResult.Error("Sending files to the phone is turned off on the Voice page.");

        VoiceFile file;
        try
        {
            file = await files.UploadAsync(fullPath, deviceId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResult.Error($"Could not upload the file for the phone: {ex.Message}");
        }

        await queue.SendReplyAsync(VoiceReply.ForFile(file), sessionId, ct);
        return ToolResult.Ok(
            $"Sending {file.Name} to the phone. The phone downloads it and announces when it's saved, so tell the user "
            + "it's on its way rather than that it has arrived.");
    }

    /// <summary>The workspace mounted into the container (LITOS_WORKSPACE), else the current directory.</summary>
    internal static string WorkspaceRoot() =>
        Environment.GetEnvironmentVariable("LITOS_WORKSPACE") is { Length: > 0 } root ? root : Directory.GetCurrentDirectory();

    /// <summary>The full path of <paramref name="path"/> if it lies inside <paramref name="root"/>, else null.</summary>
    internal static string? ResolveInWorkspace(string path, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(fullRoot, path));
        return full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    internal static string ContentTypeFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".txt" or ".log" => "text/plain",
        ".md" => "text/markdown",
        ".csv" => "text/csv",
        ".json" => "application/json",
        ".html" or ".htm" => "text/html",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        ".zip" => "application/zip",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        _ => "application/octet-stream",
    };
}
