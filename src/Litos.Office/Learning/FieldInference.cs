using System.Text.RegularExpressions;
using Litos.Office.Data;
using Litos.Office.Exec;
using Litos.Office.Plan;
using Litos.Office.Word;
using Litos.Office.Reports;

namespace Litos.Office.Learning;

/// <summary>A value found in the report's text: where it is, how it reads, and the words around
/// it, which the review shows so the user can tell "₹600.00" in one sentence from another.</summary>
public sealed record FieldFound(FieldSpan Span, string Text, string Context);

/// <summary>The fields of a Word report: one slot per value found (the slot key is the field id),
/// where each value sits, and notes for the review.</summary>
public sealed record WordFields(IReadOnlyList<CandidateSlot> Slots, IReadOnlyList<FieldFound> Found, IReadOnlyList<string> Notes)
{
    public static WordFields None { get; } = new([], [], []);
}

/// <summary>
/// Finds the values in a Word report's text that come from the data (Word design §3
/// FieldInference). Every number and date in the text outside the data table is compared with what
/// the preferred plan computes from the original file: grand totals, row counts, the smallest and
/// largest value of each column. One match is proposed; several are asked about; a count is always
/// asked about (a "2" is as likely to be "Section 2"); a date that matches nothing is asked about
/// as the run's date or month, because when the example was made is unknown; and a number that
/// matches nothing stays fixed text, named in the notes. No model is involved.
/// </summary>
public static partial class FieldInference
{
    public const int MaxNotedFixed = 8;
    private const int ContextChars = 30;

    private const string Months = "January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sep|Oct|Nov|Dec";

    [GeneratedRegex(@"(?<![\w/.-])(?:\d{4}-\d{2}-\d{2}|\d{1,2}[/.-]\d{1,2}[/.-]\d{4}|\d{1,2} (?:" + Months + @") \d{4}|\d{2}-(?:" + Months + @")-\d{4}|(?:" + Months + @") \d{1,2}, \d{4}|(?:" + Months + @") \d{4})(?![\w/-])", RegexOptions.CultureInvariant)]
    private static partial Regex DateToken();

    [GeneratedRegex(@"(?<![\w.,/-])-?(?:(?:Rs\.|Rs|INR|USD|EUR|GBP) ?|[₹$€£] ?)?\d[\d,]*(?:\.\d+)?(?: ?%| ?[₹$€£]| (?:INR|USD|EUR|GBP))?(?![\w,/]|\.\d)", RegexOptions.CultureInvariant)]
    private static partial Regex NumberToken();

    private sealed record Source(ScalarSource Scalar, CellValue Value, int Rank, bool IsCount);

    public static WordFields Infer(CandidateSet set, LoadedReport report, ReportTable dataTable, Table source, InferenceLimits? limits = null)
    {
        if (!set.CanLearn)
            return WordFields.None;
        limits ??= new InferenceLimits();

        var sources = SourcesFor(set, source);
        var columnFormats = new Dictionary<string, NumberFormat>(StringComparer.Ordinal);
        for (var c = 0; c < dataTable.Table.Columns.Count && c < dataTable.Formats.Count; c++)
            if (dataTable.Formats[c].Number is { } columnNumber)
                columnFormats[dataTable.Table.Columns[c].Name] = columnNumber;
        var slots = new List<CandidateSlot>();
        var found = new List<FieldFound>();
        var fixedNumbers = new List<string>();
        var skipped = 0;

        foreach (var span in report.Texts.Where(t => t.Table != dataTable.Index))
        {
            foreach (var token in Tokens(span.Text))
            {
                var slot = SlotFor(token, sources, slots.Count + 1, Context(span.Text, token.Start, token.Length), columnFormats);
                if (slot is null)
                {
                    if (token.Number is not null)
                        fixedNumbers.Add(token.Text);
                    continue;
                }
                if (slots.Count >= limits.MaxFields)
                {
                    skipped++;
                    continue;
                }
                slots.Add(slot);
                found.Add(new FieldFound(new FieldSpan(slot.Key, span.Part, span.Paragraph, token.Start, token.Length), token.Text, Context(span.Text, token.Start, token.Length)));
            }
        }

        var notes = new List<string>();
        if (fixedNumbers.Count > 0)
            notes.Add("These numbers don't come from the data, so they stay the same in every report: " +
                      string.Join(", ", fixedNumbers.Distinct(StringComparer.Ordinal).Take(MaxNotedFixed).Select(n => $"\"{n}\"")) +
                      (fixedNumbers.Distinct(StringComparer.Ordinal).Count() > MaxNotedFixed ? ", …" : "") + ".");
        if (skipped > 0)
            notes.Add($"The report has more than {limits.MaxFields} values that could change; the {skipped} after those stay as they are.");
        return new WordFields(slots, found, notes);
    }

