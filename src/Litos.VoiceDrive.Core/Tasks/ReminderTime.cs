using System.Globalization;

namespace Litos.VoiceDrive.Core.Tasks;

public enum ReminderRepeat { Once, Daily, Weekdays, Weekly }

/// <summary>
/// When a list item should be said again (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.3). <see cref="Due"/> is the next
/// ring; a repeating reminder also keeps its wall-clock <see cref="Time"/>, so the next ring is worked out in the
/// phone's own time zone each time. <see cref="NextDrive"/> means "when the next drive starts", with no time.
/// <see cref="Missed"/>: it rang with no drive on and wasn't answered on the notification, so the next drive says it.
/// </summary>
public sealed record Reminder
{
    public DateTimeOffset? Due { get; init; }
    public TimeOnly? Time { get; init; }
    public ReminderRepeat Repeat { get; init; }
    public DayOfWeek[] Days { get; init; } = [];
    public bool NextDrive { get; init; }
    public bool Missed { get; init; }

    /// <summary>When it rang last (shown and said as "at 6 pm" if it was missed).</summary>
    public DateTimeOffset? Rang { get; init; }
}

/// <summary>
/// A reminder as the live model passes it: the time in the driver's terms, never worked out by the model. Every field
/// may be missing; <see cref="ReminderTime.Resolve"/> says what's wrong when it can't make a time of them.
/// </summary>
/// <param name="Day">"today", "tomorrow", a weekday name ("monday"), or a date as YYYY-MM-DD.</param>
/// <param name="Time">The time of day, 24-hour, "18:00" (or "6:30", "18").</param>
/// <param name="PartOfDay">morning, afternoon, evening or night, when no exact time was given.</param>
/// <param name="InMinutes">"in 20 minutes".</param>
/// <param name="Repeat">once, daily, weekdays or weekly.</param>
/// <param name="Days">For weekly: the weekdays, by name.</param>
/// <param name="NextDrive">"next time I drive".</param>
public sealed record ReminderRequest(
    string? Day = null, string? Time = null, string? PartOfDay = null, int? InMinutes = null,
    string? Repeat = null, IReadOnlyList<string>? Days = null, bool NextDrive = false);

/// <summary>The date maths for reminders, on the phone's clock: from what the driver said to the next ring, and back to words.</summary>
public static class ReminderTime
{
    /// <summary>What "morning", "afternoon", "evening" and "night" mean when no exact time is given (read back to the driver).</summary>
    public static readonly IReadOnlyDictionary<string, TimeOnly> PartsOfDay = new Dictionary<string, TimeOnly>(StringComparer.OrdinalIgnoreCase)
    {
        ["morning"] = new(9, 0),
        ["afternoon"] = new(14, 0),
        ["evening"] = new(18, 0),
        ["night"] = new(21, 0),
    };

    /// <summary>The time used when only a day is given ("remind me tomorrow").</summary>
    public static readonly TimeOnly DayOnlyTime = new(9, 0);

    /// <summary>The longest "in N minutes": a week.</summary>
    public const int MaxMinutes = 7 * 24 * 60;

