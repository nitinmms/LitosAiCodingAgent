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

    /// <summary>The persona and manner. Tool guidance is added to it by <see cref="FullInstructions"/>.</summary>
    public string Instructions { get; init; } = DefaultInstructions;

    /// <summary>
    /// Let the model look things up with Google Search while talking. Only Gemini Live directly offers it; other
    /// providers ignore it. If the model refuses it at setup, the session is opened again without it.
    /// </summary>
    public bool GoogleSearch { get; init; } = true;

    /// <summary>Offer the ask_litos tool (Litos in the app has a key). Set by the drive, not by the user.</summary>
    public bool AskLitos { get; init; }

    /// <summary>Functions the phone answers itself (notes and reminders); set by the drive at each wake.</summary>
    public IReadOnlyList<LocalTool> LocalTools { get; init; } = [];

    /// <summary>Whether this session actually has Google Search: asked for, and on a provider that has it.</summary>
    public bool HasGoogleSearch => GoogleSearch && Provider == RealtimeProvider.Gemini;

    /// <summary>The instructions as sent: <see cref="Instructions"/> plus when to use which tool, or, with none, not to guess.</summary>
    public string FullInstructions => Instructions + " " + RealtimeTools.Guidance(this);

    /// <summary>PCM16 mono, both ways. Fish accepts 8–48 kHz; 24 kHz is its default.</summary>
    public int SampleRate { get; init; } = 24000;

    /// <summary>Fish's semantic turn detection: "auto", "low", "medium" or "high". "low" waits longer before answering.</summary>
    public string Eagerness { get; init; } = "auto";

    /// <summary>A 32-character Fish voice id, or null for Fish's default voice.</summary>
    public string? Voice { get; init; }

    /// <summary>A Gemini prebuilt voice ("Kore"), or null for the model's own; other providers ignore it.</summary>
    public string? GeminiVoice { get; init; }

    /// <summary>Close the paid session after this long with nobody speaking and nothing playing (§5.5).</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Give up connecting after this long (the 2026-12-18 probe took 3.4–7.7 s).</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Speech after the wake word kept in memory while connecting, then sent first (§5.5).</summary>
    public TimeSpan PostWakeBuffer { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>OpenRouter's alpha ends a session at 30 minutes; close before that.</summary>
    public TimeSpan MaxSession { get; init; } = TimeSpan.FromMinutes(28);

    /// <summary>
    /// Price per connected hour for a model billed by session time, as the provider's API states it (the app reads it
    /// from OpenRouter's model list); null for a model billed by tokens or with no stated price, whose cost only the
    /// provider's usage page knows.
    /// </summary>
    public decimal? UsdPerHour { get; init; }

    /// <summary>The per-hour price, if known (<see cref="UsdPerHour"/>).</summary>
    public decimal? HourlyPrice => UsdPerHour;

    public const string DefaultInstructions =
        "You are Litos, a friendly, concise companion talking to a driver in their car. "
        + "Reply in the language the driver uses: English, Hindi or a Hinglish mix. "
        + "Keep replies short and easy to follow by ear: no lists, no markdown, no long numbers unless asked. "
        + "Do not repeat a greeting when the conversation resumes. Never control the vehicle.";
}

/// <summary>
/// The tools a live session offers, the same for every provider apart from Google Search (Gemini only): ask_litos
/// hands a request to Litos in the app, and is also the fallback for facts when search is missing or unclear.
/// </summary>
public static class RealtimeTools
{
    public const string AskLitos = "ask_litos";
    public const string StandBy = "stand_by";

    const string StandByDescription =
        "Close the conversation until the driver says the wake word again. Use it when the driver tells you to stand by, "
        + "hang on, be quiet, go to sleep, or that's all for now.";

    const string StandByGuidance =
        "When the driver tells you to stand by, hang on, be quiet, go to sleep or that's all for now, say a very short "
        + "goodbye such as \"Okay, call me when you need me\", then call stand_by.";

    const string AskLitosDescription =
        "Hand a request to Litos, the user's AI agent in this app on their phone, which can act: make documents, PDFs, Word, "
        + "Excel and PowerPoint files and pictures (saved to the phone), read and search the files the driver shared, "
        + "work out sums over a spreadsheet, remember things about the driver, recall earlier drives, and check facts you couldn't "
        + "confirm yourself. Returns its answer as text.";

    const string TaskDescription = "The full request in plain words, with any names, dates or details the driver gave, and the kind of file wanted if any.";

    const string AskLitosGuidance =
        "You are the voice; Litos, the agent in this app, does the work, and ask_litos is how you reach it. Through it you "
        + "can make documents, PDFs, spreadsheets, slides and pictures on the driver's phone, search and read the files they "
        + "shared, and recall earlier drives and what the driver told you before. When the "
        + "driver asks for any of these, call ask_litos at once; they don't have to mention a tool. Never say you can't do or send something before asking "
        + "Litos: if it can't be done, its answer will say so. \"Litos\", \"the Litos agent\" and \"the Litos tool\" all mean "
        + "ask_litos. If you say you'll ask Litos, call ask_litos in that same turn, and call it again when the driver changes "
        + "or adds to the request. Say something is done or sent only when Litos's answer says so.";

