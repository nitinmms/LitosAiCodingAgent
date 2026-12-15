using System.Text.Json;

namespace Litos.Office.Learning;

/// <summary>
/// Reads one batch's reply about screenshots (Watching design §4), as tolerantly and as
/// suspiciously as <see cref="LearningReply"/> reads the learning reply: only this batch's frame
/// ids are kept, every string is sanitized and capped, and anything unreadable gives null so the
/// caller can say the batch was skipped. Nothing here is ever executed or turned into a rule.
/// </summary>
public static class ObservationReply
{
    public const int MaxObservations = 12;
    public const int MaxUnknowns = 5;

    public sealed record Parsed(IReadOnlyList<Observation> Observations, IReadOnlyList<string> Unknowns);

    public static Parsed? Parse(string? raw, IReadOnlyCollection<string> frameIds)
    {
        var json = LearningReply.ExtractObject(raw);
        if (json is null)
            return null;

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var observations = new List<Observation>();
        if (root.TryGetProperty("observations", out var listed) && listed.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in listed.EnumerateArray())
            {
                if (observations.Count >= MaxObservations)
                    break;
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var frames = FrameIds(item, frameIds);
                var evidence = Text(item, "evidence", 240);
                if (frames.Count == 0 || evidence.Length == 0)
                    continue;
                var operation = Text(item, "operation", 40) is { Length: > 0 } op ? op : "step";
                var hypothesis = Text(item, "hypothesis", 200);
                var certainty = string.Equals(Text(item, "certainty", 20), "observed", StringComparison.OrdinalIgnoreCase)
                    ? ObservationCertainty.Observed
                    : ObservationCertainty.Inferred;
                observations.Add(new Observation(frames, operation, evidence, hypothesis.Length > 0 ? hypothesis : null, certainty));
            }
        }

        var unknowns = new List<string>();
        if (root.TryGetProperty("unknowns", out var open) && open.ValueKind == JsonValueKind.Array)
            foreach (var item in open.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String))
            {
                if (unknowns.Count >= MaxUnknowns)
                    break;
                var text = UntrustedText.Sanitize(item.GetString(), 200);
                if (text.Length > 0)
                    unknowns.Add(text);
            }

        return new Parsed(observations, unknowns);
    }

    /// <summary>The frame ids an observation cites, keeping only ids in this batch, in the batch's
    /// spelling, without repeats. Accepts "frameIds" (the asked-for name) or "frames".</summary>
    private static List<string> FrameIds(JsonElement item, IReadOnlyCollection<string> allowed)
    {
        var result = new List<string>();
        foreach (var name in new[] { "frameIds", "frames" })
        {
            if (!item.TryGetProperty(name, out var ids))
                continue;
            IEnumerable<JsonElement> values = ids.ValueKind switch
            {
                JsonValueKind.Array => ids.EnumerateArray(),
                JsonValueKind.String => [ids],
                _ => [],
            };
            foreach (var value in values.Where(v => v.ValueKind == JsonValueKind.String))
            {
                var id = allowed.FirstOrDefault(a => string.Equals(a, value.GetString()?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (id is not null && !result.Contains(id))
                    result.Add(id);
            }
        }
        return result;
    }

    private static string Text(JsonElement element, string property, int max) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? UntrustedText.Sanitize(value.GetString(), max)
            : "";
}
