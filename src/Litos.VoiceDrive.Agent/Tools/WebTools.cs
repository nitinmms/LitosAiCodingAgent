using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Litos.Agent.Tools;
using Litos.VoiceDrive.Agent.Reading;

namespace Litos.VoiceDrive.Agent.Tools;

/// <summary>
/// web_search on the phone (§4.7): Tavily when the user gave a key; otherwise Google Search through the Gemini key, or
/// OpenRouter's web search through the OpenRouter key. Whichever answers, the result is text with its sources.
/// </summary>
public sealed class WebSearchTool(Func<string, string?> key, Func<string?> openRouterModel, HttpMessageHandler? handler = null) : PhoneTool("web_search",
    "Search the web for current events, facts, prices, opening times, news, or anything you aren't sure of. Returns results with their sources.",
    new
    {
        type = "object",
        properties = new { query = new { type = "string", description = "The search, in a few words." } },
        required = new[] { "query" },
    })
{
    public const string Tavily = "tavily";

    /// <summary>The Gemini model that does Google-grounded search (the "latest" alias Google keeps current).</summary>
    public const string GeminiSearchModel = "gemini-flash-latest";

    readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(45) };

    /// <summary>Whether any search backend has a key.</summary>
    public static bool Available(Func<string, string?> key) =>
        key(Tavily) is not null || key(Agent.ChatProviders.Gemini) is not null || key(Agent.ChatProviders.OpenRouter) is not null;

    protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        var query = args.Required("query");
        try
        {
            if (key(Tavily) is { } tavily) return ToolResult.Ok(await TavilyAsync(tavily, query, ct));
            if (key(Agent.ChatProviders.Gemini) is { } gemini) return ToolResult.Ok(await GeminiAsync(gemini, query, ct));
            if (key(Agent.ChatProviders.OpenRouter) is { } openrouter) return ToolResult.Ok(await OpenRouterAsync(openrouter, query, ct));
            return ToolResult.Error("Web search needs a Tavily, Gemini or OpenRouter key in Settings.");
        }
        catch (HttpRequestException ex)
        {
            return ToolResult.Error($"Web search failed ({ex.StatusCode?.ToString() ?? ex.Message}). Say you couldn't check.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Error("Web search didn't answer in time. Say you couldn't check.");
        }
    }

    async Task<string> TavilyAsync(string apiKey, string query, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("https://api.tavily.com/search", new { api_key = apiKey, query, max_results = 5 }, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0) return "No results found.";
        return Untrusted.Wrap("web search", string.Join("\n\n", results.EnumerateArray().Select(r =>
            $"{Str(r, "title")} — {Str(r, "url")}\n{Str(r, "content")}")));
    }

    async Task<string> GeminiAsync(string apiKey, string query, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = SearchPrompt(query) }) }),
            ["tools"] = new JsonArray(new JsonObject { ["google_search"] = new JsonObject() }),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{GeminiSearchModel}:generateContent") { Content = JsonContent.Create(body) };
        request.Headers.Add("x-goog-api-key", apiKey);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var candidate = doc.RootElement.GetProperty("candidates")[0];
        var text = new StringBuilder();
        if (candidate.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
            foreach (var part in parts.EnumerateArray())
                if (part.TryGetProperty("text", out var t)) text.Append(t.GetString());
        var sources = new List<string>();
        if (candidate.TryGetProperty("groundingMetadata", out var grounding) && grounding.TryGetProperty("groundingChunks", out var chunks))
            foreach (var chunk in chunks.EnumerateArray())
                if (chunk.TryGetProperty("web", out var web)) sources.Add($"{Str(web, "title")} — {Str(web, "uri")}");
        return Untrusted.Wrap("web search", text.ToString().Trim() + (sources.Count > 0 ? "\n\nSources:\n" + string.Join("\n", sources.Distinct().Take(6)) : ""));
    }

    async Task<string> OpenRouterAsync(string apiKey, string query, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = openRouterModel() ?? "openrouter/auto",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = SearchPrompt(query) }),
            ["plugins"] = new JsonArray(new JsonObject { ["id"] = "web", ["max_results"] = 5 }),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var message = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
        var text = Str(message, "content");
        var sources = new List<string>();
        if (message.TryGetProperty("annotations", out var annotations))
            foreach (var a in annotations.EnumerateArray())
                if (a.TryGetProperty("url_citation", out var c)) sources.Add($"{Str(c, "title")} — {Str(c, "url")}");
        return Untrusted.Wrap("web search", text.Trim() + (sources.Count > 0 ? "\n\nSources:\n" + string.Join("\n", sources.Distinct().Take(6)) : ""));
    }

    static string SearchPrompt(string query) =>
        $"Search the web and answer briefly with the facts found, giving names, dates and numbers exactly, and say if sources disagree: {query}";

    static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>read_web_page: a page's article text, from the public web only.</summary>
public sealed class ReadWebPageTool(WebPageReader reader) : PhoneTool("read_web_page",
    "Read a web page's text (an article, a recipe, a product page) by its address, from search results or the user.",
    new { type = "object", properties = new { url = new { type = "string" } }, required = new[] { "url" } })
{
    const int MaxText = 20_000;

    protected override async Task<ToolResult> RunAsync(Args args, CancellationToken ct)
    {
        if (!Uri.TryCreate(args.Required("url"), UriKind.Absolute, out var url)) throw new ToolProblem("That isn't a web address.");
        try
        {
            var page = await reader.ReadPageAsync(url, ct);
            var text = page.Length <= MaxText ? page : page[..MaxText] + "\n(The rest of the page is left out.)";
            return ToolResult.Ok(Untrusted.Wrap(url.Host, text));
        }
        catch (ReadProblem problem)
        {
            return ToolResult.Error(problem.Message);
        }
    }
}
