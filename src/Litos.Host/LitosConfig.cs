using System.Text.Json;
using System.Text.Json.Serialization;

namespace Litos.Host;

public sealed record LitosConfig(
    string DefaultProvider,
    string? DefaultModel,
    string? LastWorkingDirectory,
    IReadOnlyDictionary<string, string> ApiKeys,
    // Base URL of a local OpenAI-compatible server (LM Studio, Ollama, vLLM, ...) for the
    // "local" chat provider. Unlike every other provider, "local" needs no API key to be
    // usable — it's gated on this being set rather than on ApiKeys containing "local" (see
    // IsProviderConfigured) — so this is its own field rather than living in ApiKeys.
    string? LocalBaseUrl = null,
    int? ShellCommandTimeoutSeconds = null,
    int? StreamIdleTimeoutSeconds = null,
    int? ToolCallIdleTimeoutSeconds = null,
    int? ReadFileMaxBytes = null,
    int? ShellMaxOutputBytes = null,
    // The session Litos.Gui last had on screen, so a restart reopens it (MainWindow's
    // RememberCurrentSession / TryLoadSessionToRestoreAsync). Written only by SaveLastSessionId;
    // Save() keeps the on-disk value, so no face's stale snapshot can undo it.
    string? LastSessionId = null)
{
    /// <summary>
    /// Hard wall-clock cap on a single `shell` tool command — see ShellTool's own doc comment
    /// for why this exists (a command with no timeout can hang a turn forever, e.g. a CLI
    /// blocking on an interactive prompt that will never receive input). Exposed as a raw
    /// int-seconds config field (rather than TimeSpan, which System.Text.Json doesn't round-trip
    /// as a plain human-editable number) so a user can override it in config.json without a
    /// code change; unset means "use ShellTool's own 5-minute default".
    /// </summary>
    public TimeSpan? ShellCommandTimeout =>
        ShellCommandTimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>
    /// How long AgentLoop waits for the NEXT chunk of a provider's response stream before treating
    /// the connection as stalled — see AgentLoop.DefaultStreamIdleTimeout's own doc comment for why
    /// it resets per-chunk rather than capping the whole request. That 60s default is generous
    /// enough for the hosted providers it was tuned against, but a local model (LM Studio, Ollama,
    /// ...) running on memory-constrained hardware can legitimately take longer than that just to
    /// produce its first token once the transcript's context grows — confirmed live: a local
    /// qwen3.8-27b-mlx run on a 24GB Mac hit exactly this at 54% context usage. Unset means "use
    /// AgentLoop's own 60s default"; same int-seconds-not-TimeSpan reasoning as
    /// ShellCommandTimeoutSeconds above.
    /// </summary>
    public TimeSpan? StreamIdleTimeout =>
        StreamIdleTimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>
    /// The same idea as StreamIdleTimeout, but for the stretch after a provider has announced a
    /// tool call and before it delivers that call's arguments — where silence means something
    /// completely different. LM Studio does not stream tool-call arguments incrementally the way
    /// it streams ordinary content: it sends the function name immediately, then emits nothing at
    /// all while the model composes the entire argument blob, then delivers it in one chunk
    /// (measured against qwen3.8-27b-mlx: name at 27s, then 295.8 seconds of complete silence, then
    /// 6,876 characters at once). That gap grows with the size of whatever the model is writing and
    /// how fast it runs, so a file of any real size can out-wait any sane StreamIdleTimeout — which
    /// is exactly what kept killing healthy write_file turns. Once a tool call has been announced,
    /// silence is expected rather than suspicious, so this budget applies instead of the ordinary
    /// one. Still bounded, not infinite: a genuinely wedged model should eventually surface an error
    /// rather than leaving the turn spinning forever. Unset means "use AgentLoop's own 30-minute
    /// default"; same int-seconds-not-TimeSpan reasoning as the two fields above.
    /// </summary>
    public TimeSpan? ToolCallIdleTimeout =>
        ToolCallIdleTimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

    private static readonly IReadOnlyDictionary<string, string> EnvVarNames = new Dictionary<string, string>
    {
        ["anthropic"] = "ANTHROPIC_API_KEY",
        ["openai"] = "OPENAI_API_KEY",
        ["gemini"] = "GEMINI_API_KEY",
        ["mesh_api"] = "MESHAPI_API_KEY",
        ["openrouter"] = "OPENROUTER_API_KEY",
        ["local"] = "LOCAL_API_KEY",
        ["tavily"] = "TAVILY_API_KEY",
        ["telegram"] = "TELEGRAM_BOT_TOKEN",
    };

    /// <summary>
    /// The subset of ApiKeys that are chat providers (as opposed to tool-only keys like
    /// "tavily") — callers that pick/prompt-for an active chat provider filter to these
    /// rather than assuming every key in ApiKeys is one.
    /// </summary>
    public static readonly IReadOnlyList<string> ChatProviderNames = ["anthropic", "openai", "gemini", "mesh_api", "openrouter", "local"];

    /// <summary>
    /// True if <paramref name="providerName"/> has enough configuration to be usable. Every
    /// provider but "local" means "has an API key"; "local" means "has a base URL" instead —
    /// a local OpenAI-compatible server (LM Studio, Ollama, ...) typically needs no real key at
    /// all, so gating it on ApiKeys the way every other provider is gated would make it
    /// unreachable without a key it doesn't need.
    /// </summary>
    public bool IsProviderConfigured(string providerName) =>
        providerName == "local" ? !string.IsNullOrEmpty(LocalBaseUrl) : ApiKeys.ContainsKey(providerName);

    /// <summary>
    /// Chat providers with enough configuration to actually be selected — the candidate list
    /// every face (Console/Gui/Api) builds its provider picker from, in one place instead of
    /// each face re-deriving "has a key, or is local with a base url" independently.
    /// </summary>
    public IReadOnlyList<string> AvailableChatProviders => [.. ChatProviderNames.Where(IsProviderConfigured)];

    // internal set, not init: a test that exercises Save() (e.g. via AgentWorker.SwitchProviderAsync/
    // SetModel) must redirect this to a scratch path first, or it silently overwrites the real
    // developer's ~/.litos/config.json — this happened for real (a "fake"/"new-default" test
    // fixture value ended up as someone's actual DefaultProvider/DefaultModel). No production code
    // ever reassigns this; it exists purely so a test fixture can point it at a temp file for the
    // duration of one test and restore it afterward.
    public static string ConfigFilePath { get; internal set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".litos", "config.json");

    public static LitosConfig Load()
    {
        var onDisk = LoadFromDisk();

        var apiKeys = new Dictionary<string, string>();
        foreach (var (provider, envVar) in EnvVarNames)
        {
            // Environment variable always wins; the config file is only a fallback
            // for a provider whose env var is absent.
            var value = GetEnvironmentVariable(envVar)
                ?? (provider == "gemini" ? GetEnvironmentVariable("GOOGLE_API_KEY") : null)
                ?? onDisk?.ApiKeys.GetValueOrDefault(provider);

            if (!string.IsNullOrEmpty(value))
                apiKeys[provider] = value;
        }

        return new LitosConfig(
            DefaultProvider: onDisk?.DefaultProvider ?? "anthropic",
            DefaultModel: onDisk?.DefaultModel,
            LastWorkingDirectory: onDisk?.LastWorkingDirectory,
            ApiKeys: apiKeys,
            LocalBaseUrl: GetEnvironmentVariable("LOCAL_BASE_URL") ?? onDisk?.LocalBaseUrl,
            ShellCommandTimeoutSeconds: onDisk?.ShellCommandTimeoutSeconds,
            StreamIdleTimeoutSeconds: onDisk?.StreamIdleTimeoutSeconds,
            ToolCallIdleTimeoutSeconds: onDisk?.ToolCallIdleTimeoutSeconds,
            ReadFileMaxBytes: onDisk?.ReadFileMaxBytes,
            ShellMaxOutputBytes: onDisk?.ShellMaxOutputBytes,
            LastSessionId: onDisk?.LastSessionId);
    }

    public string? GetApiKey(string providerName) =>
        ApiKeys.TryGetValue(providerName, out var key) ? key : null;

    /// <summary>
    /// True if <paramref name="providerName"/>'s key came from an environment variable rather
    /// than config.json — an env var always wins over the file (Load's own precedence, above),
    /// so a Settings UI editing config.json should say so rather than implying the edit will
    /// take effect when it silently won't.
    /// </summary>
    public static bool IsSetByEnvironmentVariable(string providerName) =>
        IsSetByEnvironmentVariable(providerName, GetEnvironmentVariable);

    /// <summary>
    /// The same decision against a supplied environment. Tests pass their own lookup here, so
    /// checking the precedence rules never means clearing and restoring real variables — which on
    /// Windows are the user's own registry entries, and stay deleted if a test run is interrupted.
    /// </summary>
    public static bool IsSetByEnvironmentVariable(string providerName, Func<string, string?> readVariable) =>
        EnvVarNames.TryGetValue(providerName, out var envVar) &&
        (!string.IsNullOrEmpty(readVariable(envVar))
            || (providerName == "gemini" && !string.IsNullOrEmpty(readVariable("GOOGLE_API_KEY"))));

    /// <summary>
    /// Reads an environment variable the way a value just saved by ConfigEndpoints.cs/
    /// ApiKeysWindow's Windows path needs to be observed: process-scope first (so a real value the
    /// user's own shell/session/CI exported before launching Litos always wins), then — Windows
    /// only — falling back to EnvironmentVariableTarget.User. That fallback is not a snapshot the
    /// way the parameterless overload is: .NET reads it live from the registry on every call, in
    /// any process, regardless of when that process started. Without it, a key saved via
    /// SetEnvironmentVariable(..., EnvironmentVariableTarget.User) — which persists to the registry
    /// correctly — stayed invisible to every already-running process, including a freshly spawned
    /// Litos.VsCodeHost.exe child of a VS Code "Reload Window", which restarts the extension host
    /// but not the underlying OS process whose environment block was captured at VS Code's own
    /// launch. That forced a full VS Code quit-and-relaunch (not just a reload) for a newly saved
    /// key to ever take effect. EnvironmentVariableTarget.User throws
    /// PlatformNotSupportedException on non-Windows, hence the OperatingSystem.IsWindows() guard —
    /// non-Windows platforms have no such fallback to make and don't need one, since SaveKeys
    /// writes config.json there instead, which LoadFromDisk already re-reads fresh every call.
    /// </summary>
    private static string? GetEnvironmentVariable(string name) =>
        Environment.GetEnvironmentVariable(name)
        ?? (OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null);

    /// <summary>
    /// Writes this config, except LastSessionId, which is kept as it is on disk: only
    /// SaveLastSessionId changes it. Every face saves the snapshot it loaded at its own startup
    /// (Litos.VsCodeHost does on each model switch), so writing this instance's LastSessionId would
    /// put back whatever session the Gui had open back then, and the Gui's next start would reopen
    /// an old session.
    /// </summary>
    public void Save() => Write(this with { LastSessionId = LoadFromDisk()?.LastSessionId });

    /// <summary>
    /// Records <paramref name="sessionId"/> as LastSessionId and changes nothing else in the file,
    /// so it never overwrites a provider/model another face saved since this process started. An
    /// unreadable config.json is left alone rather than replaced by one holding only this field.
    /// </summary>
    public static void SaveLastSessionId(string sessionId)
    {
        var onDisk = LoadFromDisk();
        if (onDisk is null && File.Exists(ConfigFilePath))
            return;

        var config = onDisk ?? new LitosConfig(DefaultProvider: "anthropic", DefaultModel: null, LastWorkingDirectory: null, ApiKeys: new Dictionary<string, string>());
        Write(config with { LastSessionId = sessionId });
    }

    /// <summary>
    /// Records the provider and model a face should start with next time, and changes nothing else in
    /// the file. Unlike <see cref="Save"/>, it never writes API keys: the in-memory config holds keys read
    /// from environment variables too, and Litos.Api (in Docker, keys from its .env) must not copy those
    /// into config.json on its data volume. An unreadable config.json is left alone.
    /// </summary>
    public static void SaveDefaultModel(string provider, string? model)
    {
        var onDisk = LoadFromDisk();
        if (onDisk is null && File.Exists(ConfigFilePath))
            return;

        var config = onDisk ?? new LitosConfig(DefaultProvider: provider, DefaultModel: null, LastWorkingDirectory: null, ApiKeys: new Dictionary<string, string>());
        Write(config with { DefaultProvider = provider, DefaultModel = string.IsNullOrEmpty(model) ? null : model });
    }

    private static void Write(LitosConfig config)
    {
        var directory = Path.GetDirectoryName(ConfigFilePath)!;
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(ConfigFilePath, json);
    }

    private static LitosConfig? LoadFromDisk()
    {
        if (!File.Exists(ConfigFilePath))
            return null;

        try
        {
            var json = File.ReadAllText(ConfigFilePath);
            return JsonSerializer.Deserialize<LitosConfig>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
