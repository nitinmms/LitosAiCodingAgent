using System.Globalization;
using Litos.Office.Data;
using Litos.Office.Plan;
using SortKey = Litos.Office.Plan.SortKey;

namespace Litos.Office.Learning;

public sealed record InferenceLimits(
    int MaxDistinctForEquality = 20,
    int MaxThresholds = 20,
    int MaxPairSingles = 30,
    int MaxPairs = 400,
    decimal Tolerance = 0.005m,
    int MaxOptions = 4,
    int MaxFields = Plan.PlanValidator.MaxFields);

/// <summary>
/// Works out, from the actual rows, which rules turn the source into the completed example (design
/// §2 CandidateInference, user decision: deterministic local inference, the model only chooses).
/// Every candidate is checked against the example before it is offered: a filter is only a
/// candidate if, with exactly those rows kept, grouping and totalling reproduce every group and
/// every number of the example. When more than one rule fits and they would behave differently on
/// new data, the slot is marked ambiguous and the user is asked. When nothing fits — rows vanished
/// with no common reason — that is a blocker, not a guess.
/// </summary>
public static class CandidateInference
{
    private static readonly string[] HintWords = ["status", "state", "type", "kind", "category", "stage"];

    public static CandidateSet Infer(Table source, Table example, CellValue[]? exampleTotal, InferenceLimits? limits = null)
    {
        limits ??= new InferenceLimits();
        var exampleColumns = example.Columns.Select(c => c.Name).ToList();
        if (example.Rows.Count == 0)
            return CandidateSet.Blocked(exampleColumns, "The completed example has no rows below its headings.");
        if (source.Rows.Count == 0)
            return CandidateSet.Blocked(exampleColumns, "The original file has no rows below its headings.");

        var totalLabel = exampleTotal?.FirstOrDefault(c => c.Kind == CellKind.Text).Text;
        var known = KnownValues(source);
        var filters = GenerateFilters(source, limits);

        var subset = TryRowSubset(source, example, filters, limits);
        if (subset is not null)
            return subset with { ExampleHasTotal = exampleTotal is not null, TotalLabel = totalLabel, KnownValues = known };

        var aggregate = TryAggregate(source, example, filters, limits, out var blocker);
        if (aggregate is null)
            return CandidateSet.Blocked(exampleColumns, blocker!);
        return aggregate with { ExampleHasTotal = exampleTotal is not null, TotalLabel = totalLabel, KnownValues = known };
    }

    // ---- filters --------------------------------------------------------------------------------

    /// <param name="Score">How natural the numbers are with these rows kept: 0 when every measure
    /// is a total or a count, higher for averages, then largest/smallest. Ranked before anything
    /// else, so "leave out Cancelled, total Amount" beats "all rows, largest Amount".</param>
    internal sealed record FilterCandidate(IReadOnlyList<FilterStep> Steps, bool[] Mask, int Terms, int OperatorRank, int HintRank, int ColumnOrder, string Description, int Score = 0)
    {
        public string MaskKey { get; } = new(Mask.Select(m => m ? '1' : '0').ToArray());

        public string ColumnsKey => string.Join('|', Steps.Select(s => s.Column).Distinct().Order(StringComparer.Ordinal));

        public (int, int, int, int, int) Rank => (Score, Terms, OperatorRank, HintRank, ColumnOrder);
    }

