using global::Anthropic.SDK;
using global::GenerativeAI;
using global::OpenAI;
using Litos.Agent.Providers;
using Litos.Providers.Anthropic;
using Litos.Providers.Gemini;
using Litos.Providers.OpenAI;
using Litos.Providers.OpenRouter;

namespace Litos.VoiceDrive.Agent;

/// <summary>Which text model Litos uses on the phone, under which provider's key (§4.7). Empty model: the automatic default.</summary>
public sealed record LitosModel(string Provider, string Model);

/// <summary>
/// The text-model providers Litos can use on the phone, each with the user's own key: the same provider classes the PC
/// uses (Litos.Host), built directly rather than through dependency injection.
/// </summary>
public static class ChatProviders
{
    public const string Gemini = "gemini";
    public const string OpenRouter = "openrouter";
    public const string Anthropic = "anthropic";
    public const string OpenAI = "openai";

    /// <summary>In the order a provider is chosen when the user hasn't: the first one with a key.</summary>
    public static readonly IReadOnlyList<string> All = [Gemini, OpenRouter, Anthropic, OpenAI];

    public static string Name(string provider) => provider switch
    {
        Gemini => "Gemini",
        OpenRouter => "OpenRouter",
        Anthropic => "Anthropic",
        OpenAI => "OpenAI",
        _ => provider,
    };

    static readonly Lazy<OpenRouterModelCatalog> Catalog = new(() => new OpenRouterModelCatalog(new HttpClient { BaseAddress = new Uri("https://openrouter.ai/api/v1/") }));

    public static IChatProvider Create(string provider, string key) => provider switch
    {
        Gemini => new GeminiChatProvider(new GoogleAi(key), Catalog.Value),
        Anthropic => new AnthropicChatProvider(new AnthropicClient(new APIAuthentication(key)), Catalog.Value),
        OpenAI => new OpenAiChatProvider(new OpenAIClient(key), Catalog.Value),
        OpenRouter => new OpenRouterChatProvider(OpenRouterHttp(key)),
        _ => throw new ArgumentException($"Unknown provider {provider}.", nameof(provider)),
    };

    static HttpClient OpenRouterHttp(string key)
    {
        var client = new HttpClient { BaseAddress = new Uri("https://openrouter.ai/api/v1/"), Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    /// <summary>
    /// A fast, cheap model with tool use, from the provider's own list: the automatic default (§4.7). The model names
    /// change often, so this goes by family words in what the provider lists today rather than fixed ids.
    /// </summary>
    public static string? PickDefault(string provider, IReadOnlyList<ModelInfo> models)
    {
        string[] prefer = provider switch
        {
            Gemini => ["flash-lite", "flash"],
            Anthropic => ["haiku", "sonnet"],
            OpenAI => ["mini", "gpt"],
            _ => ["google/gemini", "anthropic/claude-haiku", "deepseek", "openai/gpt"],
        };
        string[] avoid = ["image", "audio", "tts", "live", "embed", "vision-only", "realtime", "transcribe", "preview-tts", "search"];
        var usable = models.Where(m => !avoid.Any(a => m.Id.Contains(a, StringComparison.OrdinalIgnoreCase))).ToList();
        if (provider == OpenRouter)
            usable = [.. usable.Where(m => m.Id.Contains("flash", StringComparison.OrdinalIgnoreCase) || m.Id.Contains("haiku", StringComparison.OrdinalIgnoreCase)
                || m.Id.Contains("deepseek", StringComparison.OrdinalIgnoreCase) || m.Id.Contains("mini", StringComparison.OrdinalIgnoreCase))];
        foreach (var word in prefer)
        {
            // Newest first: providers list ids with versions, so the highest-sorting one is usually the newest.
            var match = usable.Where(m => m.Id.Contains(word, StringComparison.OrdinalIgnoreCase)).OrderByDescending(m => m.Id, StringComparer.Ordinal).FirstOrDefault();
            if (match is not null) return match.Id;
        }
        return usable.FirstOrDefault(m => m.IsDefault)?.Id ?? usable.FirstOrDefault()?.Id;
    }
}
