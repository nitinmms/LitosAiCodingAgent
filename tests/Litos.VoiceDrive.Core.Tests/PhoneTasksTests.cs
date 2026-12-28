using System.Text.Json;
using Litos.VoiceDrive.Core.Tasks;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>A clock stopped at a set time in India (no clock changes), moved on by hand.</summary>
sealed class StoppedClock(DateTimeOffset now) : TimeProvider
{
    public static readonly TimeZoneInfo India = TimeZoneInfo.CreateCustomTimeZone("India", TimeSpan.FromHours(5.5), "India", "India");

    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    public override TimeZoneInfo LocalTimeZone => India;

    /// <summary>Monday 28 December 2026, at the given time in India.</summary>
    public static StoppedClock Monday(int hour = 14, int minute = 0) => new(new DateTimeOffset(2026, 12, 28, hour, minute, 0, TimeSpan.FromHours(5.5)));
}

/// <summary>The date maths for reminders (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.3).</summary>
public sealed class ReminderTimeTests
{
    static readonly TimeZoneInfo Zone = StoppedClock.India;
    static readonly DateTimeOffset Now = StoppedClock.Monday().Now; // Monday 28 Dec 2026, 2 pm

    static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(5.5));

    static Reminder Resolve(ReminderRequest request)
    {
        var (reminder, problem) = ReminderTime.Resolve(request, Now, Zone);
        Assert.True(reminder is not null, problem);
        return reminder!;
    }

    [Fact]
    public void ATimeLaterToday_IsToday_AndOneAlreadyPast_IsTomorrow()
    {
        Assert.Equal(At(28, 18), Resolve(new(Time: "18:00")).Due);
        Assert.Equal(At(29, 9), Resolve(new(Time: "09:00")).Due);
    }

    [Fact]
    public void SixWithEvening_IsSixPm_AndPartsOfDayHaveFixedTimes()
    {
        Assert.Equal(At(28, 18), Resolve(new(Time: "6", PartOfDay: "evening")).Due);
        Assert.Equal(At(28, 18), Resolve(new(PartOfDay: "evening")).Due);
        Assert.Equal(At(29, 9), Resolve(new(PartOfDay: "morning")).Due);
        Assert.Equal(At(28, 21), Resolve(new(PartOfDay: "night")).Due);
        Assert.Equal(At(29, 14), Resolve(new(Day: "tomorrow", PartOfDay: "afternoon")).Due);
    }

    [Fact]
    public void ADayWithNoTime_IsNineInTheMorning()
    {
        Assert.Equal(At(29, 9), Resolve(new(Day: "tomorrow")).Due);
    }

    [Fact]
    public void AWeekdayName_IsTheNextOne_TodayOnlyIfTheTimeIsStillAhead()
    {
        Assert.Equal(At(31, 10), Resolve(new(Day: "thursday", Time: "10:00")).Due);
        Assert.Equal(At(28, 16), Resolve(new(Day: "monday", Time: "16:00")).Due);
        Assert.Equal(new DateTimeOffset(2027, 1, 4, 10, 0, 0, TimeSpan.FromHours(5.5)), Resolve(new(Day: "mon", Time: "10:00")).Due);
    }

    [Fact]
    public void ADate_AndPastTimesOnANamedDay_AreRefusedWithAReason()
    {
        Assert.Equal(new DateTimeOffset(2027, 1, 3, 11, 30, 0, TimeSpan.FromHours(5.5)), Resolve(new(Day: "2027-01-03", Time: "11:30")).Due);
        Assert.Contains("already passed today", ReminderTime.Resolve(new(Day: "today", Time: "09:00"), Now, Zone).Problem);
        Assert.Contains("already passed", ReminderTime.Resolve(new(Day: "2026-12-01", Time: "09:00"), Now, Zone).Problem);
    }

    [Fact]
    public void NoTimeAtAll_AsksTheDriver_AndNonsenseIsExplained()
    {
        Assert.Contains("Ask the driver when", ReminderTime.Resolve(new(), Now, Zone).Problem);
        Assert.Contains("24-hour", ReminderTime.Resolve(new(Time: "teatime"), Now, Zone).Problem);
        Assert.Contains("repeat must be", ReminderTime.Resolve(new(Time: "10:00", Repeat: "fortnightly"), Now, Zone).Problem);
        Assert.Contains("in_minutes", ReminderTime.Resolve(new(InMinutes: 0), Now, Zone).Problem);
    }

    [Fact]
    public void InMinutes_And_NextDrive()
    {
        Assert.Equal(Now.AddMinutes(20), Resolve(new(InMinutes: 20)).Due);
        var drive = Resolve(new(NextDrive: true, Time: "18:00"));
        Assert.True(drive.NextDrive);
        Assert.Null(drive.Due);
    }

    [Fact]
    public void Daily_StartsTheNextTimeItComesRound_ThenEveryDay()
    {
        var daily = Resolve(new(Time: "08:00", Repeat: "daily"));
        Assert.Equal(At(29, 8), daily.Due);
        Assert.Equal(At(30, 8), ReminderTime.Next(daily, At(29, 8), Zone));
        Assert.Equal(At(28, 20), Resolve(new(Time: "20:00", Repeat: "daily")).Due);
    }

    [Fact]
    public void Weekdays_SkipTheWeekend()
    {
        var r = Resolve(new(Time: "08:00", Repeat: "weekdays"));
        Assert.Equal(At(29, 8), r.Due);
        var friday = new DateTimeOffset(2027, 1, 1, 8, 0, 0, TimeSpan.FromHours(5.5));
        Assert.Equal(new DateTimeOffset(2027, 1, 4, 8, 0, 0, TimeSpan.FromHours(5.5)), ReminderTime.Next(r, friday, Zone));
    }

    [Fact]
    public void Weekly_OnTheNamedDays_OrTheDayGiven()
    {
        var r = Resolve(new(Time: "07:00", Repeat: "weekly", Days: ["monday", "thursday"]));
        Assert.Equal(At(31, 7), r.Due); // this Monday's 7 am has gone
        Assert.Equal(new DateTimeOffset(2027, 1, 4, 7, 0, 0, TimeSpan.FromHours(5.5)), ReminderTime.Next(r, At(31, 7), Zone));
        Assert.Equal([DayOfWeek.Saturday], Resolve(new(Day: "saturday", Time: "10:00", Repeat: "weekly")).Days);
    }

    [Fact]
    public void ARepeatFromTomorrow_StartsTomorrow()
    {
        Assert.Equal(At(29, 20), Resolve(new(Day: "tomorrow", Time: "20:00", Repeat: "daily")).Due);
    }

    [Fact]
    public void Spoken_ReadsLikeSpeech()
    {
        Assert.Equal("today at 6 pm", ReminderTime.Spoken(Resolve(new(Time: "18:00")), Now, Zone));
        Assert.Equal("tomorrow at 9:30 am", ReminderTime.Spoken(Resolve(new(Day: "tomorrow", Time: "09:30")), Now, Zone));
        Assert.Equal("on Thursday at 12 pm", ReminderTime.Spoken(Resolve(new(Day: "thursday", Time: "12:00")), Now, Zone));
        Assert.Equal("on Sunday 3 January 2027 at 11 am", ReminderTime.Spoken(Resolve(new(Day: "2027-01-03", Time: "11:00")), Now.AddDays(-7), Zone));
        Assert.Equal("on Sunday at 11 am", ReminderTime.Spoken(Resolve(new(Day: "2027-01-03", Time: "11:00")), Now, Zone)); // within the week
        Assert.Equal("in 20 minutes, at 2:20 pm", ReminderTime.Spoken(Resolve(new(InMinutes: 20)), Now, Zone));
        Assert.Equal("every weekday at 8 am, first tomorrow at 8 am", ReminderTime.Spoken(Resolve(new(Time: "08:00", Repeat: "weekdays")), Now, Zone));
        Assert.Equal("every Monday and Thursday at 7 am, first on Thursday at 7 am",
            ReminderTime.Spoken(Resolve(new(Time: "07:00", Repeat: "weekly", Days: ["thursday", "monday"])), Now, Zone));
        Assert.Equal("when you next drive", ReminderTime.Spoken(Resolve(new(NextDrive: true)), Now, Zone));
    }
}