    internal static List<FilterCandidate> GenerateFilters(Table source, InferenceLimits limits)
    {
        var result = new List<FilterCandidate>();
        for (var c = 0; c < source.Columns.Count; c++)
        {
            var column = source.Columns[c];
            var name = column.Name;
            var hint = HintWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 0 : 1;
            var cells = source.ColumnValues(c).ToArray();

            if (column.Type is ColumnType.Text or ColumnType.Bool)
            {
                var values = cells.Where(v => !v.IsEmpty).Select(v => v.ToDisplay().Trim()).Distinct(StringComparer.Ordinal).ToList();
                if (values.Count < 2 || values.Count > limits.MaxDistinctForEquality)
                    continue;
                foreach (var value in values)
                {
                    var hits = cells.Select(v => !v.IsEmpty && v.ToDisplay().Trim() == value).ToArray();
                    result.Add(new FilterCandidate([new FilterStep(name, FilterOperator.Equals, FilterValueType.Text, Value: value)],
                        hits, 1, 0, hint, c, $"Only rows where {name} is {value}"));
                    result.Add(new FilterCandidate([new FilterStep(name, FilterOperator.NotEquals, FilterValueType.Text, Value: value)],
                        hits.Select(h => !h).ToArray(), 1, 1, hint, c, $"Leave out rows where {name} is {value}"));
                }
            }
            else if (column.Type is ColumnType.Number or ColumnType.Date)
            {
                var isDate = column.Type == ColumnType.Date;
                var ordered = cells.Where(v => !v.IsEmpty).Select(v => v).Distinct().OrderBy(v => v, CellComparerAscending).ToList();
                if (ordered.Count < 2)
                    continue;
                var step = Math.Max(1, ordered.Count / limits.MaxThresholds);
                for (var i = 0; i < ordered.Count; i += step)
                {
                    var threshold = ordered[i];
                    var literal = isDate ? threshold.Date!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : threshold.ToDisplay();
                    var type = isDate ? FilterValueType.Date : FilterValueType.Number;
                    bool[] Compare(Func<int, bool> keep) => cells.Select(v => !v.IsEmpty && v.Kind == threshold.Kind && keep(Comparer(v, threshold))).ToArray();
                    if (i > 0)
                        result.Add(new FilterCandidate([new FilterStep(name, FilterOperator.Gte, type, Value: literal)], Compare(x => x >= 0), 1, 2, hint, c,
                            $"Only rows where {name} is {(isDate ? "on or after" : "at least")} {literal}"));
                    if (i < ordered.Count - 1)
                        result.Add(new FilterCandidate([new FilterStep(name, FilterOperator.Lte, type, Value: literal)], Compare(x => x <= 0), 1, 2, hint, c,
                            $"Only rows where {name} is {(isDate ? "on or before" : "at most")} {literal}"));
                }
            }
        }

        // A rule that drops nothing in the source isn't a rule the example can show.
        return result.Where(f => f.Mask.Contains(false) && f.Mask.Contains(true)).ToList();
    }

    private static readonly IComparer<CellValue> CellComparerAscending = Exec.CellComparer.Ascending;

    private static int Comparer(CellValue a, CellValue b) => CellComparerAscending.Compare(a, b);

    private static FilterCandidate AllRows(Table source) =>
        new([], Enumerable.Repeat(true, source.Rows.Count).ToArray(), 0, 0, 0, -1, "All rows");

    /// <summary>Two single rules combined with AND. Two "leave out" rules on one column become one
    /// "leave out any of" rule.</summary>
    private static FilterCandidate? Combine(FilterCandidate a, FilterCandidate b)
    {
        var mask = a.Mask.Zip(b.Mask, (x, y) => x && y).ToArray();
        if (!mask.Contains(true))
            return null;
        var sa = a.Steps[0];
        var sb = b.Steps[0];
        if (sa.Column == sb.Column)
        {
            if (sa.Operator == FilterOperator.NotEquals && sb.Operator == FilterOperator.NotEquals)
                return new FilterCandidate([new FilterStep(sa.Column, FilterOperator.NotIn, FilterValueType.Text, Values: [sa.Value!, sb.Value!])],
                    mask, 1, 1, Math.Min(a.HintRank, b.HintRank), a.ColumnOrder, $"Leave out rows where {sa.Column} is {sa.Value} or {sb.Value}");
            if (sa.ValueType != FilterValueType.Text && sa.Operator != sb.Operator)
                return new FilterCandidate([sa, sb], mask, 2, 2, a.HintRank, a.ColumnOrder, $"{a.Description} and {Lower(b.Description)}");
            return null;
        }
        var first = a.ColumnOrder <= b.ColumnOrder ? a : b;
        var second = ReferenceEquals(first, a) ? b : a;
        return new FilterCandidate([first.Steps[0], second.Steps[0]], mask, 2,
            Math.Max(a.OperatorRank, b.OperatorRank), Math.Min(a.HintRank, b.HintRank), first.ColumnOrder,
            $"{first.Description}, and {Lower(second.Description)}");
    }

