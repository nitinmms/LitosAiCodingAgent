using System.Net.Http.Headers;
using System.Text.Json;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>A speech-to-speech model a provider offers, for the live mode's model list.</summary>
public sealed record RealtimeModelInfo(string Id, string Name);

/// <summary>
/// Lists the speech-to-speech models a key can use, so the app's model list isn't fixed in code: OpenRouter's realtime
/// catalogue (audio in and audio out; its speech-to-text and text-to-speech entries are left out), and Gemini's models
/// that serve the Live API (<c>bidiGenerateContent</c>; the transcribe, translate and robotics variants are left out
/// because they don't hold a conversation).
/// </summary>
public static class RealtimeModelCatalog
{
    public const string OpenRouterModelsUrl = "https://openrouter.ai/api/alpha/realtime/models";
    public const string GeminiModelsUrl = "https://generativelanguage.googleapis.com/v1beta/models";

    static readonly string[] GeminiNotConversational = ["transcribe", "translate", "robotics"];

    /// <summary>The models for <paramref name="provider"/>, sorted by name. Throws <see cref="HttpRequestException"/> on a refusal (message without the key).</summary>
    public static Task<IReadOnlyList<RealtimeModelInfo>> ListAsync(HttpClient http, RealtimeProvider provider, string apiKey, CancellationToken ct) =>
        provider == RealtimeProvider.Gemini ? ListGeminiAsync(http, apiKey, ct) : ListOpenRouterAsync(http, apiKey, ct);

    static async Task<IReadOnlyList<RealtimeModelInfo>> ListOpenRouterAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, OpenRouterModelsUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var doc = await GetJsonAsync(http, request, "OpenRouter", ct);
        return ParseOpenRouter(doc.RootElement);
    }

    static async Task<IReadOnlyList<RealtimeModelInfo>> ListGeminiAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        var models = new List<RealtimeModelInfo>();
        string? page = null;
        do
        {
            var url = GeminiModelsUrl + "?pageSize=1000" + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("x-goog-api-key", apiKey);
            using var doc = await GetJsonAsync(http, request, "Gemini", ct);
            models.AddRange(ParseGemini(doc.RootElement));
            page = doc.RootElement.TryGetProperty("nextPageToken", out var next) && next.ValueKind == JsonValueKind.String && next.GetString() is { Length: > 0 } token
                ? token : null;
        } while (page is not null);
        return [.. models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
    }

    static async Task<JsonDocument> GetJsonAsync(HttpClient http, HttpRequestMessage request, string provider, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{provider} refused the model list: HTTP {(int)response.StatusCode} {response.StatusCode}.", null, response.StatusCode);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(body, cancellationToken: ct);
    }

    /// <summary>OpenRouter's <c>{"data":[{id, name, input_modalities:[{type}], output_modalities:[{type}]}]}</c>.</summary>
    public static IReadOnlyList<RealtimeModelInfo> ParseOpenRouter(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        return [.. data.EnumerateArray()
            .Where(m => Has(m, "input_modalities", "audio") && Has(m, "output_modalities", "audio"))
            .Select(m => new RealtimeModelInfo(Str(m, "id") ?? "", Str(m, "name") ?? Str(m, "id") ?? ""))
            .Where(m => m.Id.Length > 0)
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];

        static bool Has(JsonElement model, string property, string type) =>
            model.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            && list.EnumerateArray().Any(e => (e.ValueKind == JsonValueKind.Object ? Str(e, "type") : e.ValueKind == JsonValueKind.String ? e.GetString() : null) == type);
    }

    /// <summary>One page of Gemini's <c>{"models":[{name:"models/…", displayName, supportedGenerationMethods}]}</c>.</summary>
    public static IEnumerable<RealtimeModelInfo> ParseGemini(JsonElement root)
    {
        if (!root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) yield break;
        foreach (var m in models.EnumerateArray())
        {
            var id = Str(m, "name") is { } name && name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : Str(m, "name");
            if (string.IsNullOrEmpty(id) || GeminiNotConversational.Any(word => id.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
            if (!m.TryGetProperty("supportedGenerationMethods", out var methods) || methods.ValueKind != JsonValueKind.Array
                || !methods.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "bidiGenerateContent")) continue;
            yield return new RealtimeModelInfo(id, Str(m, "displayName") is { Length: > 0 } display ? display : id);
        }
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
