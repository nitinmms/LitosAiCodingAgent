using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Litos.Office.Data;

public enum Grouping
{
    /// <summary>No thousands separators: 1234567.50.</summary>
    None,

    /// <summary>Groups of three: 1,234,567.50.</summary>
    Western,

    /// <summary>The Indian lakh/crore grouping: 12,34,567.50.</summary>
    Indian,
}

/// <summary>How a number reads in a document, so a report says "₹12,34,567.00" every month the
/// way the example did. Negatives always read "-₹1,234": a document that wrote them another way
/// keeps that cell as text.</summary>
public sealed record NumberFormat(int Decimals, Grouping Grouping, string Prefix = "", string Suffix = "")
{
    public const int MaxDecimals = 6;
    public const int MaxAffixChars = 8;
}

/// <summary>How a date reads in a document. <see cref="Pattern"/> is always one of
/// <see cref="TextValues.DatePatterns"/>; nothing else is ever handed to a format call.</summary>
public sealed record DateFormat(string Pattern)
{
    /// <summary>A month and year with no day ("November 2026"): it names a month, not a date.</summary>
    [JsonIgnore]
    public bool MonthOnly => !Pattern.Contains('d');
}

/// <summary>
/// Numbers and dates as they appear in the text of a Word report (design §3 TextValues). A text is
/// only read as a number or date when formatting the value back gives exactly the same text, so
/// every format Litos learns reproduces the example character for character, and anything unusual
/// ("007", "1,23", "5/11/26") simply stays text. Invariant English throughout, because Litos.Gui
/// publishes with InvariantGlobalization.
/// </summary>
public static class TextValues
{
    /// <summary>Day-first only: Litos never infers a month-first date (03/04/2026 is 3 April).
    /// Earlier patterns win when two read the same text.</summary>
    public static IReadOnlyList<string> DatePatterns { get; } =
    [
        "yyyy-MM-dd",
        "dd/MM/yyyy",
        "d/M/yyyy",
        "dd-MM-yyyy",
        "dd.MM.yyyy",
        "d MMMM yyyy",
        "dd MMMM yyyy",
        "d MMM yyyy",
        "dd MMM yyyy",
        "dd-MMM-yyyy",
        "MMMM d, yyyy",
        "MMM d, yyyy",
        "MMMM yyyy",
        "MMM yyyy",
    ];

    private static readonly string[] Currencies = ["Rs.", "Rs", "INR", "USD", "EUR", "GBP", "₹", "$", "€", "£"];

    public static bool IsKnownDatePattern(string pattern) => DatePatterns.Contains(pattern, StringComparer.Ordinal);

    public static bool TryParseNumber(string text, out decimal value, out NumberFormat format)
    {
        value = 0;
        format = null!;
        if (string.IsNullOrEmpty(text) || text.Length > 40 || text != text.Trim())
            return false;

        var rest = text;
        var negative = rest.StartsWith('-');
        if (negative)
            rest = rest[1..];

        var prefix = TakeCurrencyPrefix(rest);
        rest = rest[prefix.Length..];
        var suffix = TakeSuffix(rest);
        rest = rest[..^suffix.Length];
        if (prefix.Length > 0 && suffix.Length > 0)
            return false;

        if (!TryParseDigits(rest, out var magnitude, out var decimals, out var grouping))
            return false;

        // One separator ("12,345") fits both groupings; a rupee amount is read the Indian way, so the
        // next report's 12,34,567 comes out as the user writes it.
        if (grouping == Grouping.Western && rest.Count(c => c == ',') == 1 && IsRupee(prefix.Trim() + suffix.Trim()))
            grouping = Grouping.Indian;
        var candidate = new NumberFormat(decimals, grouping, prefix, suffix);
        var parsed = negative ? -magnitude : magnitude;
        if (negative && magnitude == 0)
            return false;
        if (FormatNumber(parsed, candidate) != text)
            return false;

        value = parsed;
        format = candidate;
        return true;
    }

