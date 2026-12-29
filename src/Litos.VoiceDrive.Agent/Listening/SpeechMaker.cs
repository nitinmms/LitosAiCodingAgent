using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent.Listening;

/// <summary>A made show's hosts. Maya leads, and is who answers when the driver barges in.</summary>
public static class ShowHosts
{
    public const string Maya = "Maya", Arjun = "Arjun";

    /// <summary>Their Gemini voices; the live voice uses Maya's too, so she sounds the same when she answers.</summary>
    public const string MayaGemini = "Kore", ArjunGemini = "Puck";
    internal const string MayaOpenAi = "coral", ArjunOpenAi = "ash";
}

/// <summary>A show that couldn't be made; the message is for the driver.</summary>
public sealed class ShowProblem(string message) : Exception(message);

/// <summary>
/// Voices a script with two hosts. Gemini's voices, straight from Google or through OpenRouter, whichever key there is
/// (both hosts in one request); else OpenAI's (a request per turn). With several keys, the provider the driver talks
/// through is tried first and the others when it fails.
/// </summary>
public sealed class SpeechMaker(HttpClient http, Func<string, string?> key, Func<string?>? prefer = null, Action<string>? log = null)
{
    public const int SampleRate = 24000;
    public const string GeminiModel = "gemini-3.8-flash-tts", OpenRouterModel = "google/gemini-3.8-flash-tts", OpenAiModel = "gpt-4o-mini-tts";
    const string Google = "https://generativelanguage.googleapis.com/v1beta/";

    string _geminiModel = GeminiModel;

    public const string NoKey = "Making a show needs a Gemini, OpenRouter or OpenAI key in the app's Settings, for the hosts' voices.";

    IEnumerable<string> Providers => new[] { ChatProviders.Gemini, ChatProviders.OpenRouter, ChatProviders.OpenAI }.Where(p => key(p) is not null).OrderByDescending(p => p == prefer?.Invoke());

    public bool Available => Providers.Any();

