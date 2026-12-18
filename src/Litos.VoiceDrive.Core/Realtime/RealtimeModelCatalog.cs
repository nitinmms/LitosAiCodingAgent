using System.Net.Http.Headers;
using System.Text.Json;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>A model a provider offers, for the app's model lists, with its price as the provider's API states it (null if it doesn't).</summary>
public sealed record RealtimeModelInfo(string Id, string Name, RealtimePrice? Price = null)
{
    /// <summary>The name with the price, for a dropdown.</summary>
    public string Label => Name + " · " + (Price?.Label ?? "price not given by the API");
}

/// <summary>
/// A price as OpenRouter's API states it (docs/ReadMe_VoiceDrive_S2S.md): by session time (per hour, or with the unit not
/// stated), or by audio tokens in and out (USD per million), plus Google Search per query where offered.
/// </summary>
public sealed record RealtimePrice(decimal? PerHour = null, decimal? PerTimeUnit = null, decimal? AudioInPerMillion = null, decimal? AudioOutPerMillion = null, decimal? SearchEach = null)
{
    public string Label
    {
        get
        {
            if (PerHour is { } hourly) return $"${hourly:0.##}/hour";
            if (PerTimeUnit is { } unit) return $"${unit:0.###} per unit of session time (unit not stated)";
            var parts = new List<string>();
            if (AudioInPerMillion is { } inPrice) parts.Add($"audio in ${inPrice:0.##}/M");
            if (AudioOutPerMillion is { } outPrice) parts.Add($"out ${outPrice:0.##}/M");
            if (SearchEach is { } search) parts.Add($"search ${search:0.###} each");
            return parts.Count == 0 ? "price not given by the API" : string.Join(", ", parts);
        }
    }
}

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
        return await WithPricesAsync(http, ParseOpenRouter(doc.RootElement), id => id, ct);
    }

    public const string OpenRouterEndpointsUrl = "https://openrouter.ai/api/v1/models/{0}/endpoints";

    /// <summary>
    /// A model's price from OpenRouter's endpoints API (public). Null if OpenRouter doesn't carry the model or the call
    /// fails. Time-priced models state their unit only in the description ("billed per hour/minute of session time").
    /// </summary>
    public static async Task<RealtimePrice?> GetOpenRouterPriceAsync(HttpClient http, string openRouterModelId, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, string.Format(OpenRouterEndpointsUrl, openRouterModelId));
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return ParsePrice(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The first endpoint's price from <c>{"data":{"description", "endpoints":[{"pricing":{…}}]}}</c>.</summary>
    public static RealtimePrice? ParsePrice(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("endpoints", out var endpoints)
            || endpoints.ValueKind != JsonValueKind.Array || endpoints.GetArrayLength() == 0
            || !endpoints[0].TryGetProperty("pricing", out var pricing)) return null;
        var description = Str(data, "description") ?? "";
        var audioIn = Number(pricing, "audio");
        var audioOut = Number(pricing, "audio_output");
        var search = Number(pricing, "web_search");
        if (audioIn is null && audioOut is null && Number(pricing, "prompt") is { } prompt && prompt >= 0.001m && (Number(pricing, "completion") ?? 0) == 0)
        {
            // Billed by session time.
            if (description.Contains("per hour", StringComparison.OrdinalIgnoreCase)) return new RealtimePrice(PerHour: prompt);
            if (description.Contains("per minute", StringComparison.OrdinalIgnoreCase)) return new RealtimePrice(PerHour: prompt * 60);
            return new RealtimePrice(PerTimeUnit: prompt);
        }
        if (audioIn is null && audioOut is null) return null;
        return new RealtimePrice(AudioInPerMillion: audioIn * 1_000_000, AudioOutPerMillion: audioOut * 1_000_000, SearchEach: search);
    }

    /// <summary>Adds prices to a list, a few lookups at a time; a model whose price can't be found keeps none.</summary>
    static async Task<IReadOnlyList<RealtimeModelInfo>> WithPricesAsync(HttpClient http, IReadOnlyList<RealtimeModelInfo> models, Func<string, string> openRouterId, CancellationToken ct)
    {
        using var few = new SemaphoreSlim(4);
        var priced = await Task.WhenAll(models.Select(async m =>
        {
            await few.WaitAsync(ct);
            try
            {
                return m with { Price = await GetOpenRouterPriceAsync(http, openRouterId(m.Id), ct) };
            }
            finally
            {
                few.Release();
            }
        }));
        return priced;
    }

    static decimal? Number(JsonElement e, string name) =>
        Str(e, name) is { } text && decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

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
        // Google's model list has no prices; OpenRouter's entry for the same Google model gives Google AI Studio's price.
        return await WithPricesAsync(http, [.. models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)], id => "google/" + id, ct);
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

    public const string OpenRouterChatModelsUrl = "https://openrouter.ai/api/v1/models";

    /// <summary>
    /// Models OpenRouter can transcribe the driver's words with: chat models that take audio in and give text out
    /// (the public model list; no key needed), cheapest audio first, each named with its audio price.
    /// </summary>
    public static async Task<IReadOnlyList<RealtimeModelInfo>> ListTranscriptionModelsAsync(HttpClient http, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, OpenRouterChatModelsUrl);
        using var doc = await GetJsonAsync(http, request, "OpenRouter", ct);
        return ParseTranscriptionModels(doc.RootElement);
    }

    /// <summary>OpenRouter's <c>{"data":[{id, name, architecture:{input_modalities, output_modalities}, pricing:{audio, prompt}}]}</c>.</summary>
    public static IReadOnlyList<RealtimeModelInfo> ParseTranscriptionModels(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        var models = new List<(RealtimeModelInfo Info, decimal Price)>();
        foreach (var m in data.EnumerateArray())
        {
            if (Str(m, "id") is not { Length: > 0 } id || id.EndsWith(":batch", StringComparison.Ordinal)) continue; // batch can't answer in time
            if (!m.TryGetProperty("architecture", out var arch) || !Lists(arch, "input_modalities", "audio") || !Lists(arch, "output_modalities", "text")) continue;
            var perToken = m.TryGetProperty("pricing", out var pricing) ? Price(pricing, "audio") ?? Price(pricing, "prompt") : null;
            var price = perToken is { } p ? new RealtimePrice(AudioInPerMillion: p * 1_000_000) : null;
            models.Add((new RealtimeModelInfo(id, Str(m, "name") ?? id, price), perToken ?? decimal.MaxValue));
        }
        return [.. models.OrderBy(m => m.Price).ThenBy(m => m.Info.Name, StringComparer.OrdinalIgnoreCase).Select(m => m.Info)];

        static bool Lists(JsonElement e, string property, string value) =>
            e.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            && list.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == value);

        static decimal? Price(JsonElement pricing, string name) =>
            Str(pricing, name) is { } text && decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var price) && price > 0 ? price : null;
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