    const string NotConnectedGuidance =
        "Litos, the agent in this app, has no AI key yet, so you can't make files, search the driver's shared files or "
        + "recall earlier drives. If the driver asks for that, say a key for Litos is needed in the app's Settings.";

    public static string Guidance(RealtimeOptions options)
    {
        var search = options.HasGoogleSearch;
        var local = string.Join(" ", options.LocalTools.Select(t => t.Guidance).Where(g => g.Length > 0));
        if (!search && !options.AskLitos)
            return "If you don't know something current or aren't sure of a fact, say so instead of guessing. " + NotConnectedGuidance + " "
                + (local.Length > 0 ? local + " " : "") + StandByGuidance;
        var lines = new List<string>();
        if (search) lines.Add("For facts, dates, names, numbers and anything current, check with Google Search yourself before answering"
            + (options.AskLitos ? ": don't hand a question you can search to ask_litos." : "."));
        if (options.AskLitos)
        {
            lines.Add(AskLitosGuidance);
            lines.Add(search
                ? "If Google Search doesn't give a clear answer, call ask_litos instead of guessing."
                : "If you aren't sure of a fact, a date or anything current, call ask_litos instead of guessing.");
            lines.Add("When you call ask_litos, say once, in a few words, that you're checking; Litos can take up to a minute. Meanwhile carry on the conversation normally and don't keep saying you're waiting.");
            lines.Add("When Litos's answer arrives, tell the driver at the next natural moment, briefly and in their language, even if the conversation has moved on.");
        }
        else
        {
            lines.Add("If search doesn't give a clear answer, say you aren't sure instead of guessing.");
            lines.Add(NotConnectedGuidance);
        }
        if (local.Length > 0) lines.Add(local);
        lines.Add(StandByGuidance);
        return string.Join(" ", lines);
    }

    /// <summary>OpenRouter's (OpenAI Realtime) tool list.</summary>
    public static JsonArray OpenRouter(RealtimeOptions options)
    {
        var tools = new JsonArray();
        if (options.AskLitos)
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = AskLitos,
                ["description"] = AskLitosDescription,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["task"] = new JsonObject { ["type"] = "string", ["description"] = TaskDescription } },
                    ["required"] = new JsonArray("task"),
                },
            });
        foreach (var tool in options.LocalTools)
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = tool.Parameters.DeepClone(),
            });
        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = StandBy,
            ["description"] = StandByDescription,
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        });
        return tools;
    }

    /// <summary>Gemini Live's tool list: Google Search and/or the ask_litos function declaration.</summary>
    public static JsonArray Gemini(RealtimeOptions options)
    {
        var tools = new JsonArray();
        if (options.HasGoogleSearch) tools.Add(new JsonObject { ["googleSearch"] = new JsonObject() });
        var functions = new JsonArray();
        if (options.AskLitos)
            functions.Add(new JsonObject
            {
                ["name"] = AskLitos,
                ["description"] = AskLitosDescription,
                // The conversation goes on while Litos works (blocking calls lost the result when talked over).
                ["behavior"] = "NON_BLOCKING",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "OBJECT",
                    ["properties"] = new JsonObject { ["task"] = new JsonObject { ["type"] = "STRING", ["description"] = TaskDescription } },
                    ["required"] = new JsonArray("task"),
                },
            });
        // Answered at once on the phone, but non-blocking too, so a reply already under way isn't held up.
        foreach (var tool in options.LocalTools)
            functions.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["behavior"] = "NON_BLOCKING",
                ["parameters"] = tool.GeminiParameters(),
            });
        // No parameters: Gemini takes a declaration without them. Never answered: the session closes instead.
        functions.Add(new JsonObject { ["name"] = StandBy, ["description"] = StandByDescription });
        tools.Add(new JsonObject { ["functionDeclarations"] = functions });
        return tools;
    }

    /// <summary>The task out of ask_litos's arguments (<c>{"task":"…"}</c>), or null if there is none.</summary>
    public static string? TaskOf(string arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("task", out var task)
                && task.ValueKind == JsonValueKind.String && task.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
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
    /// <summary>The model looked something up on Google (Gemini only); each query is billed once the free allowance is used.</summary>
    public sealed record SearchUsed(IReadOnlyList<string> Queries) : RealtimeEvent;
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
    public static string SessionUpdate(RealtimeOptions options)
    {
        var output = new JsonObject { ["format"] = Format(options.SampleRate) };
        if (options.Voice is { } voice) output["voice"] = voice;
        var session = new JsonObject
        {
            ["type"] = "realtime",
            ["instructions"] = options.FullInstructions,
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
            ["tools"] = RealtimeTools.OpenRouter(options),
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
