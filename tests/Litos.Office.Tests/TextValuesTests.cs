using Litos.Office.Data;

namespace Litos.Office.Tests;

/// <summary>
/// Numbers and dates as they read in a Word report (Word design §3 TextValues): a text is a number
/// or date only when the learned format writes it back character for character.
/// </summary>
public class TextValuesTests
{
    [Theory]
    [InlineData("1234", 1234, 0, Grouping.None, "", "")]
    [InlineData("1,234,567.50", 1234567.50, 2, Grouping.Western, "", "")]
    [InlineData("12,34,567.50", 1234567.50, 2, Grouping.Indian, "", "")]
    [InlineData("1,23,456", 123456, 0, Grouping.Indian, "", "")]
    [InlineData("₹12,34,567", 1234567, 0, Grouping.Indian, "₹", "")]
    [InlineData("₹ 500.00", 500, 2, Grouping.None, "₹ ", "")]
    [InlineData("Rs. 1,250", 1250, 0, Grouping.Indian, "Rs. ", "")]
    [InlineData("Rs.75", 75, 0, Grouping.None, "Rs.", "")]
    [InlineData("INR 12,345", 12345, 0, Grouping.Indian, "INR ", "")]
    [InlineData("$1,234.5", 1234.5, 1, Grouping.Western, "$", "")]
    [InlineData("USD 9", 9, 0, Grouping.None, "USD ", "")]
    [InlineData("45%", 45, 0, Grouping.None, "", "%")]
    [InlineData("12.5 %", 12.5, 1, Grouping.None, "", " %")]
    [InlineData("1.234,00 €", 0, 0, Grouping.None, "", "")] // European separators stay text
    [InlineData("300 €", 300, 0, Grouping.None, "", " €")]
    [InlineData("-1,200", -1200, 0, Grouping.Western, "", "")]
    [InlineData("-₹500", -500, 0, Grouping.None, "₹", "")]
    [InlineData("0", 0, 0, Grouping.None, "", "")]
    [InlineData("0.75", 0.75, 2, Grouping.None, "", "")]
    public void Numbers_ParseAndWriteBackExactly(string text, double expected, int decimals, Grouping grouping, string prefix, string suffix)
    {
        if (text == "1.234,00 €")
        {
            Assert.False(TextValues.TryParseNumber(text, out _, out _));
            return;
        }

        Assert.True(TextValues.TryParseNumber(text, out var value, out var format), text);
        Assert.Equal((decimal)expected, value);
        Assert.Equal(new NumberFormat(decimals, grouping, prefix, suffix), format);
        Assert.Equal(text, TextValues.FormatNumber(value, format));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 12")]
    [InlineData("12 ")]
    [InlineData("007")]
    [InlineData("1,23")]
    [InlineData("1234,567")]
    [InlineData("12,3456")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("1.2345678")]
    [InlineData("-0")]
    [InlineData("--5")]
    [InlineData("₹50%")]
    [InlineData("Rsx5")]
    [InlineData("12abc")]
    [InlineData("1 234")]
    [InlineData("(1,234)")]
    [InlineData("1e5")]
    [InlineData("98 765 4321")]
    [InlineData("+5")]
    public void NonNumbers_StayText(string text)
    {
        Assert.False(TextValues.TryParseNumber(text, out _, out _), text);
    }

    [Theory]
    [InlineData(1234567.891, 2, Grouping.Indian, "₹", "", "₹12,34,567.89")]
    [InlineData(1234567.891, 0, Grouping.Western, "", "", "1,234,568")]
    [InlineData(0.5, 0, Grouping.None, "", "", "1")]
    [InlineData(-0.5, 0, Grouping.None, "", "", "-1")]
    [InlineData(-0.004, 2, Grouping.None, "", "", "0.00")]
    [InlineData(999, 0, Grouping.Indian, "", "", "999")]
    [InlineData(100000, 0, Grouping.Indian, "", "", "1,00,000")]
    [InlineData(10000000, 0, Grouping.Indian, "", "", "1,00,00,000")]
    [InlineData(10000000, 0, Grouping.Western, "", "", "10,000,000")]
    [InlineData(12, 2, Grouping.None, "", " %", "12.00 %")]
    public void Format_RoundsHalfAwayFromZero_AndGroups(double value, int decimals, Grouping grouping, string prefix, string suffix, string expected)
    {
        Assert.Equal(expected, TextValues.FormatNumber((decimal)value, new NumberFormat(decimals, grouping, prefix, suffix)));
    }

    [Fact]
    public void ARupeeAmountWithOneSeparator_ReadsIndian_OthersWestern()
    {
        TextValues.TryParseNumber("₹12,345", out _, out var rupees);
        TextValues.TryParseNumber("$12,345", out _, out var dollars);
        TextValues.TryParseNumber("12,345", out _, out var plain);

        Assert.Equal(Grouping.Indian, rupees.Grouping);
        Assert.Equal(Grouping.Western, dollars.Grouping);
        Assert.Equal(Grouping.Western, plain.Grouping);
    }

    private static (string, decimal, NumberFormat) Cell(string text)
    {
        Assert.True(TextValues.TryParseNumber(text, out var value, out var format), text);
        return (text, value, format);
    }

    [Fact]
    public void CommonFormat_WidensGroupingToFitTheWholeColumn()
    {
        Assert.Equal(Grouping.Indian, TextValues.CommonFormat([Cell("12,345"), Cell("999"), Cell("12,34,567")])!.Grouping);
        Assert.Equal(Grouping.Western, TextValues.CommonFormat([Cell("999"), Cell("1,234")])!.Grouping);
        Assert.Equal(Grouping.None, TextValues.CommonFormat([Cell("999"), Cell("12")])!.Grouping);
    }

    [Fact]
    public void CommonFormat_IsNull_WhenTheColumnDisagrees()
    {
        Assert.Null(TextValues.CommonFormat([Cell("1,234,567"), Cell("12,34,567")]));
        Assert.Null(TextValues.CommonFormat([Cell("12.50"), Cell("12.5")]));
        Assert.Null(TextValues.CommonFormat([Cell("₹5"), Cell("$5")]));
        Assert.Null(TextValues.CommonFormat([Cell("1234"), Cell("1,234")]));
        Assert.Null(TextValues.CommonFormat([]));
    }

    [Theory]
    [InlineData("2026-11-05", "yyyy-MM-dd", 2026, 11, 5)]
    [InlineData("05/11/2026", "dd/MM/yyyy", 2026, 11, 5)]
    [InlineData("5/11/2026", "d/M/yyyy", 2026, 11, 5)]
    [InlineData("03/04/2026", "dd/MM/yyyy", 2026, 4, 3)]
    [InlineData("05-11-2026", "dd-MM-yyyy", 2026, 11, 5)]
    [InlineData("05.11.2026", "dd.MM.yyyy", 2026, 11, 5)]
    [InlineData("5 November 2026", "d MMMM yyyy", 2026, 11, 5)]
    [InlineData("05 November 2026", "dd MMMM yyyy", 2026, 11, 5)]
    [InlineData("5 Nov 2026", "d MMM yyyy", 2026, 11, 5)]
    [InlineData("05 Nov 2026", "dd MMM yyyy", 2026, 11, 5)]
    [InlineData("05-Nov-2026", "dd-MMM-yyyy", 2026, 11, 5)]
    [InlineData("November 5, 2026", "MMMM d, yyyy", 2026, 11, 5)]
    [InlineData("Nov 5, 2026", "MMM d, yyyy", 2026, 11, 5)]
    [InlineData("November 2026", "MMMM yyyy", 2026, 11, 1)]
    [InlineData("Nov 2026", "MMM yyyy", 2026, 11, 1)]
    [InlineData("May 2026", "MMMM yyyy", 2026, 5, 1)]
    public void Dates_ParseDayFirst_AndWriteBackExactly(string text, string pattern, int year, int month, int day)
    {
        Assert.True(TextValues.TryParseDate(text, out var value, out var format), text);
        Assert.Equal(new DateTime(year, month, day), value);
        Assert.Equal(pattern, format.Pattern);
        Assert.Equal(text, TextValues.FormatDate(value, format));
    }

    [Theory]
    [InlineData("11/25/2026")] // month-first is never inferred
    [InlineData("november 2026")]
    [InlineData("5/11/26")]
    [InlineData("2026/11/05")]
    [InlineData("31/02/2026")]
    [InlineData(" 5 Nov 2026")]
    [InlineData("Novembre 2026")]
    [InlineData("1234")]
    public void NonDates_StayText(string text)
    {
        Assert.False(TextValues.TryParseDate(text, out _, out _), text);
    }

    [Fact]
    public void CommonDateFormat_LetsTheWholeColumnDecideBetweenDAndDd()
    {
        Assert.Equal("dd MMM yyyy", TextValues.CommonDateFormat(["12 Nov 2026", "05 Nov 2026"])!.Pattern);
        Assert.Equal("d MMM yyyy", TextValues.CommonDateFormat(["12 Nov 2026", "5 Nov 2026"])!.Pattern);
        Assert.Equal("d MMM yyyy", TextValues.CommonDateFormat(["12 Nov 2026"])!.Pattern);
        Assert.Null(TextValues.CommonDateFormat(["5 Nov 2026", "05 Nov 2026"]));
        Assert.Null(TextValues.CommonDateFormat(["5 Nov 2026", "2026-11-05"]));
        Assert.Null(TextValues.CommonDateFormat([]));
    }

    [Fact]
    public void TryParseDate_InAGivenFormat_RequiresAnExactWriteBack()
    {
        Assert.True(TextValues.TryParseDate("05 Nov 2026", new DateFormat("dd MMM yyyy"), out var day));
        Assert.Equal(new DateTime(2026, 11, 5), day);
        Assert.False(TextValues.TryParseDate("5 Nov 2026", new DateFormat("dd MMM yyyy"), out _));
        Assert.False(TextValues.TryParseDate("2026", new DateFormat("yyyy"), out _));
    }

    [Fact]
    public void MonthOnly_IsTrueForMonthAndYearPatterns()
    {
        Assert.True(new DateFormat("MMMM yyyy").MonthOnly);
        Assert.True(new DateFormat("MMM yyyy").MonthOnly);
        Assert.False(new DateFormat("d MMMM yyyy").MonthOnly);
    }

    [Fact]
    public void FormatDate_RefusesAPatternOutsideTheList()
    {
        Assert.Throws<ArgumentException>(() => TextValues.FormatDate(DateTime.Today, new DateFormat("yyyy'; DROP")));
    }

    [Fact]
    public void EveryPattern_RoundTripsTheSameDate()
    {
        var date = new DateTime(2026, 9, 7);
        foreach (var pattern in TextValues.DatePatterns)
        {
            var text = TextValues.FormatDate(date, new DateFormat(pattern));
            Assert.True(TextValues.TryParseDate(text, out var back, out var format), pattern);
            Assert.Equal(new DateFormat(pattern).MonthOnly ? new DateTime(2026, 9, 1) : date, back);
            // An earlier pattern may claim the same text (e.g. "07/09/2026"), but always writes it identically.
            Assert.Equal(text, TextValues.FormatDate(back, format));
        }
    }
}
