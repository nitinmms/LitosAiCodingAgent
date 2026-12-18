using System.Text.Json;
using System.Text.Json.Nodes;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>
/// Settings for a live speech-to-speech session (docs/ReadMe_VoiceDrive_S2S.md §5): any realtime model on OpenRouter's
/// realtime alpha (Fish Audio Realtime1-Mini by default), or Gemini Live directly. Everything provider-specific is here,
/// in <see cref="RealtimeProtocol"/> and in the sessions, so it stays out of the drive logic.
/// </summary>
public sealed record RealtimeOptions
{
    public const string FishModel = "fish-audio/realtime-1-mini";
    public const string DefaultGeminiModel = "gemini-3.8-live";

    public RealtimeProvider Provider { get; init; } = RealtimeProvider.OpenRouter;

    /// <summary>The model id as the provider lists it: "fish-audio/realtime-1-mini" on OpenRouter, "gemini-3.8-live" on Gemini.</summary>
    public string Model { get; init; } = FishModel;

    public bool IsFish => Provider == RealtimeProvider.OpenRouter && Model.StartsWith("fish-audio/", StringComparison.Ordinal);

    public Uri Url => Provider == RealtimeProvider.Gemini
        ? new(GeminiLiveSession.Endpoint)
        : new($"wss://openrouter.ai/api/alpha/realtime?model={Uri.EscapeDataString(Model)}");

    public string Instructions { get; init; } = DefaultInstructions;

    /// <summary>PCM16 mono, both ways. Fish accepts 8–48 kHz; 24 kHz is its default.</summary>
    public int SampleRate { get; init; } = 24000;

    /// <summary>Fish's semantic turn detection: "auto", "low", "medium" or "high". "low" waits longer before answering.</summary>
    public string Eagerness { get; init; } = "auto";

    /// <summary>A 32-character Fish voice id, or null for Fish's default voice.</summary>
    public string? Voice { get; init; }

