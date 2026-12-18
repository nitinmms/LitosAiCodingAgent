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
        var http = new FakeHttp(_ => OpenRouterList);
        var models = await RealtimeModelCatalog.ListAsync(new HttpClient(http), RealtimeProvider.OpenRouter, "sk-or", CancellationToken.None);

        Assert.Equal(["fish-audio/realtime-1-mini", "google/gemini-3.8-live"], models.Select(m => m.Id));
        Assert.Equal("Fish Audio: Realtime-1 Mini", models[0].Name);
        var request = Assert.Single(http.Requests);
        Assert.Equal(RealtimeModelCatalog.OpenRouterModelsUrl, request.Url);
        Assert.Equal("Bearer sk-or", request.Authorization);
    }

    [Fact]
    public async Task Gemini_KeepsLiveModels_LeavesOutTranscribeAndTranslate_AndFollowsPages()
    {
        var http = new FakeHttp(url => url.Contains("pageToken=p2")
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
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Equal("g-key", r.GoogKey));
        Assert.All(http.Requests, r => Assert.DoesNotContain("g-key", r.Url)); // the key never goes in the URL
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
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body(url), Encoding.UTF8, "application/json") });
        }
    }
}
