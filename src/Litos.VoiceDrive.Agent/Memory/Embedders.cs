using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Litos.VoiceDrive.Agent.Memory;

/// <summary>Turns text into a vector for search by meaning. <see cref="Model"/> names the vectors, so ones from another model are never compared.</summary>
public interface IEmbedder
{
    string Model { get; }
    Task<float[]?> EmbedAsync(string text, CancellationToken ct);
}

/// <summary>
/// Embeddings from the provider's API under the user's own key (§4.4: recommended over an on-phone model). Gemini's
/// own API, or OpenAI's embeddings endpoint, which OpenRouter also offers.
/// </summary>
public static class Embedders
{
    public const string GeminiModel = "gemini-embedding-001";
    public const string OpenAIModel = "text-embedding-3-small";
    public const string OpenRouterModel = "openai/text-embedding-3-small";

    /// <summary>The embedder for the first key that has one (Gemini, then OpenAI, then OpenRouter), or null: keyword search only.</summary>
    public static IEmbedder? For(Func<string, string?> key, HttpMessageHandler? handler = null)
    {
        if (key(Agent.ChatProviders.Gemini) is { } gemini) return new GeminiEmbedder(gemini, handler);
        if (key(Agent.ChatProviders.OpenAI) is { } openai) return new OpenAiEmbedder("https://api.openai.com/v1/", openai, OpenAIModel, handler);
        if (key(Agent.ChatProviders.OpenRouter) is { } openrouter) return new OpenAiEmbedder("https://openrouter.ai/api/v1/", openrouter, OpenRouterModel, handler);
        return null;
    }

    /// <summary>Long texts are cut: a memory is a sentence or two, and a search a few words.</summary>
    internal static string Cut(string text) => text.Length <= 8000 ? text : text[..8000];
}

public sealed class GeminiEmbedder(string key, HttpMessageHandler? handler = null) : IEmbedder
{
    readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(20) };

    public string Model => Embedders.GeminiModel + "@768";

    public async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = Embedders.Cut(text) }) },
            ["outputDimensionality"] = 768,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Embedders.GeminiModel}:embedContent")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("x-goog-api-key", key);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("embedding", out var e) && e.TryGetProperty("values", out var values)
            ? [.. values.EnumerateArray().Select(v => v.GetSingle())]
            : null;
    }
}

public sealed class OpenAiEmbedder(string baseUrl, string key, string model, HttpMessageHandler? handler = null) : IEmbedder
{
    readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(20) };

    public string Model => model;

    public async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "embeddings")
        {
            Content = JsonContent.Create(new JsonObject { ["model"] = model, ["input"] = Embedders.Cut(text) }),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0 && data[0].TryGetProperty("embedding", out var e)
            ? [.. e.EnumerateArray().Select(v => v.GetSingle())]
            : null;
    }
}