    /// <summary>The values the example's numbers and dates may be: computed with the preferred
    /// rules, over the original file. Totals rank before counts, counts before a min or max.</summary>
    private static List<Source> SourcesFor(CandidateSet set, Table source)
    {
        var preferred = PlanAssembler.Build(set, null, new PlanNames("learning", null, "Report", "report.xlsx"));
        var result = PlanExecutor.Execute(preferred.Plan, source);
        var write = preferred.Plan.Steps.OfType<WriteStep>().Single();
        var step = new WriteDocumentStep(PlanValidator.DocumentTemplateFileName, write.Columns, write.IncludeGrandTotal, []);
        var now = DateTimeOffset.UnixEpoch; // no data-derived value depends on the clock
        var sources = new List<Source>();
        void Add(ScalarSource scalar, int rank, bool isCount = false)
        {
            var value = ScalarValues.ValueOf(scalar, step, source, result, now);
            if (!value.IsEmpty)
                sources.Add(new Source(scalar, value, rank, isCount));
        }

        foreach (var column in result.Output.Columns.Where(c => c.Type == ColumnType.Number))
            Add(new ScalarSource(ScalarKind.GrandTotal, column.Name), 0);
        Add(new ScalarSource(ScalarKind.IncludedRows), 1, isCount: true);
        Add(new ScalarSource(ScalarKind.OutputRowCount), 2, isCount: true);
        Add(new ScalarSource(ScalarKind.SourceRows), 3, isCount: true);
        Add(new ScalarSource(ScalarKind.ExcludedRows), 4, isCount: true);
        foreach (var column in source.Columns.Where(c => c.Type is ColumnType.Number or ColumnType.Date))
        {
            Add(new ScalarSource(ScalarKind.ColumnMax, column.Name), 5);
            Add(new ScalarSource(ScalarKind.ColumnMin, column.Name), 6);
        }
        return [.. sources.OrderBy(s => s.Rank)];
    }

    private sealed record Token(int Start, int Length, string Text, decimal? Number, NumberFormat? NumberFormat, DateTime? Date, DateFormat? DateFormat);

    /// <summary>Dates first, then numbers outside them; only texts that write back exactly.</summary>
    private static List<Token> Tokens(string text)
    {
        var tokens = new List<Token>();
        foreach (Match m in DateToken().Matches(text))
            if (TextValues.TryParseDate(m.Value, out var date, out var format))
                tokens.Add(new Token(m.Index, m.Length, m.Value, null, null, date, format));
        foreach (Match m in NumberToken().Matches(text))
        {
            if (tokens.Any(t => m.Index < t.Start + t.Length && t.Start < m.Index + m.Length))
                continue;
            if (TextValues.TryParseNumber(m.Value, out var number, out var format))
                tokens.Add(new Token(m.Index, m.Length, m.Value, number, format, null, null));
        }
        return [.. tokens.OrderBy(t => t.Start)];
    }

    private static CandidateSlot? SlotFor(Token token, List<Source> sources, int number, string context, IReadOnlyDictionary<string, NumberFormat> columnFormats)
    {
        var id = $"f{number}";
        var keep = new Candidate("keep", $"Keep \"{token.Text}\" as it is", "The same text in every report.",
            new FieldChoice(new ScalarSource(ScalarKind.Fixed, Text: token.Text)));
        var title = $"\"{token.Text}\" in \"{context}\"";

        if (token.Date is { } date)
        {
            var format = token.DateFormat!;
            var matches = sources.Where(s => s.Value.Kind == CellKind.Date && SameDate(s.Value.Date!.Value, date, format.MonthOnly)).ToList();
            if (matches.Count > 0)
                return Slot(id, title, [.. Options(matches, token, s => new FieldChoice(s.Scalar, Date: format)), keep], matches.Count > 1);

            // Not from the data: the run's own date, which can't be checked against the example.
            var clock = format.MonthOnly
                ? new[] { (ScalarKind.PreviousMonth, "The month before the report is made"), (ScalarKind.RunMonth, "The month the report is made") }
                : [(ScalarKind.RunDate, "The day the report is made")];
            var options = clock.Select((c, i) => new Candidate($"d{i + 1}", c.Item2,
                $"\"{token.Text}\" doesn't come from the data, so it may be the date the report is for.", new FieldChoice(new ScalarSource(c.Item1), Date: format))).ToList();
            return Slot(id, title, [.. options, keep], ambiguous: true);
        }

        var value = token.Number!.Value;
        var numberFormat = token.NumberFormat!;
        var fits = sources
            .Where(s => s.Value.Kind == CellKind.Number && Math.Round(s.Value.Number!.Value, numberFormat.Decimals, MidpointRounding.AwayFromZero) == value)
            .ToList();
        // The same figure from two count sources (3 rows kept, 3 in the report) is one meaning to
        // the reader; keep the first, so the question is about meaning, not bookkeeping.
        var distinct = fits.Where((s, i) => !s.IsCount || !fits.Take(i).Any(o => o.IsCount && o.Value.Number == s.Value.Number)).ToList();
        if (distinct.Count == 0)
            return null;
        var ambiguous = distinct.Count > 1 || distinct.All(s => s.IsCount);
        return Slot(id, title, [.. Options(distinct, token, s => new FieldChoice(s.Scalar, Number: Widened(numberFormat, value, s.Scalar, columnFormats))), keep], ambiguous);
    }