    /// <summary>Close the paid session after this long with nobody speaking and nothing playing (§5.5).</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Give up connecting after this long (the 2026-12-18 probe took 3.4–7.7 s).</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Speech after the wake word kept in memory while connecting, then sent first (§5.5).</summary>
    public TimeSpan PostWakeBuffer { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>OpenRouter's alpha ends a session at 30 minutes; close before that.</summary>
    public TimeSpan MaxSession { get; init; } = TimeSpan.FromMinutes(28);

    /// <summary>
    /// Price per connected hour, for models billed by session time; null for models billed by tokens, whose cost
    /// only the provider's usage page knows. Defaults to OpenRouter's listed price for the model (2026-12-18).
    /// </summary>
    public decimal? UsdPerHour { get; init; }

    /// <summary><see cref="UsdPerHour"/> if set, else the listed per-time price of the model, else null.</summary>
    public decimal? HourlyPrice => UsdPerHour ?? (Provider == RealtimeProvider.OpenRouter && TimePricedModels.TryGetValue(Model, out var price) ? price : null);

    /// <summary>OpenRouter's speech-to-speech models priced by connected time, per hour, as listed on 2026-12-18.</summary>
    public static IReadOnlyDictionary<string, decimal> TimePricedModels { get; } = new Dictionary<string, decimal>
    {
        [FishModel] = 1.20m,
        ["openai/gpt-live-1"] = 3.00m,
        ["x-ai/grok-voice"] = 4.80m,
        ["elevenlabs/realtime-v1-mini"] = 4.80m,
        ["google/gemini-live-duplex-1"] = 5.40m,
    };

    public const string DefaultInstructions =
        "You are Litos, a friendly, concise companion talking to a driver in their car. "
        + "Reply in the language the driver uses: English, Hindi or a Hinglish mix. "
        + "Keep replies short and easy to follow by ear: no lists, no markdown, no long numbers unless asked. "
        + "Do not repeat a greeting when the conversation resumes. Never control the vehicle. "
        + "If you don't know something current, say so instead of guessing.";
}

/// <summary>One server event, parsed. Audio arrives already decoded.</summary>
public abstract record RealtimeEvent
{
    public sealed record SessionCreated : RealtimeEvent;
    public sealed record SessionUpdated : RealtimeEvent;
    /// <summary>The caller started speaking. <paramref name="AudioStartMs"/> is relative to the first audio sent on this socket.</summary>
    public sealed record SpeechStarted(long AudioStartMs, string? ItemId) : RealtimeEvent;
    public sealed record SpeechStopped(long AudioEndMs, string? ItemId) : RealtimeEvent;
    public sealed record ResponseCreated(string? ResponseId) : RealtimeEvent;
    public sealed record AudioDelta(string? ResponseId, byte[] Pcm) : RealtimeEvent;
    /// <summary>Text of what the assistant is about to say; it runs well ahead of the audio.</summary>
    public sealed record TranscriptDelta(string? ResponseId, string Text) : RealtimeEvent;
    public sealed record TranscriptDone(string? ResponseId, string Text) : RealtimeEvent;
    /// <summary>Words the caller said, as the provider transcribed them (Gemini does; OpenRouter doesn't). May come in pieces.</summary>
    public sealed record InputTranscript(string Text) : RealtimeEvent;
    public sealed record FunctionCall(string CallId, string Name, string Arguments) : RealtimeEvent;
    /// <summary><paramref name="Status"/> is completed, cancelled, failed or incomplete; a barge-in gives cancelled/turn_detected.</summary>
    public sealed record ResponseDone(string? ResponseId, string Status, string? Reason) : RealtimeEvent;
    public sealed record Error(string? Code, string Message, string? Param) : RealtimeEvent;
    /// <summary>Anything this app doesn't act on (item bookkeeping, content parts).</summary>
    public sealed record Other(string Type) : RealtimeEvent;
}

/// <summary>OpenRouter's realtime events (OpenAI Realtime GA names): builds client events and parses server events.</summary>
public static class RealtimeProtocol
{
    /// <summary>
    /// The session.update sent once after session.created. It never has audio.input.transcription: OpenRouter answers
    /// that with unsupported_option and then applies none of the update (live probe, 2026-12-18).
    /// </summary>
    public static string SessionUpdate(RealtimeOptions options, JsonArray? tools = null)
    {
        var output = new JsonObject { ["format"] = Format(options.SampleRate) };
        if (options.Voice is { } voice) output["voice"] = voice;
        var session = new JsonObject
        {
            ["type"] = "realtime",
            ["instructions"] = options.Instructions,
            ["output_modalities"] = new JsonArray("audio"),
            ["tool_choice"] = "auto",
            ["audio"] = new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["format"] = Format(options.SampleRate),
                    ["turn_detection"] = new JsonObject
                    {
                        ["type"] = "semantic_vad",
                        ["eagerness"] = options.Eagerness,
                        ["create_response"] = true,
                        ["interrupt_response"] = true,
                    },
                },
                ["output"] = output,
            },
            ["tools"] = tools ?? new JsonArray(),
        };
        // Fish's own settings, only for Fish: another model would refuse them, and a refused option drops the whole update.
        if (options.IsFish)
            session["fish"] = new JsonObject { ["thinking"] = true, ["include_reasoning"] = false, ["language"] = "auto" };
        return new JsonObject { ["type"] = "session.update", ["session"] = session }.ToJsonString();
    }

    static JsonObject Format(int rate) => new() { ["type"] = "audio/pcm", ["rate"] = rate };

    public static string AppendAudio(ReadOnlySpan<byte> pcm) =>
        "{\"type\":\"input_audio_buffer.append\",\"audio\":\"" + Convert.ToBase64String(pcm) + "\"}";

    /// <summary>A function result. Fish continues by itself once every call has one, so no response.create follows it.</summary>
    public static string FunctionOutput(string callId, string output) => new JsonObject
    {
        ["type"] = "conversation.item.create",
        ["item"] = new JsonObject { ["type"] = "function_call_output", ["call_id"] = callId, ["output"] = output },
    }.ToJsonString();

    public static RealtimeEvent Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var e = doc.RootElement;
        var type = Str(e, "type") ?? "";
        return type switch
        {
            "session.created" => new RealtimeEvent.SessionCreated(),
            "session.updated" => new RealtimeEvent.SessionUpdated(),
            "input_audio_buffer.speech_started" => new RealtimeEvent.SpeechStarted(Long(e, "audio_start_ms"), Str(e, "item_id")),
            "input_audio_buffer.speech_stopped" => new RealtimeEvent.SpeechStopped(Long(e, "audio_end_ms"), Str(e, "item_id")),
            "response.created" => new RealtimeEvent.ResponseCreated(e.TryGetProperty("response", out var r) ? Str(r, "id") : null),
            "response.output_audio.delta" => new RealtimeEvent.AudioDelta(Str(e, "response_id"), Convert.FromBase64String(Str(e, "delta") ?? "")),
            "response.output_audio_transcript.delta" => new RealtimeEvent.TranscriptDelta(Str(e, "response_id"), Str(e, "delta") ?? ""),
            "response.output_audio_transcript.done" => new RealtimeEvent.TranscriptDone(Str(e, "response_id"), Str(e, "transcript") ?? ""),
            "response.function_call_arguments.done" => new RealtimeEvent.FunctionCall(Str(e, "call_id") ?? "", Str(e, "name") ?? "", Str(e, "arguments") ?? "{}"),
            "response.done" => ParseDone(e),
            "error" => ParseError(e),
            _ => new RealtimeEvent.Other(type),
        };
    }

    static RealtimeEvent ParseDone(JsonElement e)
    {
        if (!e.TryGetProperty("response", out var r)) return new RealtimeEvent.ResponseDone(null, "completed", null);
        var reason = r.TryGetProperty("status_details", out var d) && d.ValueKind == JsonValueKind.Object ? Str(d, "reason") : null;
        return new RealtimeEvent.ResponseDone(Str(r, "id"), Str(r, "status") ?? "completed", reason);
    }

    static RealtimeEvent ParseError(JsonElement e)
    {
        var err = e.TryGetProperty("error", out var x) ? x : e;
        return new RealtimeEvent.Error(Str(err, "code"), Str(err, "message") ?? "Unknown realtime error", Str(err, "param"));
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static long Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
