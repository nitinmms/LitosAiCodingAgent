using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent.Listening;

/// <summary>
/// The words of the last couple of minutes of an episode, from its audio: for one with no transcript, or whose
/// transcript is out of step. Only that stretch is fetched and transcribed (well under a cent), when the driver barges
/// in. Needs a Gemini or OpenRouter key, and MP3 audio, which can be cut anywhere.
/// </summary>
public sealed class RecentAudio(HttpClient http, Func<string, string?> key, Func<string, CancellationToken, Task<string?>> modelFor, Func<string?>? prefer = null, Action<string>? log = null)
{
    public const double Stretch = 150;
    const long MaxBytes = 12_000_000;

    const string Prompt = "Transcribe this stretch of a podcast exactly, in the language spoken. Start a new line when the speaker changes, with the speaker's name if it is "
        + "clear from what is said, else \"Speaker 1:\", \"Speaker 2:\". It may start and stop mid-sentence. Leave out adverts. Reply with only the transcript.";

    IEnumerable<string> Providers => new[] { ChatProviders.Gemini, ChatProviders.OpenRouter }.Where(p => key(p) is not null).OrderByDescending(p => p == prefer?.Invoke());

    public bool Available => Providers.Any();

    /// <summary>What was said in the <see cref="Stretch"/> before <paramref name="until"/>, or null when it can't be had.</summary>
    public async Task<string?> HearAsync(ListeningItem item, double until, CancellationToken ct)
    {
        try
        {
            if (!Available || until < 5 || item.DurationSeconds <= 0) return null;
            var mp3 = await CutAsync(item, Math.Max(0, until - Stretch), until, ct);
            if (mp3 is null) return null;
            foreach (var provider in Providers.ToList())
            {
                try
                {
                    var text = provider == ChatProviders.Gemini ? await GeminiAsync(mp3, key(provider)!, ct) : await OpenRouterAsync(mp3, key(provider)!, ct);
                    if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log?.Invoke($"{ChatProviders.Name(provider)} couldn't transcribe the last minutes: {ex.GetType().Name}: {ex.Message}");
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log?.Invoke($"The last minutes couldn't be transcribed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The bytes of the audio between two times, by proportion: close enough for speech, as MP3 players pick up at the next frame.</summary>
    async Task<byte[]?> CutAsync(ListeningItem item, double from, double to, CancellationToken ct)
    {
        if (item.AudioFile is { } path && File.Exists(path))
        {
            await using var file = File.OpenRead(path);
            var (a, b) = Range(file.Length);
            file.Position = a;
            var bytes = new byte[b - a];
            await file.ReadExactlyAsync(bytes, ct);
            return bytes;
        }
        if (item.AudioUrl is not { } url) return null;
        long total;
        using (var ask = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new RangeHeaderValue(0, 0) } })
        using (var answer = await http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            if (answer.StatusCode != HttpStatusCode.PartialContent || answer.Content.Headers.ContentRange?.Length is not { } length) return null; // would send the whole episode
            if (answer.Content.Headers.ContentType?.MediaType is { } type && type is not ("audio/mpeg" or "audio/mp3" or "application/octet-stream" or "binary/octet-stream")) return null;
            total = length;
        }
        var (start, end) = Range(total);
        using var request = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new RangeHeaderValue(start, end - 1) } };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.StatusCode == HttpStatusCode.PartialContent ? await response.Content.ReadAsByteArrayAsync(ct) : null;

        (long, long) Range(long size)
        {
            var end = Math.Clamp((long)(size * to / item.DurationSeconds), 1, size);
            return (Math.Max(end - MaxBytes, Math.Min(end - 1, (long)(size * from / item.DurationSeconds))), end);
        }
    }

    async Task<string?> GeminiAsync(byte[] mp3, string apiKey, CancellationToken ct)
    {
        if (await modelFor(ChatProviders.Gemini, ct) is not { } model) return null;
        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = Prompt },
                    new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "audio/mp3", ["data"] = Convert.ToBase64String(mp3) } }),
            }),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent") { Content = Json(body) };
        request.Headers.Add("x-goog-api-key", apiKey);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return string.Concat(doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts").EnumerateArray()
            .Select(p => p.TryGetProperty("text", out var t) && !(p.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True) ? t.GetString() : ""));
    }

    async Task<string?> OpenRouterAsync(byte[] mp3, string apiKey, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = CallerTranscriber.DefaultModel,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Prompt },
                    new JsonObject { ["type"] = "input_audio", ["input_audio"] = new JsonObject { ["data"] = Convert.ToBase64String(mp3), ["format"] = "mp3" } }),
            }),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/chat/completions") { Content = Json(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
    }

    static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");
}
