using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Litos.Office.Learning;

/// <summary>Whether a screenshot showed something, or the model guessed it from what it showed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ObservationCertainty>))]
public enum ObservationCertainty { Observed, Inferred }

/// <summary>One thing the model saw the user do, in the screenshots named by <paramref name="FrameIds"/>.
/// Every string is already sanitized: it came from a model reading the user's screen.</summary>
public sealed record Observation(
    IReadOnlyList<string> FrameIds,
    string Operation,
    string Evidence,
    string? Hypothesis,
    ObservationCertainty Certainty);

/// <summary>
/// What screenshots of a demonstration added to learning (Watching design §4): observations in
/// the order they were seen, what the screenshots didn't show, and why any batch couldn't be read.
/// It is evidence for the model's choice among Litos's candidates and for the review page, never a
/// rule: nothing here can change what the files prove.
/// </summary>
public sealed record DemonstrationEvidence(
    int FrameCount,
    IReadOnlyList<Observation> Observations,
    IReadOnlyList<string> Unknowns,
    IReadOnlyList<string> Warnings)
{
    /// <summary>How much observation text the learning prompt carries at most.</summary>
    public const int MaxPromptChars = 6000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    /// <summary>True when the screenshots said anything at all.</summary>
    public bool HasContent => Observations.Count > 0 || Unknowns.Count > 0;

    /// <summary>The observations as the learning prompt shows them, in order, bounded to
    /// <see cref="MaxPromptChars"/> (later lines are dropped, with a note, rather than cut mid-line).</summary>
    public string ToPromptText()
    {
        var text = new StringBuilder();
        var dropped = 0;
        foreach (var line in Observations.Select(Line).Concat(Unknowns.Select(u => "Not visible: " + u)))
        {
            if (text.Length + line.Length + 1 > MaxPromptChars - 60)
            {
                dropped++;
                continue;
            }
            text.Append(line).Append('\n');
        }
        if (dropped > 0)
            text.Append($"({dropped} more lines left out to keep this short.)\n");
        return text.ToString().TrimEnd();
    }

    /// <summary>One observation as a line: "[s2, s3] observed filter: … (suggests: …)".</summary>
    public static string Line(Observation o)
    {
        var line = $"[{string.Join(", ", o.FrameIds)}] {(o.Certainty == ObservationCertainty.Observed ? "observed" : "inferred")} {o.Operation}: {o.Evidence}";
        return o.Hypothesis is { Length: > 0 } h ? $"{line} (suggests: {h})" : line;
    }

    /// <summary>What is kept with a learned skill (observations.json).</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
