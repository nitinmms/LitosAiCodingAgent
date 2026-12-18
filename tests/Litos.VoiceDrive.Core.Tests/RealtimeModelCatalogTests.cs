using System.Net;
using System.Text;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>The live mode's model lists, from responses shaped as OpenRouter and Google sent them on 2026-12-18.</summary>
public sealed class RealtimeModelCatalogTests
{
    const string OpenRouterList = """
        {"data":[
          {"id":"fish-audio/realtime-1-mini","name":"Fish Audio: Realtime-1 Mini","input_modalities":[{"type":"audio"},{"type":"text"}],"output_modalities":[{"type":"audio"},{"type":"text"}]},
          {"id":"inworld-ai/inworld-stt-1","name":"Inworld AI: Inworld STT-1","input_modalities":[{"type":"audio"}],"output_modalities":[{"type":"transcription"}]},
          {"id":"inworld-ai/inworld-tts-2","name":"Inworld AI: Inworld TTS-2","input_modalities":[{"type":"text"}],"output_modalities":[{"type":"audio"}]},
          {"id":"google/gemini-3.8-live","name":"Google: Gemini 3.8 Live","input_modalities":[{"type":"audio"},{"type":"video"}],"output_modalities":[{"type":"audio"},{"type":"text"}]}
        ]}
        """;

    [Fact]
    public async Task OpenRouter_KeepsOnlySpeechToSpeechModels_AndSendsTheKeyAsBearer()
    {
        var http = new FakeHttp(url => url.Contains("/endpoints") ? Endpoints(url) : OpenRouterList);
        var models = await RealtimeModelCatalog.ListAsync(new HttpClient(http), RealtimeProvider.OpenRouter, "sk-or", CancellationToken.None);

        Assert.Equal(["fish-audio/realtime-1-mini", "google/gemini-3.8-live"], models.Select(m => m.Id));
        Assert.Equal("Fish Audio: Realtime-1 Mini", models[0].Name);
        var request = Assert.Single(http.Requests, r => !r.Url.Contains("/endpoints"));
        Assert.Equal(RealtimeModelCatalog.OpenRouterModelsUrl, request.Url);
        Assert.Equal("Bearer sk-or", request.Authorization);
        Assert.All(http.Requests.Where(r => r.Url.Contains("/endpoints")), r => Assert.Null(r.Authorization)); // prices are public: no key sent

        // Each model carries the price OpenRouter's API states for it.
        Assert.Equal(1.2m, models[0].Price!.PerHour);
        Assert.Equal("Fish Audio: Realtime-1 Mini · $1.2/hour", models[0].Label);
        Assert.Equal(0.014m, models[1].Price!.SearchEach);
        Assert.Equal(3m, models[1].Price!.AudioInPerMillion);
    }

    /// <summary>The endpoints API, as it answered for Fish (time-priced) and Gemini 3.8 Live (token-priced); 404 for anything else.</summary>
    static string Endpoints(string url) => url switch
    {
        _ when url.Contains("fish-audio/realtime-1-mini") => FishEndpoints,
        _ when url.Contains("google/gemini-3.8-live") => GeminiEndpoints,
        _ => throw new NotFound(),
    };

    const string FishEndpoints = """
        {"data":{"id":"fish-audio/realtime-1-mini","description":"Realtime voice model, billed per hour of session time.",
          "endpoints":[{"pricing":{"prompt":"1.2","completion":"0"}}]}}
        """;

    const string GeminiEndpoints = """
        {"data":{"id":"google/gemini-3.8-live","description":"Gemini's live model.",
          "endpoints":[{"pricing":{"prompt":"0.0000005","completion":"0.000002","audio":"0.000003","audio_output":"0.000012","web_search":"0.014"}}]}}
        """;

    [Fact]
    public async Task Gemini_IsPricedFromOpenRouter_AndAModelOpenRouterDoesntCarryHasNoPrice()
    {
        var http = new FakeHttp(url => url.Contains("/endpoints") ? Endpoints(url)
            : """{"models":[{"name":"models/gemini-3.8-live","displayName":"Gemini 3.8 Live","supportedGenerationMethods":["bidiGenerateContent"]},{"name":"models/gemini-4-live","displayName":"Gemini 4 Live","supportedGenerationMethods":["bidiGenerateContent"]}]}""");
        var models = await RealtimeModelCatalog.ListAsync(new HttpClient(http), RealtimeProvider.Gemini, "g-key", CancellationToken.None);

        Assert.Equal(12m, models[0].Price!.AudioOutPerMillion);
        Assert.Null(models[1].Price);
        Assert.Equal("Gemini 4 Live · price not given by the API", models[1].Label);
        Assert.All(http.Requests.Where(r => r.Url.Contains("openrouter.ai")), r => Assert.Null(r.GoogKey)); // the Google key stays with Google
    }

