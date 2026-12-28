using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Litos.VoiceDrive.Agent.Making;

/// <summary>
/// Pictures drawn by the user's own AI provider (§4.6): Gemini's image model, OpenAI's, or one through OpenRouter.
/// Anthropic draws no pictures. The provider Litos already uses is tried first; nothing is sent anywhere else.
/// </summary>
public sealed class ImageGenerator(Func<string, string?> key, Func<string?> preferred, HttpMessageHandler? handler = null)
{
    public const string GeminiModel = "gemini-2.5-flash-image", OpenAiModel = "gpt-image-1", OpenRouterModel = "google/gemini-2.5-flash-image";

    readonly HttpClient _http = new(handler ?? new HttpClientHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(120) };

    public static readonly string[] Providers = [ChatProviders.Gemini, ChatProviders.OpenAI, ChatProviders.OpenRouter];

    public bool Available => Providers.Any(p => key(p) is not null);

    /// <summary>The picture's bytes (PNG or JPEG) for the prompt.</summary>
    public async Task<byte[]> DrawAsync(string prompt, CancellationToken ct)
    {
        var order = Providers.Where(p => key(p) is not null).OrderBy(p => p == preferred() ? 0 : 1).ToList();
        if (order.Count == 0) throw new MakeProblem("Pictures need a Gemini, OpenAI or OpenRouter key in Settings.");
        var problems = new List<string>();
        foreach (var provider in order)
        {
            try
            {
                return provider switch
                {
                    ChatProviders.Gemini => await GeminiAsync(prompt, key(provider)!, ct),
                    ChatProviders.OpenAI => await OpenAiAsync(prompt, key(provider)!, ct),
                    _ => await OpenRouterAsync(prompt, key(provider)!, ct),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                problems.Add($"{ChatProviders.Name(provider)}: {ex.Message}");
            }
        }
        throw new MakeProblem("The picture couldn't be drawn. " + string.Join("; ", problems));
    }

    async Task<byte[]> GeminiAsync(string prompt, string apiKey, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt }) }),
            ["generationConfig"] = new JsonObject { ["responseModalities"] = new JsonArray("TEXT", "IMAGE") },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{GeminiModel}:generateContent")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", apiKey);
        var json = await SendAsync(request, ct);
        foreach (var candidate in json["candidates"]?.AsArray() ?? [])
            foreach (var part in candidate?["content"]?["parts"]?.AsArray() ?? [])
                if ((part?["inlineData"] ?? part?["inline_data"])?["data"]?.GetValue<string>() is { } data) return Convert.FromBase64String(data);
        throw new InvalidOperationException(Refusal(json["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>()));
    }

    async Task<byte[]> OpenAiAsync(string prompt, string apiKey, CancellationToken ct)
    {
        var body = new JsonObject { ["model"] = OpenAiModel, ["prompt"] = prompt, ["size"] = "1024x1024", ["n"] = 1 };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/images/generations")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var json = await SendAsync(request, ct);
        if (json["data"]?[0]?["b64_json"]?.GetValue<string>() is { } data) return Convert.FromBase64String(data);
        throw new InvalidOperationException("OpenAI sent no picture.");
    }

    async Task<byte[]> OpenRouterAsync(string prompt, string apiKey, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = OpenRouterModel,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            ["modalities"] = new JsonArray("image", "text"),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var json = await SendAsync(request, ct);
        var message = json["choices"]?[0]?["message"];
        if (message?["images"]?[0]?["image_url"]?["url"]?.GetValue<string>() is { } url && DataUrl(url) is { } bytes) return bytes;
        throw new InvalidOperationException(Refusal(message?["content"]?.GetValue<string>()));
    }

    static string Refusal(string? said) => said is { Length: > 0 } ? "It sent words instead of a picture: " + (said.Length > 200 ? said[..200] + "…" : said) : "It sent no picture.";

    internal static byte[]? DataUrl(string url)
    {
        var comma = url.IndexOf(',');
        return url.StartsWith("data:", StringComparison.Ordinal) && comma > 0 && url[..comma].EndsWith(";base64", StringComparison.Ordinal)
            ? Convert.FromBase64String(url[(comma + 1)..])
            : null;
    }

    async Task<JsonNode> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            string? message = null;
            try { message = JsonNode.Parse(text)?["error"]?["message"]?.GetValue<string>(); } catch (JsonException) { }
            throw new InvalidOperationException($"{(int)response.StatusCode} {message ?? response.ReasonPhrase}");
        }
        return JsonNode.Parse(text) ?? throw new InvalidOperationException("An empty answer.");
    }
}