    private static string Lower(string text) => text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..];

    // ---- row subset -----------------------------------------------------------------------------

    private static CandidateSet? TryRowSubset(Table source, Table example, List<FilterCandidate> filters, InferenceLimits limits)
    {
        var links = new List<ColumnLink>();
        var indexes = new List<int>();
        foreach (var column in example.Columns)
        {
            var index = source.IndexOfIgnoreCase(column.Name);
            if (index < 0 || !Compatible(source.Columns[index].Type, column.Type))
                return null;
            links.Add(new ColumnLink(column.Name, source.Columns[index].Name));
            indexes.Add(index);
        }
        if (example.Rows.Count > source.Rows.Count)
            return null;

        var wanted = example.Rows.Select(RowKey).Order(StringComparer.Ordinal).ToList();
        int? Fits(bool[] mask) =>
            source.Rows.Where((_, i) => mask[i]).Select(r => RowKey(indexes.Select(i => r[i]).ToArray())).Order(StringComparer.Ordinal).SequenceEqual(wanted, StringComparer.Ordinal)
                ? 0
                : null;

        var viable = Search(source, filters, limits, Fits);
        if (viable.Count == 0)
            return null;

        var (filterSlot, behind) = FilterSlot(source, viable, limits, _ => new Dictionary<string, IReadOnlyList<AggregateSpec>>(StringComparer.Ordinal));
        var kept = source.Rows.Where((_, i) => behind[0].Mask[i]).Select(r => indexes.Select(i => r[i]).ToArray()).ToList();
        var sortSlot = SortSlot(example, kept, links.Select(l => l.SourceColumn).ToList(), links, [], isAggregate: false, out var sortNote);

        var notes = new List<string>();
        if (sortNote is not null)
            notes.Add(sortNote);
        return new CandidateSet(LearningMode.RowSubset, links, example.Columns.Select(c => c.Name).ToList(), [filterSlot, sortSlot],
            [], notes, false, null, new Dictionary<string, IReadOnlyList<string>>());
    }

    private static bool Compatible(ColumnType source, ColumnType example) =>
        source == example || example == ColumnType.Empty || (source == ColumnType.Mixed && example is ColumnType.Text or ColumnType.Number);

    private static string RowKey(CellValue[] cells) => string.Join('\u001F', cells.Select(c => c.ToDisplay().Trim()));

    // ---- aggregate ------------------------------------------------------------------------------

    private static CandidateSet? TryAggregate(Table source, Table example, List<FilterCandidate> filters, InferenceLimits limits, out string? blocker)
    {
        blocker = null;
        var keyColumns = example.Columns.Where(c => c.Type != ColumnType.Number).ToList();
        var measureColumns = example.Columns.Where(c => c.Type == ColumnType.Number).ToList();
        if (measureColumns.Count == 0)
        {
            blocker = "The completed example isn't some of the original rows, and it has no totals or counts. Litos can learn reports that keep rows, or that group and total them.";
            return null;
        }
        if (keyColumns.Count == 0)
        {
            blocker = "The completed example has only numbers, so Litos can't tell what each row stands for.";
            return null;
        }

        var links = new List<ColumnLink>();
        var keySourceIndexes = new List<int>();
        foreach (var key in keyColumns)
        {
            var exampleIndex = example.IndexOf(key.Name);
            var values = example.ColumnValues(exampleIndex).Select(v => v.ToDisplay().Trim()).ToHashSet(StringComparer.Ordinal);
            var index = source.IndexOfIgnoreCase(key.Name);
            if (index < 0 || !values.IsSubsetOf(source.ColumnValues(index).Select(v => v.ToDisplay().Trim())))
                index = Enumerable.Range(0, source.Columns.Count)
                    .FirstOrDefault(i => values.IsSubsetOf(source.ColumnValues(i).Select(v => v.ToDisplay().Trim())), -1);
            if (index < 0)
            {
                blocker = $"Litos can't tell where the example's \"{key.Name}\" column comes from: its values aren't in any column of the original.";
                return null;
            }
            links.Add(new ColumnLink(key.Name, source.Columns[index].Name));
            keySourceIndexes.Add(index);
        }

        var exampleKeyIndexes = keyColumns.Select(k => example.IndexOf(k.Name)).ToArray();
        var expected = new Dictionary<string, CellValue[]>(StringComparer.Ordinal);
        foreach (var row in example.Rows)
        {
            var key = RowKey(exampleKeyIndexes.Select(i => row[i]).ToArray());
            if (exampleKeyIndexes.Any(i => row[i].IsEmpty) || !expected.TryAdd(key, row))
            {
                blocker = $"The completed example has {(exampleKeyIndexes.Any(i => row[i].IsEmpty) ? "a row with a blank" : "two rows for the same")} {string.Join(" / ", keyColumns.Select(k => k.Name))}, so it can't be a grouped total.";
                return null;
            }
        }

        var numericSource = Enumerable.Range(0, source.Columns.Count).Where(i => source.Columns[i].Type == ColumnType.Number)
            // A same-named source column is the likeliest input for a measure, so it is tried first.
            .OrderBy(i => measureColumns.Any(m => string.Equals(m.Name, source.Columns[i].Name, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
            .ToList();

        Dictionary<string, IReadOnlyList<AggregateSpec>>? Measures(bool[] mask)
        {
            var groups = new Dictionary<string, List<CellValue[]>>(StringComparer.Ordinal);
            for (var r = 0; r < source.Rows.Count; r++)
            {
                if (!mask[r])
                    continue;
                var row = source.Rows[r];
                if (keySourceIndexes.Any(i => row[i].IsEmpty))
                    return null;
                var key = RowKey(keySourceIndexes.Select(i => row[i]).ToArray());
                if (!groups.TryGetValue(key, out var list))
                    groups[key] = list = [];
                list.Add(row);
            }
            if (groups.Count != expected.Count || !groups.Keys.All(expected.ContainsKey))
                return null;

            var measures = new Dictionary<string, IReadOnlyList<AggregateSpec>>(StringComparer.Ordinal);
            foreach (var measure in measureColumns)
            {
                var exampleIndex = example.IndexOf(measure.Name);
                if (expected.Values.Any(r => r[exampleIndex].Kind != CellKind.Number))
                    return null;
                var options = new List<AggregateSpec>();
                bool AllMatch(Func<List<CellValue[]>, decimal?> compute) =>
                    groups.All(g => compute(g.Value) is { } value && Math.Abs(value - expected[g.Key][exampleIndex].Number!.Value) <= limits.Tolerance);

                foreach (var n in numericSource)
                {
                    if (groups.Values.Any(rows => rows.Any(r => r[n].Kind != CellKind.Number)))
                        continue;
                    var column = source.Columns[n].Name;
                    decimal[] Values(List<CellValue[]> rows) => rows.Select(r => r[n].Number!.Value).ToArray();
                    if (AllMatch(rows => Values(rows).Sum()))
                        options.Add(new AggregateSpec(AggregateFunction.Sum, measure.Name, column));
                    if (AllMatch(rows => Values(rows).Average()))
                        options.Add(new AggregateSpec(AggregateFunction.Avg, measure.Name, column));
                    if (AllMatch(rows => Values(rows).Max()))
                        options.Add(new AggregateSpec(AggregateFunction.Max, measure.Name, column));
                    if (AllMatch(rows => Values(rows).Min()))
                        options.Add(new AggregateSpec(AggregateFunction.Min, measure.Name, column));
                }
                if (AllMatch(rows => rows.Count))
                    options.Add(new AggregateSpec(AggregateFunction.Count, measure.Name));
                if (options.Count == 0)
                    return null;
                // Stable: within a rank, a same-named column still comes first.
                measures[measure.Name] = options.OrderBy(o => FunctionRank(o.Function)).ToList();
            }
            return measures;
        }

        var measuresByMask = new Dictionary<string, Dictionary<string, IReadOnlyList<AggregateSpec>>?>(StringComparer.Ordinal);
        int? Fits(bool[] mask)
        {
            var key = new string(mask.Select(m => m ? '1' : '0').ToArray());
            if (!measuresByMask.TryGetValue(key, out var measures))
                measuresByMask[key] = measures = Measures(mask);
            return measures?.Values.Sum(options => FunctionRank(options[0].Function));
        }

        var viable = Search(source, filters, limits, Fits);
        if (viable.Count == 0)
        {
            blocker = Explain(source, keySourceIndexes, expected.Count);
            return null;
        }

        var (filterSlot, behind) = FilterSlot(source, viable, limits, f => measuresByMask[f.MaskKey]!);
        var preferredMeasures = measuresByMask[behind[0].MaskKey]!;
        var slots = new List<CandidateSlot> { filterSlot };
        foreach (var measure in measureColumns)
            slots.Add(AggregateSlot(measure.Name, preferredMeasures[measure.Name]));

        // Sorting is decided on the groups as the example shows them.
        var groupOrder = source.Rows.Where((_, i) => behind[0].Mask[i])
            .Select(r => keySourceIndexes.Select(i => r[i]).ToArray())
            .DistinctBy(RowKey).ToList();
        var sortSlot = SortSlot(example, groupOrder, links.Select(l => l.SourceColumn).ToList(), links,
            measureColumns.Select(m => m.Name).ToList(), isAggregate: true, out var sortNote);
        slots.Add(sortSlot);

        var notes = new List<string>();
        if (sortNote is not null)
            notes.Add(sortNote);
        return new CandidateSet(LearningMode.Aggregate, links, example.Columns.Select(c => c.Name).ToList(), slots, [], notes, false, null,
            new Dictionary<string, IReadOnlyList<string>>());
    }

    /// <summary>Why nothing fitted, in terms of what the user can see.</summary>
    private static string Explain(Table source, List<int> keyIndexes, int exampleGroups)
    {
        var sourceGroups = source.Rows.Select(r => RowKey(keyIndexes.Select(i => r[i]).ToArray())).Distinct(StringComparer.Ordinal).Count();
        return sourceGroups < exampleGroups
            ? "The completed example has groups that aren't in the original file."
            : "Litos couldn't find a rule that turns the original into the example: some rows were left out or numbers changed with no common reason "
              + "Litos can see (for example rows removed by hand). Litos can't learn manual edits yet.";
    }

    // ---- search ---------------------------------------------------------------------------------

    /// <summary>Ranks how ordinary a way of working out a number is.</summary>
    private static int FunctionRank(AggregateFunction function) => function switch
    {
        AggregateFunction.Sum or AggregateFunction.Count => 0,
        AggregateFunction.Avg => 1,
        _ => 2,
    };

    /// <summary>All rows and every single rule, then — only if nothing yet explains the example
    /// with plain totals and counts — pairs of rules. <paramref name="score"/> returns null when a
    /// candidate doesn't reproduce the example. Result in rank order.</summary>
    private static List<FilterCandidate> Search(Table source, List<FilterCandidate> filters, InferenceLimits limits, Func<bool[], int?> score)
    {
        var viable = new List<FilterCandidate>();
        void Try(FilterCandidate candidate)
        {
            if (score(candidate.Mask) is { } s)
                viable.Add(candidate with { Score = s });
        }

        Try(AllRows(source));
        foreach (var filter in filters)
            Try(filter);

        if (!viable.Any(v => v.Score == 0))
        {
            var singles = filters.OrderBy(f => f.Rank).Take(limits.MaxPairSingles).ToList();
            var tried = 0;
            for (var i = 0; i < singles.Count && tried < limits.MaxPairs; i++)
                for (var j = i + 1; j < singles.Count && tried < limits.MaxPairs; j++)
                {
                    tried++;
                    if (Combine(singles[i], singles[j]) is { } pair)
                        Try(pair);
                }
        }

        return viable.OrderBy(f => f.Rank).ToList();
    }

    // ---- slots ----------------------------------------------------------------------------------

    /// <summary>The filter slot, and the candidates behind its options (same order), so callers use
    /// the preferred option's rows without matching options back up.</summary>
    private static (CandidateSlot Slot, List<FilterCandidate> Behind) FilterSlot(Table source, List<FilterCandidate> viable, InferenceLimits limits,
        Func<FilterCandidate, IReadOnlyDictionary<string, IReadOnlyList<AggregateSpec>>> measures)
    {
        // The same rows kept by the same column (Status = Completed vs Status ≠ Cancelled when only
        // those two exist) is one rule: keep the better-ranked wording. A different column, or a
        // different set of rows, is a different rule the user has to choose between.
        var distinct = viable
            .GroupBy(f => (f.MaskKey, f.ColumnsKey))
            .Select(g => g.OrderBy(f => f.Rank).First())
            .OrderBy(f => f.Rank)
            .Take(limits.MaxOptions)
            .ToList();

        var options = distinct.Select((f, i) => new Candidate($"f{i + 1}", f.Description, Evidence(source, f), new FilterChoice(f.Steps, measures(f)))).ToList();
        return (new CandidateSlot(SlotKind.Filter, "rows", "Which rows go into the report", options, options[0].Id, options.Count > 1), distinct);
    }

    private static string Evidence(Table source, FilterCandidate filter)
    {
        var kept = filter.Mask.Count(m => m);
        var total = filter.Mask.Length;
        if (kept == total)
            return $"Keeps all {total} rows.";
        var text = $"Keeps {kept} of {total} rows";
        var column = filter.Steps.Count == 1 ? source.IndexOf(filter.Steps[0].Column) : -1;
        if (column >= 0)
        {
            var dropped = source.Rows.Where((_, i) => !filter.Mask[i]).Select(r => r[column].ToDisplay().Trim()).Distinct(StringComparer.Ordinal).ToList();
            if (dropped.Count is > 0 and <= 3 && filter.Steps[0].ValueType == FilterValueType.Text)
                text += $"; every row left out has {filter.Steps[0].Column} = {string.Join(" or ", dropped)}";
        }
        return text + ".";
    }

    private static CandidateSlot AggregateSlot(string measure, IReadOnlyList<AggregateSpec> options)
    {
        var candidates = options.Take(4).Select((a, i) => new Candidate($"a{i + 1}", Describe(a), Explain(a), new AggregateChoice(a))).ToList();
        // Sum and average of the same column can both fit when every group has one row; that would
        // behave differently next month, so it is a question. Several columns fitting likewise.
        return new CandidateSlot(SlotKind.Aggregate, measure, $"How \"{measure}\" is worked out", candidates, candidates[0].Id, candidates.Count > 1);
    }

    private static string Describe(AggregateSpec a) => a.Function switch
    {
        AggregateFunction.Sum => $"Total of {a.Column}",
        AggregateFunction.Avg => $"Average of {a.Column}",
        AggregateFunction.Max => $"Largest {a.Column}",
        AggregateFunction.Min => $"Smallest {a.Column}",
        _ => "Number of rows",
    };

    private static string Explain(AggregateSpec a) =>
        $"{Describe(a)} for each group matches every \"{a.As}\" in the example.";

    /// <summary>Sort options that reproduce the example's row order. "As they first appear" only
    /// counts when the kept rows really come in that order.</summary>
    private static CandidateSlot SortSlot(Table example, List<CellValue[]> firstAppearance, List<string> keySourceColumns,
        List<ColumnLink> links, List<string> measures, bool isAggregate, out string? note)
    {
        note = null;
        var exampleOrder = example.Rows.Select(r => RowKey(links.Select(l => r[example.IndexOf(l.ExampleColumn)]).ToArray())).ToList();
        var options = new List<Candidate>();

        bool Matches(Func<IEnumerable<CellValue[]>, IEnumerable<CellValue[]>> order) =>
            order(example.Rows).Select(r => RowKey(links.Select(l => r[example.IndexOf(l.ExampleColumn)]).ToArray())).SequenceEqual(exampleOrder, StringComparer.Ordinal);

        var first = links[0];
        var firstIndex = example.IndexOf(first.ExampleColumn);
        if (Matches(rows => rows.OrderBy(r => r[firstIndex], Exec.CellComparer.Ascending)))
            options.Add(new Candidate("s-key-asc", $"{first.ExampleColumn} A to Z", "The example's rows are in this order.",
                new SortChoice(new SortStep([new SortKey(first.SourceColumn, SortDirection.Ascending)]))));
        if (Matches(rows => rows.OrderBy(r => r[firstIndex], Exec.CellComparer.Descending)))
            options.Add(new Candidate("s-key-desc", $"{first.ExampleColumn} Z to A", "The example's rows are in this order.",
                new SortChoice(new SortStep([new SortKey(first.SourceColumn, SortDirection.Descending)]))));
        foreach (var measure in measures)
        {
            var index = example.IndexOf(measure);
            if (Matches(rows => rows.OrderBy(r => r[index], Exec.CellComparer.Descending)))
                options.Add(new Candidate($"s-{options.Count}-desc", $"Largest {measure} first", "The example's rows are in this order.",
                    new SortChoice(new SortStep([new SortKey(measure, SortDirection.Descending)]))));
        }

        var appearance = firstAppearance.Select(r => RowKey(r)).ToList();
        if (appearance.SequenceEqual(exampleOrder, StringComparer.Ordinal))
            options.Add(new Candidate("s-source", isAggregate ? "Groups in the order they first appear" : "Rows in their original order",
                "The example keeps the original order.", new SortChoice(null)));

        if (options.Count == 0)
        {
            note = $"The example's row order doesn't follow a rule Litos can see, so the report will be sorted by {first.ExampleColumn} A to Z.";
            options.Add(new Candidate("s-key-asc", $"{first.ExampleColumn} A to Z", "Chosen because the example's order has no visible rule.",
                new SortChoice(new SortStep([new SortKey(first.SourceColumn, SortDirection.Ascending)]))));
        }

        // Several orders fitting a small example is normal (North, South is both A–Z and original
        // order); the preferred one is shown and can be changed, but it isn't a question.
        return new CandidateSlot(SlotKind.Sort, "order", "Row order", options, options[0].Id, false);
    }

    /// <summary>Text columns' distinct values (up to the plan's limit): what a filter on that column
    /// was taught about, so a new value can stop a run.</summary>
    private static Dictionary<string, IReadOnlyList<string>> KnownValues(Table source)
    {
        var known = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        for (var c = 0; c < source.Columns.Count; c++)
        {
            if (source.Columns[c].Type is not (ColumnType.Text or ColumnType.Bool))
                continue;
            var values = source.ColumnValues(c).Where(v => !v.IsEmpty).Select(v => v.ToDisplay().Trim()).Distinct(StringComparer.Ordinal).ToList();
            if (values.Count <= PlanValidator.MaxFilterValues)
                known[source.Columns[c].Name] = values;
        }
        return known;
    }
}
