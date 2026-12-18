using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>
/// The driver's words for live models that don't transcribe the caller (Fish and other OpenRouter models): each spoken
/// turn's audio goes to Gemini Flash-Lite through OpenRouter, on the same key (docs/ReadMe_VoiceDrive_S2S.md §6; about
/// $0.0001 a turn, 2026-12-18). The phone's own recogniser can't be used meanwhile: the live microphone holds the mic.
/// Runs beside the conversation, never on the reply path.
/// </summary>
public sealed class CallerTranscriber(HttpClient http, Func<CancellationToken, Task<string?>> apiKey, Action<string> log)
{
    public const string Url = "https://openrouter.ai/api/v1/chat/completions";
    public const string DefaultModel = "google/gemini-3.1-flash-lite";

    const string Prompt =
        "Transcribe exactly what the speaker says, in the language and script they use (Hindi in Devanagari, English in "
        + "Latin letters). Reply with only the words. If nothing intelligible is said, reply with nothing.";

    public string Model { get; init; } = DefaultModel;

    /// <summary>Total billed so far (OpenRouter reports each call's cost), for the drive's cost line.</summary>
    public decimal SpentUsd { get; private set; }

    /// <summary>The words in <paramref name="pcm"/> (PCM16 mono), or null if none or it failed (logged, never thrown).</summary>
    public async Task<string?> TranscribeAsync(ReadOnlyMemory<byte> pcm, int sampleRate, CancellationToken ct)
    {
        if (pcm.Length < sampleRate * 2 / 5) return null; // under 0.2 s: a click, not speech
        var key = await apiKey(ct);
        if (string.IsNullOrWhiteSpace(key)) return null;
        var body = new JsonObject
        {
            ["model"] = Model,
            ["temperature"] = 0,
            ["usage"] = new JsonObject { ["include"] = true },
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = Prompt },
                    new JsonObject
                    {
                        ["type"] = "input_audio",
                        ["input_audio"] = new JsonObject { ["data"] = Convert.ToBase64String(Wav(pcm.Span, sampleRate)), ["format"] = "wav" },
                    }),
            }),
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                log($"Transcribing what you said failed: HTTP {(int)response.StatusCode}.");
                return null;
            }
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.TryGetProperty("cost", out var cost) && cost.TryGetDecimal(out var usd))
                SpentUsd += usd;
            var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested) log($"Transcribing what you said failed ({ex.GetType().Name}).");
            return null;
        }
    }

    /// <summary>PCM16 mono wrapped as a WAV file.</summary>
    public static byte[] Wav(ReadOnlySpan<byte> pcm, int sampleRate)
    {
        var wav = new byte[44 + pcm.Length];
        var span = wav.AsSpan();
        Encoding.ASCII.GetBytes("RIFF").CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + pcm.Length);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(span[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        Encoding.ASCII.GetBytes("data").CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], pcm.Length);
        pcm.CopyTo(span[44..]);
        return wav;
    }
}