/// <summary>The phone's lists and their reminders.</summary>
public sealed class PhoneListsTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "litos-lists-" + Guid.NewGuid().ToString("N"));
    readonly StoppedClock _clock = StoppedClock.Monday();
    string PathOf => Path.Combine(_dir, "lists.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    PhoneLists New() => new(PathOf, _clock);

    [Fact]
    public void Items_AreKeptAsSpoken_NumberedPerList_AndSurviveARestart()
    {
        var lists = New();
        lists.Add("", "call the CA");
        lists.Add("Shopping list", "दूध");
        lists.Add("shopping", "bread");

        var again = New();
        Assert.Equal(["notes", "shopping"], again.Lists());
        Assert.Equal(["दूध", "bread"], again.Open("shopping").Select(n => n.Item.Text));
        Assert.Equal([1, 2], again.Open("shopping").Select(n => n.Number));
    }

    [Fact]
    public void Done_ByNumberOrWords_RenumbersAndClearsItsReminder()
    {
        var lists = New();
        lists.Add("notes", "call the CA");
        lists.Remind("notes", "pay the electricity bill", new Reminder { Due = _clock.Now.AddHours(1) });
        lists.Add("notes", "book the service");

        var done = lists.Done("notes", "electricity");
        Assert.Equal("pay the electricity bill", done.Item!.Text);
        Assert.Equal(["call the CA", "book the service"], done.Open.Select(n => n.Item.Text));
        Assert.Equal(2, done.Open[1].Number);
        Assert.Null(lists.NextDue());

        var ambiguous = lists.Done("notes", "the");
        Assert.Null(ambiguous.Item);
        Assert.Equal(2, ambiguous.Matches.Count);
    }

    [Fact]
    public void Remind_OnTheSameText_ReusesTheItem()
    {
        var lists = New();
        lists.Add("notes", "call the CA");
        lists.Remind("notes", "Call the CA", new Reminder { Due = _clock.Now.AddHours(1) });
        Assert.Single(lists.Open("notes"));
        Assert.Equal(_clock.Now.AddHours(1), lists.NextDue());
    }

    [Fact]
    public void TakeDue_Driving_ClearsAOneOff_AndMovesARepeatOn()
    {
        var lists = New();
        lists.Remind("notes", "call the CA", new Reminder { Due = _clock.Now.AddMinutes(5) });
        var (daily, _) = ReminderTime.Resolve(new(Time: "14:10", Repeat: "daily"), _clock.Now, lists.Zone);
        lists.Remind("notes", "take the tablet", daily!);

        Assert.Empty(lists.TakeDue(driving: true));
        _clock.Now = _clock.Now.AddMinutes(10);
        Assert.Equal(["call the CA", "take the tablet"], lists.TakeDue(driving: true).Select(i => i.Text));
        Assert.Empty(lists.TakeDue(driving: true)); // taken once

        var left = lists.WithReminders();
        Assert.Equal("take the tablet", Assert.Single(left).Text);
        Assert.Equal(_clock.Now.Date.AddDays(1).AddHours(14).AddMinutes(10), left[0].Reminder!.Due!.Value.DateTime);
        Assert.Equal(2, lists.Open("notes").Count); // ringing doesn't tick it off
    }

    [Fact]
    public void ADueReminderWithNoDrive_IsMissed_AndTheNextDriveSaysIt_Once()
    {
        var lists = New();
        lists.Remind("notes", "call the CA", new Reminder { Due = _clock.Now.AddMinutes(5) });
        lists.Remind("notes", "buy flowers", new Reminder { NextDrive = true });
        _clock.Now = _clock.Now.AddMinutes(10);

        Assert.Equal("call the CA", Assert.Single(lists.TakeDue(driving: false)).Text);
        Assert.Null(lists.NextDue()); // it won't ring again

        var forDrive = lists.TakeForDrive();
        Assert.Equal(["call the CA", "buy flowers"], forDrive.Select(i => i.Text));
        Assert.True(forDrive[0].Reminder!.Missed);
        Assert.Empty(lists.TakeForDrive());
        Assert.Empty(lists.WithReminders());
    }

    [Fact]
    public void Seen_OnTheNotification_MeansTheDriveWontRepeatIt()
    {
        var lists = New();
        var item = lists.Remind("notes", "call the CA", new Reminder { Due = _clock.Now.AddMinutes(5) });
        _clock.Now = _clock.Now.AddMinutes(10);
        lists.TakeDue(driving: false);
        lists.Seen(item.Id);
        Assert.Empty(lists.TakeForDrive());
    }

    [Fact]
    public void Snooze_AndDone_FromTheNotification()
    {
        var lists = New();
        var item = lists.Remind("notes", "call the CA", new Reminder { Due = _clock.Now.AddMinutes(5) });
        _clock.Now = _clock.Now.AddMinutes(10);
        lists.TakeDue(driving: false);

        lists.Snooze(item.Id, TimeSpan.FromMinutes(10));
        Assert.Equal(_clock.Now.AddMinutes(10), lists.NextDue());
        Assert.Empty(lists.TakeForDrive()); // snoozed, not missed

        lists.MarkDone(item.Id);
        Assert.Empty(lists.Open("notes"));
        Assert.Null(lists.NextDue());
    }

    [Fact]
    public void OpenSummary_ListsOpenItemsWithReminders_OrNothing()
    {
        var lists = New();
        Assert.Null(lists.OpenSummary());
        lists.Remind("notes", "call the CA", new Reminder { Due = _clock.Now.AddHours(4) });
        lists.Add("shopping", "दूध");
        var summary = lists.OpenSummary()!;
        Assert.Contains("notes list (1 open): call the CA (reminder today at 6 pm)", summary);
        Assert.Contains("shopping list (1 open): दूध", summary);
        Assert.False(summary.EndsWith('.')); // the profile note adds one
    }

    [Fact]
    public void AnUnreadableFile_IsKeptAside_AndTheListsStartEmpty()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(PathOf, "{ not json");
        var lists = New();
        Assert.Empty(lists.Lists());
        Assert.True(File.Exists(PathOf + ".unreadable"));
    }
}

