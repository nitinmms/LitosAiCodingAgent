using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>
/// Google's Gemini Live API directly (BidiGenerateContent over a WebSocket, key in x-goog-api-key). Setup is one
/// <c>setup</c> message answered by <c>setupComplete</c>; after that audio goes in as <c>realtimeInput</c> and comes back
/// in <c>serverContent</c>. Unlike OpenRouter it transcribes the caller too (live probe, 2026-12-18), so live mode gets
/// the driver's words for history without a separate recogniser.
/// </summary>
public sealed class GeminiLiveSession(IRealtimeTransport transport, RealtimeOptions options, Action<string> log)
    : RealtimeSessionBase(transport, options, log)
{
    public const string Endpoint = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    readonly GeminiLiveTranslator _translator = new();

    protected override IReadOnlyDictionary<string, string> Headers(string apiKey) =>
        new Dictionary<string, string> { ["x-goog-api-key"] = apiKey };

    protected override async Task HandshakeAsync(CancellationToken ct)
    {
        await Transport.SendAsync(GeminiLiveTranslator.Setup(Options), ct);
        while (true)
        {
            var json = await ReceiveDuringSetupAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("setupComplete", out _)) return;
            if (doc.RootElement.TryGetProperty("error", out var error))
                throw new RealtimeSetupException($"Setup refused: {error.GetRawText()}");
        }
    }

    protected override IEnumerable<RealtimeEvent> Translate(string json) => _translator.Translate(json);

    protected override string AudioMessage(ReadOnlySpan<byte> pcm) => GeminiLiveTranslator.Audio(pcm, Options.SampleRate);

    protected override string FunctionOutputMessage(string callId, string name, string output) => GeminiLiveTranslator.FunctionOutput(callId, name, output);

    protected override IEnumerable<string> NoteMessages(string text) => [GeminiLiveTranslator.Note(text)];

    /// <summary>ask_litos is NON_BLOCKING and its result WHEN_IDLE: Gemini keeps talking meanwhile and brings the result in at a pause.</summary>
    public override bool SchedulesToolResults => true;

    /// <summary>inputAudioTranscription is part of the setup.</summary>
    public override bool TranscribesCaller => true;
}

/// <summary>
/// Gemini Live messages to and from <see cref="RealtimeEvent"/>. Stateful: Gemini has no response ids, so each model
/// turn is numbered here, and its transcript fragments are joined until the turn ends.
/// </summary>
public sealed class GeminiLiveTranslator
{
    int _turn;
    bool _inTurn;
    readonly System.Text.StringBuilder _said = new();

    string TurnId => "g" + _turn;

