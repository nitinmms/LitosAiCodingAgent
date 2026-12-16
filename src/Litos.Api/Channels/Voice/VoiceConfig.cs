using System.Text.Json;
using System.Text.Json.Serialization;
using Litos.Tools.Shell;
using Litos.VoiceDrive.Contracts;

namespace Litos.Api.Channels.Voice;

/// <summary>A phone allowed to talk to this PC. Requests from any other device id are dropped.</summary>
public sealed record PairedDevice(string DeviceId, string Name, DateTimeOffset PairedAt);

/// <summary>
/// Voice Drive channel state (docs/ReadMe_VoiceDrive.md §7), set up like TelegramConfig: everything
/// except the AWS key itself, which comes from the environment (AWS_ACCESS_KEY_ID /
/// AWS_SECRET_ACCESS_KEY, or AWS_PROFILE) the same way TELEGRAM_BOT_TOKEN does. Persisted as
/// voice.json beside telegram.json under the /data mount.
///
/// ToolPermissions gates shell/write_file/edit_file and every MCP tool for voice-originated turns
/// (VoiceGatingApprovalGate). A tool absent from the dictionary is denied. Unlike Telegram, the
/// defaults give the file and shell tools Full: calculations on the user's files are the point of
/// voice (§2), and the container is the boundary (§8). Ask has no voice flow yet, so it is treated
/// as Deny. The one MCP server the Voice page can open is long-term memory (MemoryTools); it is
/// off until the user switches it on.
/// </summary>
public sealed record VoiceConfig(
    bool Enabled,
    string? RequestQueueUrl,
    string? ReplyQueueUrl,
    IReadOnlyDictionary<string, ToolPermission> ToolPermissions,
    IReadOnlyList<PairedDevice> Devices)
{
    public static IReadOnlyDictionary<string, ToolPermission> DefaultToolPermissions { get; } =
        new Dictionary<string, ToolPermission>
        {
            ["shell"] = ToolPermission.Full,
            ["write_file"] = ToolPermission.Full,
            ["edit_file"] = ToolPermission.Full,
            [SendToPhoneTool.ToolName] = ToolPermission.Full,
        };

    /// <summary>
    /// The private S3 bucket files for the phone go through (§13.5), in the same region as the queues. Null until
    /// set on the Voice page; send_to_phone says so instead of failing obscurely.
    /// </summary>
    public string? FilesBucket { get; init; }

    public static VoiceConfig Empty { get; } =
        new(Enabled: false, RequestQueueUrl: null, ReplyQueueUrl: null, DefaultToolPermissions, Devices: []);

    public ToolPermission PermissionFor(string toolName) =>
        ToolPermissions.GetValueOrDefault(toolName, ToolPermission.Deny);

    /// <summary>
    /// Name of the long-term memory MCP server (docker-compose.yml's litos-memory service,
    /// registered on /mcp under this name). It is the one MCP server the Voice page can open to
    /// voice turns: its everyday tools only read and write the user's own memory store, so Full
    /// needs no spoken Ask.
    /// </summary>
    public const string MemoryServerName = "memory";

    /// <summary>The memory tools the Voice page's Memory row switches together. The server's bulk
    /// tools (ingest, harvest, cleanup, quality, graph…) are left out, so they stay denied by voice.</summary>
    public static IReadOnlyList<string> MemoryTools { get; } =
    [
        .. new[] { "memory_store", "memory_search", "memory_list", "memory_update", "memory_delete" }
            .Select(tool => $"mcp__{MemoryServerName}__{tool}"),
    ];

    /// <summary>Full only when every memory tool is Full, so a half-open hand edit shows as Deny.</summary>
    [JsonIgnore]
    public ToolPermission MemoryPermission =>
        MemoryTools.All(tool => PermissionFor(tool) == ToolPermission.Full) ? ToolPermission.Full : ToolPermission.Deny;

    /// <summary>Both queue URLs set and recognisable as SQS queue URLs (the region is read from them).</summary>
    [JsonIgnore]
    public bool QueuesConfigured =>
        VoiceProtocol.RegionFromQueueUrl(RequestQueueUrl) is not null
        && VoiceProtocol.RegionFromQueueUrl(ReplyQueueUrl) is not null;

    public bool IsPaired(string deviceId) => Devices.Any(d => d.DeviceId == deviceId);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static VoiceConfig Load(string path)
    {
        if (!File.Exists(path))
            return Empty;

        try
        {
            var loaded = JsonSerializer.Deserialize<VoiceConfig>(File.ReadAllText(path), JsonOptions);
            // A hand-edited file can leave out either collection; System.Text.Json then leaves it
            // null rather than applying the record's defaults.
            return loaded is null
                ? Empty
                : loaded with
                {
                    ToolPermissions = loaded.ToolPermissions ?? DefaultToolPermissions,
                    Devices = loaded.Devices ?? [],
                };
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}

/// <summary>Thread-safe live holder for VoiceConfig, the same shape as TelegramConfigStore.</summary>
public sealed class VoiceConfigStore
{
    private readonly Lock _lock = new();
    private readonly string _stateFilePath;
    private VoiceConfig _current;

    public VoiceConfigStore(string? stateFilePath = null)
    {
        _stateFilePath = stateFilePath ?? Path.Combine(DefaultStateDirectory(), "voice.json");
        _current = VoiceConfig.Load(_stateFilePath);
    }

    private static string DefaultStateDirectory() =>
        Environment.GetEnvironmentVariable("LITOS_STATE_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".litos");

    public VoiceConfig Current
    {
        get { lock (_lock) return _current; }
    }

    public void Update(Func<VoiceConfig, VoiceConfig> mutate)
    {
        lock (_lock)
        {
            _current = mutate(_current);
            _current.Save(_stateFilePath);
        }
    }
}