    /// <summary>
    /// The reminder <paramref name="request"/> describes, its first ring after <paramref name="now"/>; or, when it can't
    /// be made, a problem the model can act on (ask the driver).
    /// </summary>
    public static (Reminder? Reminder, string? Problem) Resolve(ReminderRequest request, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (request.NextDrive) return (new Reminder { NextDrive = true }, null);

        if (request.InMinutes is { } minutes)
        {
            if (minutes is < 1 or > MaxMinutes) return (null, $"in_minutes must be between 1 and {MaxMinutes}.");
            return (new Reminder { Due = now.AddMinutes(minutes) }, null);
        }

        var repeat = ParseRepeat(request.Repeat);
        if (repeat is null) return (null, "repeat must be once, daily, weekdays or weekly.");

        TimeOnly time;
        if (!string.IsNullOrWhiteSpace(request.Time))
        {
            if (ParseTime(request.Time) is not { } parsed) return (null, $"time \"{request.Time}\" isn't a time; give it as 24-hour HH:mm.");
            time = parsed;
            // "6" with "evening" means 18:00, whatever the model passed.
            if (time.Hour < 12 && request.PartOfDay?.Trim().ToLowerInvariant() is "afternoon" or "evening" or "night"
                && !(time.Hour < 5 && request.PartOfDay.Trim().Equals("night", StringComparison.OrdinalIgnoreCase)))
                time = time.AddHours(12);
        }
        else if (!string.IsNullOrWhiteSpace(request.PartOfDay))
        {
            if (!PartsOfDay.TryGetValue(request.PartOfDay.Trim(), out time))
                return (null, "part_of_day must be morning, afternoon, evening or night.");
        }
        else if (!string.IsNullOrWhiteSpace(request.Day) || repeat != ReminderRepeat.Once) time = DayOnlyTime;
        else return (null, "No time was given. Ask the driver when to remind them.");

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var days = Array.Empty<DayOfWeek>();
        DateOnly? start = null;
        DayOfWeek? weekday = null;
        if (!string.IsNullOrWhiteSpace(request.Day))
        {
            var day = request.Day.Trim().ToLowerInvariant();
            if (day == "today") start = today;
            else if (day == "tomorrow") start = today.AddDays(1);
            else if (day is "day after tomorrow" or "the day after tomorrow") start = today.AddDays(2);
            else if (ParseWeekday(day) is { } named) weekday = named;
            else if (DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) start = date;
            else return (null, $"day \"{request.Day}\" isn't understood; give today, tomorrow, a weekday name or YYYY-MM-DD.");
        }

        if (repeat == ReminderRepeat.Weekly)
        {
            var named = (request.Days ?? []).Select(ParseWeekday).ToList();
            if (named.Any(d => d is null)) return (null, "days must be weekday names, such as monday.");
            days = [.. named.Select(d => d!.Value).Distinct().Order()];
            if (days.Length == 0) days = [weekday ?? (start is { } s ? s.DayOfWeek : today.DayOfWeek)];
        }
        else if (repeat == ReminderRepeat.Weekdays) days = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

        if (repeat == ReminderRepeat.Once)
        {
            DateTimeOffset due;
            if (weekday is { } w)
            {
                var date = today.AddDays(((int)w - (int)today.DayOfWeek + 7) % 7);
                due = At(date, time, zone);
                if (due <= now) due = At(date.AddDays(7), time, zone);
            }
            else if (start is { } date)
            {
                due = At(date, time, zone);
                if (due <= now)
                    return (null, date == today ? "That time has already passed today. Ask the driver for a later time." : "That date has already passed. Ask the driver for another.");
            }
            else
            {
                due = At(today, time, zone); // no day given: the next time it comes round
                if (due <= now) due = At(today.AddDays(1), time, zone);
            }
            return (new Reminder { Due = due }, null);
        }

        var reminder = new Reminder { Time = time, Repeat = repeat.Value, Days = days };
        // A repeat "from tomorrow" or "from Monday" starts that day; otherwise the next time it comes round.
        if (start is null && weekday is { } wd && repeat != ReminderRepeat.Weekly) start = today.AddDays(((int)wd - (int)today.DayOfWeek + 7) % 7);
        var from = start is { } first && first > today ? At(first, TimeOnly.MinValue, zone).AddTicks(-1) : now;
        return (reminder with { Due = Next(reminder, from, zone) }, null);
    }