    public static string Setup(RealtimeOptions options)
    {
        var setup = new JsonObject
        {
            ["model"] = "models/" + options.Model,
            ["generationConfig"] = new JsonObject { ["responseModalities"] = new JsonArray("AUDIO") },
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = options.FullInstructions }) },
            ["inputAudioTranscription"] = new JsonObject(),
            ["outputAudioTranscription"] = new JsonObject(),
            // Without it an audio session stops growing at about 15 minutes; with it the oldest turns are dropped instead.
            ["contextWindowCompression"] = new JsonObject { ["slidingWindow"] = new JsonObject() },
        };
        if (options.GeminiVoice is { } voice)
            setup["generationConfig"]!["speechConfig"] = new JsonObject
            {
                ["voiceConfig"] = new JsonObject { ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = voice } },
            };
        if (RealtimeTools.Gemini(options) is { Count: > 0 } tools) setup["tools"] = tools;
        // Live mode's "Answering" setting: how soon the end of speech counts as the end of the turn.
        if (options.Eagerness is "low" or "high")
            setup["realtimeInputConfig"] = new JsonObject
            {
                ["automaticActivityDetection"] = new JsonObject
                {
                    ["endOfSpeechSensitivity"] = options.Eagerness == "high" ? "END_SENSITIVITY_HIGH" : "END_SENSITIVITY_LOW",
                    ["silenceDurationMs"] = options.Eagerness == "high" ? 400 : 1000,
                },
            };
        return new JsonObject { ["setup"] = setup }.ToJsonString();
    }

    public static string Audio(ReadOnlySpan<byte> pcm, int rate) =>
        "{\"realtimeInput\":{\"audio\":{\"data\":\"" + Convert.ToBase64String(pcm) + "\",\"mimeType\":\"audio/pcm;rate=" + rate.ToString(CultureInfo.InvariantCulture) + "\"}}}";

    /// <summary>
    /// A function result; Gemini wants an object, so the output string goes in as <c>{"output": …}</c>. WHEN_IDLE: told
    /// at the next pause rather than cutting in, and it survives the driver talking over it (live probe, 2026-12-18).
    /// </summary>
    /// <summary>A text user turn, complete, so the model replies to it now.</summary>
    public static string Note(string text) => new JsonObject
    {
        ["clientContent"] = new JsonObject
        {
            ["turns"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) }),
            ["turnComplete"] = true,
        },
    }.ToJsonString();

    public static string FunctionOutput(string callId, string name, string output) => new JsonObject
    {
        ["toolResponse"] = new JsonObject
        {
            ["functionResponses"] = new JsonArray(new JsonObject
            {
                ["id"] = callId,
                ["name"] = name,
                ["response"] = new JsonObject { ["output"] = output },
                ["scheduling"] = "WHEN_IDLE",
            }),
        },
    }.ToJsonString();

    public IEnumerable<RealtimeEvent> Translate(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var m = doc.RootElement;
        var events = new List<RealtimeEvent>();

        if (m.TryGetProperty("voiceActivity", out var activity))
        {
            var ms = OffsetMs(activity);
            switch (Str(activity, "type"))
            {
                case "ACTIVITY_START": events.Add(new RealtimeEvent.SpeechStarted(ms, null)); break;
                case "ACTIVITY_END": events.Add(new RealtimeEvent.SpeechStopped(ms, null)); break;
            }
        }

        if (m.TryGetProperty("serverContent", out var content))
        {
            if (content.TryGetProperty("inputTranscription", out var heard) && Str(heard, "text") is { Length: > 0 } words)
                events.Add(new RealtimeEvent.InputTranscript(words));

            if (content.TryGetProperty("modelTurn", out var turn) && turn.TryGetProperty("parts", out var parts))
                foreach (var part in parts.EnumerateArray())
                    if (part.TryGetProperty("inlineData", out var data) && Str(data, "data") is { } audio)
                    {
                        StartTurn(events);
                        events.Add(new RealtimeEvent.AudioDelta(TurnId, Convert.FromBase64String(audio)));
                    }

            if (content.TryGetProperty("outputTranscription", out var said) && Str(said, "text") is { Length: > 0 } text)
            {
                StartTurn(events);
                _said.Append(text);
                events.Add(new RealtimeEvent.TranscriptDelta(TurnId, text));
            }

            // Sent once a searched answer is under way; webSearchQueries are the searches Google ran (and bills).
            if (content.TryGetProperty("groundingMetadata", out var grounding) && grounding.TryGetProperty("webSearchQueries", out var queries)
                && queries.ValueKind == JsonValueKind.Array && queries.GetArrayLength() > 0)
                events.Add(new RealtimeEvent.SearchUsed([.. queries.EnumerateArray().Select(q => q.ValueKind == JsonValueKind.String ? q.GetString() ?? "" : q.GetRawText())]));

            if (Bool(content, "interrupted")) EndTurn(events, "cancelled", "turn_detected");
            else if (Bool(content, "turnComplete")) EndTurn(events, "completed", null);
        }

        if (m.TryGetProperty("toolCall", out var call) && call.TryGetProperty("functionCalls", out var calls))
            foreach (var fc in calls.EnumerateArray())
                events.Add(new RealtimeEvent.FunctionCall(Str(fc, "id") ?? "", Str(fc, "name") ?? "",
                    fc.TryGetProperty("args", out var args) ? args.GetRawText() : "{}"));

        if (m.TryGetProperty("goAway", out var goAway))
            events.Add(new RealtimeEvent.Error("go_away", $"Gemini will close the connection soon (time left {Str(goAway, "timeLeft") ?? "?"}).", null));

        if (m.TryGetProperty("error", out var error))
            events.Add(new RealtimeEvent.Error(Str(error, "status"), Str(error, "message") ?? error.GetRawText(), null));

        if (events.Count == 0) // e.g. sessionResumptionUpdate, usageMetadata, or the empty {} Gemini sometimes sends
            events.Add(new RealtimeEvent.Other(m.EnumerateObject().Select(p => p.Name).FirstOrDefault() ?? ""));
        return events;
    }

    void StartTurn(List<RealtimeEvent> events)
    {
        if (_inTurn) return;
        _inTurn = true;
        _turn++;
        _said.Clear();
        events.Add(new RealtimeEvent.ResponseCreated(TurnId));
    }

    void EndTurn(List<RealtimeEvent> events, string status, string? reason)
    {
        if (!_inTurn) return; // e.g. the turn that only called a tool, or an interruption between turns
        _inTurn = false;
        if (_said.Length > 0) events.Add(new RealtimeEvent.TranscriptDone(TurnId, _said.ToString().Trim()));
        events.Add(new RealtimeEvent.ResponseDone(TurnId, status, reason));
    }

    static long OffsetMs(JsonElement activity) =>
        Str(activity, "audioOffset") is { } s && double.TryParse(s.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? (long)(seconds * 1000) : 0;

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