/// <summary>The live model's notes and remind functions, as the model calls them.</summary>
public sealed class PhoneTaskToolsTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "litos-tools-" + Guid.NewGuid().ToString("N"));
    readonly StoppedClock _clock = StoppedClock.Monday();
    readonly PhoneLists _lists;

    public PhoneTaskToolsTests() => _lists = new PhoneLists(Path.Combine(_dir, "lists.json"), _clock);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    string Notes(object args) => PhoneTaskTools.RunNotes(_lists, JsonSerializer.Serialize(args));
    string Remind(object args) => PhoneTaskTools.RunRemind(_lists, JsonSerializer.Serialize(args));

    [Fact]
    public void Notes_AddListDoneRemove()
    {
        Assert.Equal("Added to the shopping list: दूध", Notes(new { action = "add", list = "Shopping", text = "- [ ] दूध" }));
        Notes(new { action = "add", list = "shopping", text = "bread" });
        Assert.Equal("The shopping list has 2 open: 1. दूध; 2. bread.", Notes(new { action = "list", list = "shopping" }));
        Assert.Equal("Ticked off on the shopping list: दूध. Open now, renumbered: 1. bread.", Notes(new { action = "done", list = "shopping", item = "1" }));
        Assert.Equal("Removed on the shopping list: bread. Nothing is left open.", Notes(new { action = "remove", list = "shopping", item = "bread" }));
        Assert.Equal("Lists: shopping.", Notes(new { action = "lists" }));
        Assert.Contains("Nothing open", Notes(new { action = "done", item = "milk" }));
        Assert.Contains("'action' must be", Notes(new { }));
    }

    [Fact]
    public void Remind_NewText_AddsItToTheList_AndSaysTheExactTime()
    {
        var result = Remind(new { text = "call the CA", time = "18:00" });
        Assert.Equal("Reminder set: call the CA, today at 6 pm. Read the time back to the driver.", result);
        Assert.Equal("The notes list has 1 open: 1. call the CA (reminder today at 6 pm).", Notes(new { action = "list" }));
    }

    [Fact]
    public void Remind_APartOfDay_SaysWhatItWasTakenAs()
    {
        var result = Remind(new { text = "water the plants", day = "tomorrow", part_of_day = "evening" });
        Assert.Contains("tomorrow at 6 pm", result);
        Assert.Contains("(evening is taken as 6 pm; the driver can change it.)", result);
    }

    [Fact]
    public void Remind_AnItemAlreadyOnAList_ByNumber_ListAndCancel()
    {
        Notes(new { action = "add", list = "work", text = "send the invoice" });
        Assert.Contains("send the invoice, every weekday at 9 am, first tomorrow at 9 am",
            Remind(new { action = "set", list = "work", item = "1", time = "09:00", repeat = "weekdays" }));
        Assert.Equal("Reminders: send the invoice, every weekday at 9 am, first tomorrow at 9 am.", Remind(new { action = "list" }));
        Assert.Equal("Reminder cancelled for: send the invoice. The item stays on the work list.", Remind(new { action = "cancel", list = "work", item = "invoice" }));
        Assert.Equal("No reminders are set.", Remind(new { action = "list" }));
    }

    [Fact]
    public void Remind_Snooze_InMinutes_AsAStringToo()
    {
        Remind(new { text = "call the CA", time = "18:00" });
        Assert.Contains("in 10 minutes, at 2:10 pm", Remind(new { item = "CA", in_minutes = "10" }));
    }

    [Fact]
    public void Remind_WhatTheModelGetsWrong_IsExplained()
    {
        Assert.Contains("Ask the driver when", Remind(new { text = "call the CA" }));
        Assert.Contains("Give 'text'", Remind(new { time = "18:00" }));
        Assert.Contains("Nothing open", Remind(new { item = "3", time = "18:00" }));
        Assert.Contains("already passed today", Remind(new { text = "x", day = "today", time = "08:00" }));
        Assert.Empty(_lists.Lists()); // nothing saved by a refused call
    }

    [Fact]
    public void Create_GivesBothFunctions_WithTheTimeNowInTheGuidance()
    {
        var tools = PhoneTaskTools.Create(_lists);
        Assert.Equal(["notes", "remind"], tools.Select(t => t.Name));
        Assert.Contains("It is now Monday 28 December 2026, 2:00 PM", tools[0].Guidance);
        var gemini = tools[1].GeminiParameters().ToJsonString();
        Assert.Contains("\"type\":\"OBJECT\"", gemini);
        Assert.Contains("\"type\":\"INTEGER\"", gemini);
        Assert.Contains("\"enum\":[\"set\",\"list\",\"cancel\"]", gemini); // values left as they are
        Assert.Contains("\"type\":\"object\"", tools[1].Parameters.ToJsonString()); // the original untouched
    }
}