    public static bool TryParseDate(string text, out DateTime value, out DateFormat format)
    {
        value = default;
        format = null!;
        if (string.IsNullOrEmpty(text) || text.Length > 40 || text != text.Trim())
            return false;

        foreach (var pattern in DatePatterns)
        {
            if (DateTime.TryParseExact(text, pattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                && parsed.ToString(pattern, CultureInfo.InvariantCulture) == text)
            {
                value = parsed;
                format = new DateFormat(pattern);
                return true;
            }
        }
        return false;
    }

    /// <summary>The value in this format, rounding half away from zero to the format's decimals.</summary>
    public static string FormatNumber(decimal value, NumberFormat format)
    {
        var rounded = Math.Round(value, format.Decimals, MidpointRounding.AwayFromZero);
        var magnitude = Math.Abs(rounded);
        var fixedText = magnitude.ToString("F" + format.Decimals, CultureInfo.InvariantCulture);
        var dot = fixedText.IndexOf('.');
        var integer = dot < 0 ? fixedText : fixedText[..dot];
        var fraction = dot < 0 ? "" : fixedText[dot..];
        var body = Group(integer, format.Grouping) + fraction;
        return (rounded < 0 ? "-" : "") + format.Prefix + body + format.Suffix;
    }

    public static string FormatDate(DateTime value, DateFormat format)
    {
        if (!IsKnownDatePattern(format.Pattern))
            throw new ArgumentException($"\"{format.Pattern}\" isn't a supported date format.", nameof(format));
        return value.ToString(format.Pattern, CultureInfo.InvariantCulture);
    }

    /// <summary>The one format that writes every cell of a column exactly as it was read, or null
    /// when there is none (then the column has no single format). Numbers below 1,000 carry no
    /// separators and 12,345 reads the same in Western and Indian grouping, so a cell's own format
    /// can be too narrow: the other groupings are tried too, the ones seen first and Western first.</summary>
    public static NumberFormat? CommonFormat(IReadOnlyList<(string Text, decimal Value, NumberFormat Format)> cells)
    {
        var candidates = cells
            .SelectMany(c => new[] { c.Format, c.Format with { Grouping = Grouping.Western }, c.Format with { Grouping = Grouping.Indian } })
            .Distinct();
        return candidates.FirstOrDefault(f => cells.All(c => FormatNumber(c.Value, f) == c.Text));
    }

    /// <summary>A format learned only from values under 1,000 shows no grouping, yet next month's
    /// 12,34,567 must not come out as 1234567. Below 1,000 every grouping writes the same text, so
    /// choosing one can't change what the example says: <paramref name="preferred"/> when given,
    /// else Indian for a rupee amount and Western otherwise. A value of 1,000 or more written
    /// without separators really is ungrouped, and stays so.</summary>
    public static NumberFormat Widen(NumberFormat format, decimal largestMagnitude, Grouping? preferred = null)
    {
        if (format.Grouping != Grouping.None || largestMagnitude >= 1000)
            return format;
        var grouping = preferred is { } p and not Grouping.None ? p
            : IsRupee(format.Prefix.Trim() + format.Suffix.Trim()) ? Grouping.Indian
            : Grouping.Western;
        return format with { Grouping = grouping };
    }

    /// <summary>The first pattern (in <see cref="DatePatterns"/> order) that reads and writes back
    /// every one of these texts, or null. Days of 10 and over read the same with "d" and "dd", so a
    /// single cell can't decide; the column as a whole does.</summary>
    public static DateFormat? CommonDateFormat(IReadOnlyList<string> texts)
    {
        if (texts.Count == 0)
            return null;
        foreach (var pattern in DatePatterns)
            if (texts.All(t => DateTime.TryParseExact(t, pattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                               && d.ToString(pattern, CultureInfo.InvariantCulture) == t))
                return new DateFormat(pattern);
        return null;
    }

    /// <summary>The value of a text in a given date format, when it writes back exactly.</summary>
    public static bool TryParseDate(string text, DateFormat format, out DateTime value) =>
        DateTime.TryParseExact(text, format.Pattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
        && IsKnownDatePattern(format.Pattern)
        && value.ToString(format.Pattern, CultureInfo.InvariantCulture) == text;

    private static bool IsRupee(string currency) => currency is "₹" or "Rs." or "Rs" or "INR";

    private static string TakeCurrencyPrefix(string text)
    {
        foreach (var currency in Currencies)
        {
            if (!text.StartsWith(currency, StringComparison.Ordinal))
                continue;
            var length = currency.Length;
            if (text.Length > length && text[length] == ' ')
                length++;
            // A letter code needs a separator or a digit after it ("Rs.500", "INR 500", never "Rsx").
            if (text.Length > length && char.IsAsciiDigit(text[length]))
                return text[..length];
        }
        return "";
    }

    private static string TakeSuffix(string text)
    {
        if (text.EndsWith(" %", StringComparison.Ordinal))
            return " %";
        if (text.EndsWith('%'))
            return "%";
        foreach (var currency in Currencies)
        {
            if (text.EndsWith(" " + currency, StringComparison.Ordinal))
                return " " + currency;
            if (text.EndsWith(currency, StringComparison.Ordinal) && currency.Length == 1)
                return currency;
        }
        return "";
    }

    private static bool TryParseDigits(string text, out decimal value, out int decimals, out Grouping grouping)
    {
        value = 0;
        decimals = 0;
        grouping = Grouping.None;
        if (text.Length == 0 || !char.IsAsciiDigit(text[0]) || !char.IsAsciiDigit(text[^1]))
            return false;

        var dot = text.IndexOf('.');
        var integer = dot < 0 ? text : text[..dot];
        var fraction = dot < 0 ? "" : text[(dot + 1)..];
        if (fraction.Length > NumberFormat.MaxDecimals || fraction.Any(c => !char.IsAsciiDigit(c)))
            return false;
        decimals = fraction.Length;
        if (dot >= 0 && fraction.Length == 0)
            return false;

        if (integer.Contains(','))
            grouping = integer.Split(',').Skip(1).SkipLast(1).Any(g => g.Length == 2) ? Grouping.Indian : Grouping.Western;
        var digits = integer.Replace(",", "", StringComparison.Ordinal);
        if (digits.Length == 0 || digits.Length > 18 || digits.Any(c => !char.IsAsciiDigit(c)))
            return false;
        // "007" is an identifier, not seven.
        if (digits.Length > 1 && digits[0] == '0')
            return false;

        value = decimal.Parse(digits + (fraction.Length > 0 ? "." + fraction : ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return true;
    }

    private static string Group(string digits, Grouping grouping)
    {
        if (grouping == Grouping.None || digits.Length <= 3)
            return digits;
        var result = new StringBuilder();
        var head = digits[..^3];
        var size = grouping == Grouping.Indian ? 2 : 3;
        var first = head.Length % size;
        if (first > 0)
            result.Append(head, 0, first);
        for (var i = first; i < head.Length; i += size)
        {
            if (result.Length > 0)
                result.Append(',');
            result.Append(head, i, size);
        }
        result.Append(',').Append(digits[^3..]);
        return result.ToString();
    }
}