    /// <summary>A total takes the grouping its table column is written with; anything else the
    /// usual one for its currency.</summary>
    private static NumberFormat Widened(NumberFormat format, decimal value, ScalarSource source, IReadOnlyDictionary<string, NumberFormat> columnFormats) =>
        TextValues.Widen(format, Math.Abs(value),
            source.Kind == ScalarKind.GrandTotal && source.Column is not null && columnFormats.TryGetValue(source.Column, out var column) ? column.Grouping : null);

    private static IEnumerable<Candidate> Options(List<Source> matches, Token token, Func<Source, FieldChoice> choice) =>
        matches.Take(4).Select((s, i) => new Candidate($"v{i + 1}", Describe(s.Scalar), $"\"{token.Text}\" is {Describe(s.Scalar).ToLowerInvariant()} in the example.", choice(s)));

    private static CandidateSlot Slot(string id, string title, List<Candidate> options, bool ambiguous) =>
        new(SlotKind.Field, id, title, options, options[0].Id, ambiguous);

    private static bool SameDate(DateTime value, DateTime token, bool monthOnly) =>
        monthOnly ? value.Year == token.Year && value.Month == token.Month : value.Date == token.Date;

    public static string Describe(ScalarSource source) => source.Kind switch
    {
        ScalarKind.GrandTotal => $"The total of {source.Column}",
        ScalarKind.OutputRowCount => "The number of rows in the report",
        ScalarKind.IncludedRows => "The number of rows the rules kept",
        ScalarKind.ExcludedRows => "The number of rows the rules left out",
        ScalarKind.SourceRows => "The number of rows in the original file",
        ScalarKind.ColumnMax => $"The largest {source.Column}",
        ScalarKind.ColumnMin => $"The smallest {source.Column}",
        ScalarKind.RunDate => "The day the report is made",
        ScalarKind.RunMonth => "The month the report is made",
        ScalarKind.PreviousMonth => "The month before the report is made",
        ScalarKind.Fixed => $"Always \"{source.Text}\"",
        _ => source.Kind.ToString(),
    };

    /// <summary>The words around a value, on one line, for the review and the model.</summary>
    private static string Context(string text, int start, int length)
    {
        var from = Math.Max(0, start - ContextChars);
        var to = Math.Min(text.Length, start + length + ContextChars);
        var snippet = text[from..to].ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
        return (from > 0 ? "…" : "") + snippet + (to < text.Length ? "…" : "");
    }

    /// <summary>The example's values a plan's data fields no longer reproduce (the user chose other
    /// rows, say): checked against the original file like the table is, so a skill is never saved
    /// with a field that would have been wrong on the example itself. Fixed and clock fields can't
    /// be checked this way and are skipped.</summary>
    public static IReadOnlyList<string> Replay(WorkflowPlan plan, Table source, IReadOnlyList<FieldFound> found)
    {
        if (plan.Steps.OfType<WriteFilledStep>().SingleOrDefault() is not { } step)
            return [];
        var result = PlanExecutor.Execute(plan, source);
        var texts = found.ToDictionary(f => f.Span.Id, f => f.Text, StringComparer.Ordinal);
        var differences = new List<string>();
        foreach (var field in step.Fields)
        {
            if (field.Source.Kind is ScalarKind.Fixed or ScalarKind.RunDate or ScalarKind.RunMonth or ScalarKind.PreviousMonth
                || !texts.TryGetValue(field.Id, out var expected))
                continue;
            var value = ScalarValues.ValueOf(field.Source, step, source, result, DateTimeOffset.UnixEpoch);
            var actual = ScalarValues.Format(value, field.Number, field.Date);
            if (actual != expected)
                differences.Add($"The example says \"{expected}\" where these rules give \"{actual}\" ({Describe(field.Source).ToLowerInvariant()}).");
        }
        return differences;
    }
}