    [Theory]
    [InlineData("billed per hour of session time", "1.2", 1.2, null)]
    [InlineData("Billed per minute of session time", "0.05", 3.0, null)]
    [InlineData("A duplex voice model", "0.09", null, 0.09)]
    public void ParsePrice_TimePriced_TakesTheUnitFromTheDescription(string description, string prompt, double? perHour, double? perUnit)
    {
        var price = Parse($$$"""{"data":{"description":"{{{description}}}","endpoints":[{"pricing":{"prompt":"{{{prompt}}}","completion":"0"}}]}}""");
        Assert.Equal((decimal?)perHour, price!.PerHour);
        Assert.Equal((decimal?)perUnit, price.PerTimeUnit);
        Assert.Null(price.AudioInPerMillion);
    }

    [Fact]
    public void ParsePrice_TokenPriced_IsPerMillion()
    {
        var price = Parse(GeminiEndpoints)!;
        Assert.Null(price.PerHour);
        Assert.Equal(3m, price.AudioInPerMillion);
        Assert.Equal(12m, price.AudioOutPerMillion);
        Assert.Equal("audio in $3/M, out $12/M, search $0.014 each", price.Label);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":{"endpoints":[]}}""")]
    [InlineData("""{"data":{"endpoints":[{"pricing":{"prompt":"0","completion":"0"}}]}}""")]
    [InlineData("[]")]
    public void ParsePrice_NothingStated_IsNull(string json) => Assert.Null(Parse(json));

    [Fact]
    public async Task GetOpenRouterPrice_UnknownModelOrFailure_IsNull()
    {
        Assert.Null(await RealtimeModelCatalog.GetOpenRouterPriceAsync(new HttpClient(new FakeHttp(_ => "{}", HttpStatusCode.NotFound)), "google/gemini-4-live", CancellationToken.None));
        Assert.Null(await RealtimeModelCatalog.GetOpenRouterPriceAsync(new HttpClient(new FakeHttp(_ => "not json")), "x/y", CancellationToken.None));
    }

    static RealtimePrice? Parse(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return RealtimeModelCatalog.ParsePrice(doc.RootElement);
    }

    [Fact]
    public async Task Gemini_KeepsLiveModels_LeavesOutTranscribeAndTranslate_AndFollowsPages()
    {
        var http = new FakeHttp(url => url.Contains("/endpoints") ? throw new NotFound() : url.Contains("pageToken=p2")
            ? """{"models":[{"name":"models/gemini-4-live","displayName":"Gemini 4 Live","supportedGenerationMethods":["bidiGenerateContent"]}]}"""
            : """
              {"models":[
                {"name":"models/gemini-3.8-live","displayName":"Gemini 3.8 Live","supportedGenerationMethods":["bidiGenerateContent","countTokens"]},
                {"name":"models/gemini-3.1-flash-lite","displayName":"Gemini 3.1 Flash-Lite","supportedGenerationMethods":["generateContent"]},
                {"name":"models/gemini-3.8-live-transcribe","displayName":"Transcribe","supportedGenerationMethods":["bidiGenerateContent"]},
                {"name":"models/gemini-live-translate","supportedGenerationMethods":["bidiGenerateContent"]}
              ],"nextPageToken":"p2"}
              """);
        var models = await RealtimeModelCatalog.ListAsync(new HttpClient(http), RealtimeProvider.Gemini, "g-key", CancellationToken.None);

        Assert.Equal(["gemini-3.8-live", "gemini-4-live"], models.Select(m => m.Id));
        Assert.Equal("Gemini 3.8 Live", models[0].Name);
        var google = http.Requests.Where(r => r.Url.StartsWith(RealtimeModelCatalog.GeminiModelsUrl)).ToList();
        Assert.Equal(2, google.Count);
        Assert.All(google, r => Assert.Equal("g-key", r.GoogKey));
        Assert.All(http.Requests, r => Assert.DoesNotContain("g-key", r.Url)); // the key never goes in the URL
        Assert.All(models, m => Assert.Null(m.Price));
    }

    [Fact]
    public async Task ARefusedKey_ThrowsWithoutTheKeyInTheMessage()
    {
        var http = new FakeHttp(_ => "{}", HttpStatusCode.Unauthorized);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            RealtimeModelCatalog.ListAsync(new HttpClient(http), RealtimeProvider.OpenRouter, "sk-secret", CancellationToken.None));
        Assert.Contains("401", ex.Message);
        Assert.DoesNotContain("sk-secret", ex.Message);
    }

    sealed record SeenRequest(string Url, string? Authorization, string? GoogKey);

    sealed class FakeHttp(Func<string, string> body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(new SeenRequest(url, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("x-goog-api-key", out var v) ? v.Single() : null));
            try
            {
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body(url), Encoding.UTF8, "application/json") });
            }
            catch (NotFound)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            }
        }
    }

    /// <summary>Thrown by a fake body to answer 404.</summary>
    sealed class NotFound : Exception;
}
