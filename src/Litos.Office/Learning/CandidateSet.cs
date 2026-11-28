using Litos.Office.Plan;

namespace Litos.Office.Learning;

/// <summary>Aggregate: the example groups and totals the source (one row per Region). RowSubset:
/// the example is some of the source's rows, with some of its columns.</summary>
public enum LearningMode { Aggregate, RowSubset }

/// <summary>Field: where a value in a Word report's text comes from (Word design §3 FieldInference).</summary>
public enum SlotKind { Filter, Aggregate, Sort, Field }

/// <summary>What choosing a candidate puts into the plan.</summary>
public abstract record Choice;

/// <summary>Which rows to keep (no steps = all rows). <paramref name="Measures"/> are, for each
/// numeric example column, the totals that reproduce it with exactly these rows kept.</summary>
public sealed record FilterChoice(
    IReadOnlyList<FilterStep> Steps,
    IReadOnlyDictionary<string, IReadOnlyList<AggregateSpec>> Measures) : Choice;

/// <summary>How one numeric example column is worked out (As = the example column's name).</summary>
public sealed record AggregateChoice(AggregateSpec Aggregate) : Choice;

/// <summary>The report's row order; null keeps the order groups or rows first appear in.</summary>
public sealed record SortChoice(SortStep? Sort) : Choice;

/// <summary>Where a report field's value comes from, and how it is written. A fixed source keeps
/// the example's own text.</summary>
public sealed record FieldChoice(ScalarSource Source, Data.NumberFormat? Number = null, Data.DateFormat? Date = null) : Choice;

/// <param name="Evidence">Why Litos thinks this, in words a person can check against the files
/// ("keeps 3 of 4 rows; every row left out has Status = Cancelled").</param>
public sealed record Candidate(string Id, string Description, string Evidence, Choice Choice);

/// <summary>One decision the review screen shows. <paramref name="Ambiguous"/> means the examples
/// fit more than one option that would behave differently on new data: the user must choose.</summary>
public sealed record CandidateSlot(
    SlotKind Kind,
    string Key,
    string Title,
    IReadOnlyList<Candidate> Options,
    string PreferredId,
    bool Ambiguous)
{
    public string SlotId => $"{Kind.ToString().ToLowerInvariant()}:{Key}";

    public Candidate Preferred => Options.Single(o => o.Id == PreferredId);
}

/// <summary>An example column and the source column it comes from.</summary>
public sealed record ColumnLink(string ExampleColumn, string SourceColumn);

/// <summary>
/// Everything Litos worked out from the two files, before any model is asked (design §2
/// CandidateInference). If <see cref="Blockers"/> is not empty the skill can't be learned and no
/// model call is made.
/// </summary>
public sealed record CandidateSet(
    LearningMode Mode,
    IReadOnlyList<ColumnLink> Links,
    IReadOnlyList<string> ExampleColumns,
    IReadOnlyList<CandidateSlot> Slots,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Notes,
    bool ExampleHasTotal,
    string? TotalLabel,
    IReadOnlyDictionary<string, IReadOnlyList<string>> KnownValues)
{
    public bool CanLearn => Blockers.Count == 0 && Slots.Count > 0;

    public CandidateSlot? Slot(string slotId) => Slots.FirstOrDefault(s => s.SlotId == slotId);

    /// <summary>The choice Litos would make for every slot.</summary>
    public IReadOnlyDictionary<string, string> PreferredSelection() =>
        Slots.ToDictionary(s => s.SlotId, s => s.PreferredId, StringComparer.Ordinal);

    /// <summary>This set with the row rule <paramref name="filterId"/> preferred, and each number's
    /// options rebuilt from what fits with exactly those rows — what the review shows after the
    /// user picks a different rule.</summary>
    public CandidateSet WithFilter(string filterId)
    {
        var filterSlot = Slots.FirstOrDefault(s => s.Kind == SlotKind.Filter);
        if (filterSlot?.Options.FirstOrDefault(o => o.Id == filterId)?.Choice is not FilterChoice filter)
            return this;

        var slots = Slots.Select(slot =>
        {
            if (slot.Kind == SlotKind.Filter)
                return slot with { PreferredId = filterId };
            if (slot.Kind != SlotKind.Aggregate || !filter.Measures.TryGetValue(slot.Key, out var fits) || fits.Count == 0)
                return slot;
            var options = fits.Take(4).Select((a, i) => new Candidate($"a{i + 1}", PlanAssembler.Describe(a),
                $"{PlanAssembler.Describe(a)} for each group matches every \"{a.As}\" in the example.", new AggregateChoice(a))).ToList();
            return slot with { Options = options, PreferredId = options[0].Id, Ambiguous = options.Count > 1 };
        }).ToList();
        return this with { Slots = slots };
    }

    public static CandidateSet Blocked(IReadOnlyList<string> exampleColumns, params string[] blockers) =>
        new(LearningMode.Aggregate, [], exampleColumns, [], blockers, [], false, null,
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));
}