    /// <summary>The script as a WAV file (24 kHz mono) and its length.</summary>
    public async Task<(byte[] Wav, double Seconds)> MakeAsync(IReadOnlyList<(string Speaker, string Text)> script, CancellationToken ct)
    {
        var providers = Providers.ToList();
        if (providers.Count == 0) throw new ShowProblem(NoKey);
        foreach (var provider in providers)
        {
            try
            {
                var pcm = provider switch
                {
                    ChatProviders.Gemini => await GeminiAsync(script, key(provider)!, ct),
                    ChatProviders.OpenRouter => await OpenRouterAsync(script, key(provider)!, ct),
                    _ => await OpenAiAsync(script, key(provider)!, ct),
                };
                if (pcm.Length >= SampleRate) return (CallerTranscriber.Wav(pcm, SampleRate), pcm.Length / (SampleRate * 2.0));
                log?.Invoke($"{ChatProviders.Name(provider)} sent no speech back.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or KeyNotFoundException or FormatException or IndexOutOfRangeException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                log?.Invoke($"Voicing the show with {ChatProviders.Name(provider)} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        throw new ShowProblem("The hosts' voices couldn't be made (no signal, or the voice service refused).");
    }

    /// <summary>The same Gemini voices through OpenRouter: a list of turns, each with its voice; bare PCM back.</summary>
    async Task<byte[]> OpenRouterAsync(IReadOnlyList<(string Speaker, string Text)> script, string apiKey, CancellationToken ct)
    {
        var turns = new JsonArray();
        foreach (var (speaker, text) in script)
            turns.Add(new JsonObject { ["text"] = text, ["voice"] = speaker == ShowHosts.Arjun ? ShowHosts.ArjunGemini : ShowHosts.MayaGemini });
        var body = new JsonObject { ["model"] = OpenRouterModel, ["input"] = turns, ["voice"] = ShowHosts.MayaGemini, ["response_format"] = "pcm" };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/audio/speech") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(request, ct);
        await ThrowIfRefusedAsync(response, ct);
        return Pcm(await response.Content.ReadAsByteArrayAsync(ct));
    }

    async Task<byte[]> GeminiAsync(IReadOnlyList<(string Speaker, string Text)> script, string apiKey, CancellationToken ct)
    {
        static JsonObject Voice(string speaker, string voice) => new()
        {
            ["speaker"] = speaker,
            ["voiceConfig"] = new JsonObject { ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = voice } },
        };
        var parts = new JsonArray();
        foreach (var (speaker, text) in script) parts.Add(new JsonObject { ["text"] = text, ["speechMetadata"] = new JsonObject { ["speaker"] = speaker } });
        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts }),
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray("AUDIO"),
                ["speechConfig"] = new JsonObject
                {
                    ["multiSpeakerVoiceConfig"] = new JsonObject
                    {
                        ["speakerVoiceConfigs"] = new JsonArray(Voice(ShowHosts.Maya, ShowHosts.MayaGemini), Voice(ShowHosts.Arjun, ShowHosts.ArjunGemini)),
                    },
                },
            },
        }.ToJsonString();

        for (var again = false; ; again = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Google}models/{_geminiModel}:generateContent") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("x-goog-api-key", apiKey);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && !again && await OtherModelAsync(apiKey, ct) is { } other)
            {
                log?.Invoke($"{_geminiModel} isn't offered: using {other}.");
                _geminiModel = other;
                continue;
            }
            await ThrowIfRefusedAsync(response, ct);
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var audio = new MemoryStream();
            foreach (var part in doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts").EnumerateArray())
                if (part.TryGetProperty("inlineData", out var data)) audio.Write(Pcm(Convert.FromBase64String(data.GetProperty("data").GetString()!)));
            return audio.ToArray();
        }
    }

    /// <summary>A speech model the key does have, when the usual one is gone: the last flash one listed.</summary>
    async Task<string?> OtherModelAsync(string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Google + "models?pageSize=1000");
        request.Headers.Add("x-goog-api-key", apiKey);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var speech = doc.RootElement.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString()!.Replace("models/", ""))
            .Where(n => n.Contains("tts", StringComparison.Ordinal) && n != _geminiModel).Order(StringComparer.Ordinal).ToList();
        return speech.LastOrDefault(n => n.Contains("flash", StringComparison.Ordinal) && !n.Contains("lite", StringComparison.Ordinal)) ?? speech.LastOrDefault();
    }

    async Task<byte[]> OpenAiAsync(IReadOnlyList<(string Speaker, string Text)> script, string apiKey, CancellationToken ct)
    {
        var audio = new MemoryStream();
        foreach (var (speaker, text) in script)
        {
            var body = new JsonObject
            {
                ["model"] = OpenAiModel, ["input"] = text, ["response_format"] = "pcm",
                ["voice"] = speaker == ShowHosts.Arjun ? ShowHosts.ArjunOpenAi : ShowHosts.MayaOpenAi,
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/speech") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await http.SendAsync(request, ct);
            await ThrowIfRefusedAsync(response, ct);
            audio.Write(await response.Content.ReadAsByteArrayAsync(ct));
            audio.Write(new byte[SampleRate * 2 / 5]); // a breath between turns
        }
        return audio.ToArray();
    }

    static async Task ThrowIfRefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var why = await response.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {(why.Length <= 300 ? why : why[..300])}", null, response.StatusCode);
    }

    /// <summary>The samples of a WAV file, or the bytes as they are when it is already bare PCM.</summary>
    internal static byte[] Pcm(byte[] audio)
    {
        if (audio.Length < 44 || !audio.AsSpan(0, 4).SequenceEqual("RIFF"u8)) return audio;
        for (var at = 12; at + 8 <= audio.Length;)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(audio.AsSpan(at + 4));
            if (audio.AsSpan(at, 4).SequenceEqual("data"u8)) return audio[(at + 8)..(size < 0 || size > audio.Length - at - 8 ? audio.Length : at + 8 + size)];
            if (size < 0) break;
            at += 8 + size + (size & 1);
        }
        return audio[44..];
    }
}