    /// <summary>A repeating reminder's next ring strictly after <paramref name="after"/>; null for one that doesn't repeat.</summary>
    public static DateTimeOffset? Next(Reminder reminder, DateTimeOffset after, TimeZoneInfo zone)
    {
        if (reminder.Repeat == ReminderRepeat.Once || reminder.Time is not { } time) return null;
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(after, zone).DateTime);
        for (var i = 0; i < 8; i++, date = date.AddDays(1))
        {
            if (reminder.Repeat != ReminderRepeat.Daily && !reminder.Days.Contains(date.DayOfWeek)) continue;
            var at = At(date, time, zone);
            if (at > after) return at;
        }
        return null; // a weekly reminder with no days (never saved so)
    }

    /// <summary>
    /// The reminder in words, for the model to read back: "today at 6 pm", "tomorrow at 9 am", "in 20 minutes, at 2:25
    /// pm", "every weekday at 8 am, first tomorrow", "when you next drive".
    /// </summary>
    public static string Spoken(Reminder reminder, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (reminder.NextDrive) return "when you next drive";
        if (reminder.Due is not { } due) return reminder.Repeat == ReminderRepeat.Once ? "not set" : Pattern(reminder);
        var when = When(due, now, zone);
        if (reminder.Repeat == ReminderRepeat.Once)
        {
            var left = due - now;
            return left > TimeSpan.Zero && left < TimeSpan.FromMinutes(90)
                ? $"in {Math.Max(1, (int)Math.Round(left.TotalMinutes))} minutes, at {Clock(TimeZoneInfo.ConvertTime(due, zone))}"
                : when;
        }
        return $"{Pattern(reminder)}, first {when}";
    }

    /// <summary>"today at 6 pm", "tomorrow at 9:30 am", "on Monday at 8 am", "on Saturday 9 January at 6 pm".</summary>
    public static string When(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var date = DateOnly.FromDateTime(local.DateTime);
        var days = date.DayNumber - today.DayNumber;
        var day = days switch
        {
            0 => "today",
            1 => "tomorrow",
            -1 => "yesterday",
            > 1 and < 7 => "on " + date.DayOfWeek,
            _ => "on " + date.ToString(date.Year == today.Year ? "dddd d MMMM" : "dddd d MMMM yyyy", CultureInfo.InvariantCulture),
        };
        return $"{day} at {Clock(local)}";
    }

    static string Pattern(Reminder reminder)
    {
        var clock = reminder.Time is { } t ? " at " + Clock(t) : "";
        return reminder.Repeat switch
        {
            ReminderRepeat.Daily => "every day" + clock,
            ReminderRepeat.Weekdays => "every weekday" + clock,
            _ => "every " + Join(reminder.Days.Select(d => d.ToString()).ToList()) + clock,
        };
    }

    static string Join(IReadOnlyList<string> parts) =>
        parts.Count <= 1 ? string.Concat(parts) : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];

    /// <summary>"6 pm", "6:30 pm", "12 pm".</summary>
    static string Clock(DateTimeOffset at) => Clock(TimeOnly.FromDateTime(at.DateTime));

    static string Clock(TimeOnly t)
    {
        var hour = t.Hour % 12 == 0 ? 12 : t.Hour % 12;
        var half = t.Hour < 12 ? "am" : "pm";
        return t.Minute == 0 ? $"{hour} {half}" : $"{hour}:{t.Minute:00} {half}";
    }

    /// <summary>The wall-clock time on a date in the zone; a time skipped by a clock change moves an hour on.</summary>
    static DateTimeOffset At(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    static ReminderRepeat? ParseRepeat(string? repeat) => (repeat ?? "").Trim().ToLowerInvariant().Replace('_', ' ') switch
    {
        "" or "once" or "none" or "no" => ReminderRepeat.Once,
        "daily" or "every day" or "everyday" => ReminderRepeat.Daily,
        "weekdays" or "every weekday" or "weekday" => ReminderRepeat.Weekdays,
        "weekly" or "every week" => ReminderRepeat.Weekly,
        _ => null,
    };

    static DayOfWeek? ParseWeekday(string? name)
    {
        // "monday", "mondays", "mon", "thurs".
        var n = (name ?? "").Trim().ToLowerInvariant();
        if (n.Length < 3) return null;
        foreach (var d in Enum.GetValues<DayOfWeek>())
        {
            var full = d.ToString().ToLowerInvariant();
            if (n == full || n == full + "s" || full.StartsWith(n, StringComparison.Ordinal)) return d;
        }
        return null;
    }

    static TimeOnly? ParseTime(string text)
    {
        var t = text.Trim().ToLowerInvariant().Replace(".", ":");
        var pm = t.EndsWith("pm");
        var am = t.EndsWith("am");
        if (pm || am) t = t[..^2].Trim();
        var parts = t.Split(':');
        if (parts.Length > 2 || !int.TryParse(parts[0], out var hour)) return null;
        var minute = 0;
        if (parts.Length == 2 && !int.TryParse(parts[1], out minute)) return null;
        if (pm && hour < 12) hour += 12;
        if (am && hour == 12) hour = 0;
        if (hour == 24 && minute == 0) hour = 0;
        return hour is >= 0 and < 24 && minute is >= 0 and < 60 ? new TimeOnly(hour, minute) : null;
    }
}
