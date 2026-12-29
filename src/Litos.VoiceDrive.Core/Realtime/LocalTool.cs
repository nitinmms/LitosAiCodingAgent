using System.Text.Json.Nodes;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>
/// A function the live model can call that the phone answers itself, at once, with no PC (the notes and reminders,
/// docs/ReadMe_VoiceDrive_PhoneFirst.md §4.3).
/// </summary>
/// <param name="Parameters">Its arguments as a JSON Schema object (lower-case types); Gemini gets them translated.</param>
/// <param name="Guidance">When to use it, for the session's instructions.</param>
/// <param name="Run">The arguments as JSON in, the result as text out (for the model, not read out as is).</param>
public sealed record LocalTool(string Name, string Description, JsonObject Parameters, string Guidance, Func<string, string> Run)
{
    /// <summary>
    /// For a function that takes a moment (the network) or that closes the conversation: used instead of <see cref="Run"/>
    /// in a live session, off the event loop, so the driver can go on talking.
    /// </summary>
    public Func<string, CancellationToken, Task<LocalToolResult>>? RunLive { get; init; }

    /// <summary>The parameters in Gemini's schema dialect: the same shape, with upper-case type names.</summary>
    public JsonObject GeminiParameters() => (JsonObject)Upper(Parameters.DeepClone());

    static JsonNode Upper(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj.ToList())
                {
                    if (value is null) continue;
                    if (key == "type" && value is JsonValue v && v.TryGetValue<string>(out var type)) obj[key] = type.ToUpperInvariant();
                    else if (key != "enum" && key != "required") Upper(value);
                }
                return obj;
            case JsonArray array:
                foreach (var item in array)
                    if (item is not null) Upper(item);
                return array;
            default:
                return node;
        }
    }
}

/// <summary>What a <see cref="LocalTool.RunLive"/> function gives back: text for the model, and whether the conversation closes.</summary>
public sealed record LocalToolResult(string Output, SessionEnd End = SessionEnd.None);

/// <summary>Whether a function's result closes the conversation, as when a podcast is to carry on (docs/voice-drive-listening.md).</summary>
public enum SessionEnd
{
    None,
    /// <summary>The model says something about the result first ("Playing the latest Dwarkesh"), then it closes.</summary>
    AfterReply,
    /// <summary>It closes as soon as whatever is being said has been said; the model isn't given the result.</summary>
    Now,
}
