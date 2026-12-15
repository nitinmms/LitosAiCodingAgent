using System.Text.Json;

namespace Litos.Office.Learning;

/// <param name="Seen">What a screenshot showed about this decision, as the model put it (sanitized,
/// display only): it never changes the selection and never answers the question.</param>
public sealed record LearningQuestion(string SlotId, string Text, IReadOnlyList<string> OptionIds, string? Seen = null);

/// <summary>What the model contributed, after Litos checked it: names and prose only, a selection
/// restricted to real candidate ids, and questions only about ambiguous decisions.</summary>
public sealed record LearningDraft(
    string SkillName,
    string Title,
    string Description,
    string Objective,
    IReadOnlyDictionary<string, string> Selection,
    IReadOnlyList<LearningQuestion> Questions,
    IReadOnlyList<string> Assumptions,
    IReadOnlyList<string> Warnings,
    bool UsedFallback);

/// <summary>
/// Reads the model's reply (design §2 LearningReply). Nothing in it is trusted: unknown decision or
/// candidate ids are dropped, names are slugged, text is cleaned and capped, and every ambiguous
/// decision gets a question whether or not the model wrote one. An unusable reply — or no reply —
/// gives a draft built from Litos's own choices, so learning never dead-ends on the model.
/// </summary>
public static class LearningReply
{
    public const int MaxQuestions = 3;
    public const int MaxAssumptions = 8;

    public static LearningDraft Parse(string? raw, CandidateSet set, string fallbackName)
    {
        var json = ExtractObject(raw);
        if (json is null)
            return Fallback(set, fallbackName, "The model's reply couldn't be read, so Litos used its own choices.");

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Fallback(set, fallbackName, "The model's reply couldn't be read, so Litos used its own choices.");
        }
        if (root.ValueKind != JsonValueKind.Object)
            return Fallback(set, fallbackName, "The model's reply couldn't be read, so Litos used its own choices.");

        var warnings = new List<string>();
        var name = SkillNames.From(Text(root, "skillName", 80), NameFromFile(fallbackName));
        var title = Text(root, "title", 80) is { Length: > 0 } t ? t : Title(fallbackName);
        var description = Text(root, "description", 300) is { Length: > 0 } d ? d : DefaultDescription(set);
        var objective = Text(root, "objective", 300) is { Length: > 0 } o ? o : description;

        var selection = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("selection", out var chosen) && chosen.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in chosen.EnumerateObject())
            {
                var slot = set.Slot(property.Name);
                var id = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                if (slot is null || id is null || slot.Options.All(option => option.Id != id))
                {
                    warnings.Add($"The model chose \"{UntrustedText.Sanitize(id ?? "?", 40)}\" for \"{UntrustedText.Sanitize(property.Name, 40)}\", which isn't one of Litos's options; it was ignored.");
                    continue;
                }
                selection[slot.SlotId] = id;
            }
        }

        var questions = new List<LearningQuestion>();
        if (root.TryGetProperty("questions", out var asked) && asked.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in asked.EnumerateArray())
            {
                if (questions.Count >= MaxQuestions || item.ValueKind != JsonValueKind.Object)
                    break;
                var slotId = Text(item, "decision", 80);
                var text = Text(item, "text", 200);
                var slot = slotId is null ? null : set.Slot(slotId);
                if (slot is null || !slot.Ambiguous || string.IsNullOrWhiteSpace(text) || questions.Any(q => q.SlotId == slot.SlotId))
                    continue;
                var seen = Text(item, "seen", 200);
                questions.Add(new LearningQuestion(slot.SlotId, text, slot.Options.Select(option => option.Id).ToList(),
                    string.IsNullOrWhiteSpace(seen) ? null : seen));
            }
        }
        AddMissingQuestions(set, questions);

        var assumptions = new List<string>();
        if (root.TryGetProperty("assumptions", out var listed) && listed.ValueKind == JsonValueKind.Array)
            foreach (var item in listed.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String))
            {
                if (assumptions.Count >= MaxAssumptions)
                    break;
                var text = UntrustedText.Sanitize(item.GetString(), 200);
                if (text.Length > 0)
                    assumptions.Add(text);
            }

        return new LearningDraft(name, title, description, objective, selection, questions, assumptions, warnings, false);
    }

    /// <summary>The draft Litos makes on its own: preferred candidates, a name from the example's
    /// file name, and one question per ambiguous decision.</summary>
    public static LearningDraft Fallback(CandidateSet set, string fallbackName, string? reason = null)
    {
        var questions = new List<LearningQuestion>();
        AddMissingQuestions(set, questions);
        return new LearningDraft(
            NameFromFile(fallbackName),
            Title(fallbackName),
            DefaultDescription(set),
            DefaultDescription(set),
            set.PreferredSelection(),
            questions,
            [],
            reason is null ? [] : [reason],
            true);
    }

    private static void AddMissingQuestions(CandidateSet set, List<LearningQuestion> questions)
    {
        foreach (var slot in set.Slots.Where(s => s.Ambiguous && questions.All(q => q.SlotId != s.SlotId)))
            questions.Add(new LearningQuestion(slot.SlotId, slot.Kind switch
            {
                SlotKind.Filter => "The example fits more than one rule for which rows to keep. Which one did you use?",
                SlotKind.Aggregate => $"More than one calculation gives the example's \"{slot.Key}\". Which one is right?",
                _ => $"Which option is right for \"{slot.Title}\"?",
            }, slot.Options.Select(o => o.Id).ToList()));
    }

    /// <summary>"Sales_Final.xlsx" → "sales-final".</summary>
    private static string NameFromFile(string fileName) => SkillNames.From(Path.GetFileNameWithoutExtension(fileName));

    private static string DefaultDescription(CandidateSet set) => set.Mode == LearningMode.Aggregate
        ? $"Builds the report of {string.Join(", ", set.ExampleColumns)} from a new workbook, using the rules learned from the example."
        : $"Picks out the rows and columns ({string.Join(", ", set.ExampleColumns)}) learned from the example.";

    private static string Title(string fallbackName)
    {
        var words = Path.GetFileNameWithoutExtension(fallbackName).Replace('_', ' ').Replace('-', ' ').Trim();
        var title = UntrustedText.Sanitize(words, 80);
        return title.Length == 0 ? "Learned workflow" : char.ToUpperInvariant(title[0]) + title[1..];
    }

    private static string? Text(JsonElement element, string property, int max) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? UntrustedText.Sanitize(value.GetString(), max)
            : null;

    /// <summary>The outermost JSON object in a reply, tolerating a code fence or prose around it.</summary>
    internal static string? ExtractObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        return start >= 0 && end > start ? raw[start..(end + 1)] : null;
    }
}
