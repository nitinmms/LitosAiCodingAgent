using System.Globalization;
using System.Text.RegularExpressions;

namespace Litos.VoiceDrive.Agent.Grill;

/// <summary>A slide (or page) of a deck's readable text: "## Slide 7" and "[Page 7]" start one.</summary>
public sealed record DeckSlide(int Number, string Text);

/// <summary>
/// The sums a deck's numbers can be checked with on the phone, in C# (grill me §4.2): the model is not trusted to do
/// arithmetic. A list of items against its stated total, and a stated payback against the cost and yearly savings
/// given elsewhere. Each mismatch becomes a "numbers" question that quotes the slides.
/// </summary>
public static partial class GrillChecks
{
    /// <summary>How far a stated payback may be from the one the figures give before it is questioned.</summary>
    public const double PaybackTolerance = 0.25;

    /// <summary>The deck's slides, or the whole text as slide 0 when it has no slide or page marks (a Word document).</summary>
    public static IReadOnlyList<DeckSlide> Slides(string text)
    {
        var slides = new List<DeckSlide>();
        var number = 0;
        var body = new List<string>();
        var seen = false;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var mark = SlideMark().Match(line);
            if (mark.Success)
            {
                if (seen || body.Count > 0) slides.Add(new DeckSlide(number, string.Join("\n", body).Trim()));
                number = int.Parse(mark.Groups[1].Value.Length > 0 ? mark.Groups[1].Value : mark.Groups[2].Value, CultureInfo.InvariantCulture);
                body.Clear();
                seen = true;
                continue;
            }
            body.Add(line);
        }
        if (seen || body.Count > 0) slides.Add(new DeckSlide(number, string.Join("\n", body).Trim()));
        return [.. slides.Where(s => s.Text.Length > 0 || s.Number > 0)];
    }

    public static IReadOnlyList<GrillQuestion> Check(IReadOnlyList<DeckSlide> slides) => [.. Totals(slides), .. Payback(slides)];

    /// <summary>Items listed one per line, then a "total" line whose figure isn't their sum.</summary>
    static IEnumerable<GrillQuestion> Totals(IReadOnlyList<DeckSlide> slides)
    {
        foreach (var slide in slides)
        {
            var items = new List<(string Line, double Value)>();
            foreach (var raw in slide.Text.Split('\n'))
            {
                var line = raw.Trim();
                var amounts = Amounts(line);
                if (amounts.Count != 1 || line.StartsWith("Chart ", StringComparison.Ordinal))
                {
                    items.Clear();
                    continue;
                }
                if (TotalWord().IsMatch(line))
                {
                    var total = amounts[0];
                    if (items.Count >= 2)
                    {
                        var sum = items.Sum(i => i.Value);
                        if (Math.Abs(sum - total) > Math.Max(0.5, Math.Abs(total) * 0.01))
                            yield return new GrillQuestion
                            {
                                Kind = "numbers",
                                Slide = slide.Number,
                                Checked = true,
                                Question = $"Slide {slide.Number} gives a total of {Say(total)}, but the items above it add up to {Say(sum)}. Which is right?",
                                GoodAnswer = $"Explains the difference between {Say(sum)} and {Say(total)} (a missing item, rounding, or a mistake to fix on the slide).",
                                FollowUp = "If it's a mistake, which figure does the rest of the deck use?",
                            };
                    }
                    items.Clear();
                    continue;
                }
                items.Add((line, amounts[0]));
            }
        }
    }

    /// <summary>A stated payback, against the cost and the yearly savings stated anywhere in the deck.</summary>
    static IEnumerable<GrillQuestion> Payback(IReadOnlyList<DeckSlide> slides)
    {
        var lines = slides.SelectMany(s => s.Text.Split('\n').Select(l => (s.Number, Line: l.Trim()))).ToList();
        var claim = lines.Select(l => (l.Number, l.Line, Months: PaybackMonths(l.Line))).FirstOrDefault(l => l.Months is not null);
        if (claim.Months is not { } claimed) yield break;
        var saving = lines.Where(l => SavingWord().IsMatch(l.Line) && YearWord().IsMatch(l.Line) && !PaybackWord().IsMatch(l.Line))
            .Select(l => (l.Number, l.Line, Amounts(l.Line))).FirstOrDefault(l => l.Item3.Count > 0);
        var cost = lines.Where(l => CostWord().IsMatch(l.Line) && !SavingWord().IsMatch(l.Line) && !PaybackWord().IsMatch(l.Line))
            .Select(l => (l.Number, l.Line, Amounts(l.Line))).FirstOrDefault(l => l.Item3.Count > 0);
        if (saving.Item3 is not { Count: > 0 } savings || cost.Item3 is not { Count: > 0 } costs || savings[0] <= 0) yield break;
        var months = costs[0] / savings[0] * 12;
        if (Math.Abs(months - claimed) <= Math.Max(1, claimed * PaybackTolerance)) yield break;
        var where = saving.Number == cost.Number ? $"slide {cost.Number}" : $"slides {saving.Number} and {cost.Number}";
        yield return new GrillQuestion
        {
            Kind = "numbers",
            Slide = claim.Number,
            Checked = true,
            Question = $"Slide {claim.Number} says it pays back in {Months(claimed)}. But {where} put the cost at {Say(costs[0])} and the savings at {Say(savings[0])} a year: that's about {Months(months)}. What's the rest?",
            GoodAnswer = $"Names the other savings or income that close the gap between {Months(months)} and {Months(claimed)}, with figures, or corrects the payback.",
            FollowUp = "Where in the deck are those other savings, and how sure are you of them?",
        };
    }

    static string Months(double months) => months >= 24 && Math.Abs(months / 12 - Math.Round(months / 12)) < 0.05
        ? $"{Math.Round(months / 12):0} years" : $"{Math.Round(months):0} months";

    static string Say(double value) => value.ToString(value == Math.Round(value) ? "#,0" : "#,0.##", CultureInfo.InvariantCulture);

    /// <summary>A payback in months from a line like "pays back in eight months" or "payback: 1.5 years".</summary>
    internal static double? PaybackMonths(string line)
    {
        if (!PaybackWord().IsMatch(line)) return null;
        var m = Duration().Match(line);
        if (!m.Success) return null;
        var n = double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : Words.TryGetValue(m.Groups[1].Value.ToLowerInvariant(), out var w) ? w : -1;
        if (n <= 0) return null;
        return m.Groups[2].Value.StartsWith("y", StringComparison.OrdinalIgnoreCase) ? n * 12 : n;
    }

    /// <summary>The money or plain figures on a line, scaled by their unit (lakh, crore, k, million…); percentages and years left out.</summary>
    internal static IReadOnlyList<double> Amounts(string line)
    {
        var found = new List<double>();
        foreach (Match m in Amount().Matches(line))
        {
            var digits = m.Groups[2].Value.Replace(",", "");
            if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) continue;
            var after = line[(m.Index + m.Length)..].TrimStart();
            if (after.StartsWith('%')) continue;
            var unit = m.Groups[3].Value.ToLowerInvariant();
            if (unit.Length == 0 && m.Groups[1].Value.Length == 0 && value is >= 1900 and <= 2100 && !digits.Contains('.')) continue; // a year
            found.Add(value * unit switch
            {
                "k" or "thousand" => 1e3,
                "lakh" or "lakhs" or "lac" or "lacs" => 1e5,
                "m" or "mn" or "million" => 1e6,
                "crore" or "crores" or "cr" => 1e7,
                "bn" or "billion" => 1e9,
                _ => 1,
            });
        }
        return found;
    }

    static readonly Dictionary<string, double> Words = new()
    {
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["fifteen"] = 15, ["eighteen"] = 18, ["twenty"] = 20, ["twenty-four"] = 24,
        ["thirty"] = 30, ["thirty-six"] = 36,
    };

    [GeneratedRegex(@"^\s*(?:##\s*Slide\s+(\d+)|\[Page\s+(\d+)\])\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SlideMark();

    [GeneratedRegex(@"\b(total|sum|overall)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TotalWord();

    [GeneratedRegex(@"\b(pay(s|ing)?\s*back|payback|break[\s-]*even)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PaybackWord();

    [GeneratedRegex(@"\bsav(e|es|ing|ings)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SavingWord();

    [GeneratedRegex(@"\b(a|per|each|every)\s+(year|yr|annum)\b|/\s*(year|yr)\b|\b(annual|annually|yearly|p\.?a\.?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex YearWord();

    [GeneratedRegex(@"\b(cost|costs|investment|invest|capex|budget|spend|pilot)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CostWord();

    [GeneratedRegex(@"\b(\d+(?:\.\d+)?|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fifteen|eighteen|twenty-four|twenty|thirty-six|thirty)\s*(months?|mos?|years?|yrs?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Duration();

    [GeneratedRegex(@"(?<![\w.])(₹|\$|£|€|rs\.?\s?|inr\s?|usd\s?)?(\d[\d,]*(?:\.\d+)?)(?:\s*(lakhs?|lacs?|crores?|cr|k|thousand|mn|million|m|bn|billion)\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex Amount();
}
