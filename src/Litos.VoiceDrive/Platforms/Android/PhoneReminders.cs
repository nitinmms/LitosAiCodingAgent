using Android.App;
using Android.Content;
using Litos.VoiceDrive.Core.Tasks;

namespace Litos.VoiceDrive;

/// <summary>
/// The phone's lists and the alarm that rings their reminders (docs/ReadMe_VoiceDrive_PhoneFirst.md §4.3). One alarm
/// for the soonest reminder, re-armed after every change, ring, reboot or clock change. When it rings: during a drive,
/// the drive says it (<see cref="DriveHost.Remind"/>); otherwise a notification with sound and Done / Snooze buttons,
/// and, if it isn't answered there, the next drive says it.
/// </summary>
public static class PhoneReminders
{
    const string ChannelId = "reminders";
    internal const string FireAction = "com.litos.voicedrive.REMINDER_FIRE";
    internal const string DoneAction = "com.litos.voicedrive.REMINDER_DONE";
    internal const string SnoozeAction = "com.litos.voicedrive.REMINDER_SNOOZE";
    internal const string SeenAction = "com.litos.voicedrive.REMINDER_SEEN";
    internal const string ItemExtra = "item";

    static readonly object Gate = new();
    static PhoneLists? _lists;
    static Context? _ctx;

    /// <summary>The one store, opened on first use by whichever comes first: the app, a drive, or an alarm with the app closed.</summary>
    public static PhoneLists Lists(Context ctx)
    {
        lock (Gate)
        {
            if (_lists is not null) return _lists;
            _ctx = ctx.ApplicationContext!;
            _lists = new PhoneLists(Path.Combine(_ctx.FilesDir!.AbsolutePath, "lists", "lists.json"));
            _lists.Changed += () => Arm(_ctx);
            return _lists;
        }
    }

    /// <summary>Sets the alarm for the soonest reminder, or clears it when none is waiting.</summary>
    public static void Arm(Context ctx)
    {
        var lists = Lists(ctx);
        var alarms = (AlarmManager)ctx.GetSystemService(Context.AlarmService)!;
        var fire = PendingIntent.GetBroadcast(ctx, 0, new Intent(ctx, typeof(ReminderReceiver)).SetAction(FireAction),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        if (lists.NextDue() is not { } due)
        {
            alarms.Cancel(fire);
            return;
        }
        var at = Math.Max(due.ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000);
        if (alarms.CanScheduleExactAlarms()) alarms.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, at, fire);
        else
        {
            // Not allowed exact alarms (Settings → Apps → Alarms & reminders): rings, a few minutes late at worst.
            alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup, at, fire);
            DriveHost.Instance.Log.Write("Reminders: exact alarms aren't allowed, so a reminder may ring a few minutes late. Allow them under Alarms & reminders.");
        }
    }

    /// <summary>The alarm rang: say or show each reminder now due, then arm the next.</summary>
    public static void Fire(Context ctx)
    {
        var lists = Lists(ctx);
        var host = DriveHost.Instance;
        var driving = host.Driving;
        foreach (var item in lists.TakeDue(driving))
        {
            if (driving && host.Remind(item.Text)) continue;
            Show(ctx, item);
        }
        Arm(ctx);
    }

    /// <summary>The start of a drive: reminders set for it, and those missed with no drive on ("earlier, at 6 pm: call the CA").</summary>
    public static IEnumerable<string> ForDrive(Context ctx)
    {
        var lists = Lists(ctx);
        var now = lists.Now;
        foreach (var item in lists.TakeForDrive())
        {
            Cancel(ctx, item.Id);
            yield return item.Reminder is { Missed: true, Rang: { } rang }
                ? $"{item.Text} (it was due {ReminderTime.When(rang, now, lists.Zone)}, while the driver wasn't driving)"
                : item.Text;
        }
    }

    /// <summary>A button on the notification, or the notification dismissed.</summary>
    public static void Answer(Context ctx, string? action, int id)
    {
        var lists = Lists(ctx);
        switch (action)
        {
            case DoneAction:
                lists.MarkDone(id);
                break;
            case SnoozeAction:
                lists.Snooze(id, PhoneTaskTools.DefaultSnooze);
                break;
            case SeenAction:
                lists.Seen(id);
                return; // already gone from the screen
        }
        Cancel(ctx, id);
    }

    static void Show(Context ctx, ListItem item)
    {
        var notifications = (NotificationManager)ctx.GetSystemService(Context.NotificationService)!;
        notifications.CreateNotificationChannel(new NotificationChannel(ChannelId, "Reminders", NotificationImportance.High)
        {
            Description = "Reminders you set by voice",
        });
        PendingIntent Button(string action, int code) => PendingIntent.GetBroadcast(ctx, code,
            new Intent(ctx, typeof(ReminderReceiver)).SetAction(action).PutExtra(ItemExtra, item.Id),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        var open = PendingIntent.GetActivity(ctx, item.Id, new Intent(ctx, typeof(MainActivity)), PendingIntentFlags.Immutable)!;
        var notification = new Notification.Builder(ctx, ChannelId)
            .SetContentTitle("Reminder")!
            .SetContentText(item.Text)!
            .SetSmallIcon(ctx.ApplicationInfo!.Icon)!
            .SetCategory(Notification.CategoryReminder)!
            .SetContentIntent(open)!
            .SetDeleteIntent(Button(SeenAction, item.Id * 4 + 3))!
            .AddAction(new Notification.Action.Builder(null, "Done", Button(DoneAction, item.Id * 4 + 1)).Build())!
            .AddAction(new Notification.Action.Builder(null, $"Snooze {PhoneTaskTools.DefaultSnooze.TotalMinutes:0} min", Button(SnoozeAction, item.Id * 4 + 2)).Build())!
            .SetAutoCancel(true)!
            .Build()!;
        notifications.Notify(NotificationId(item.Id), notification);
        DriveHost.Instance.Log.Write($"Reminder shown: {item.Text}");
    }

    static void Cancel(Context ctx, int id) =>
        ((NotificationManager)ctx.GetSystemService(Context.NotificationService)!).Cancel(NotificationId(id));

    /// <summary>Clear of the drive's own notification (1) and the file notifications.</summary>
    static int NotificationId(int item) => 100_000 + item;
}

/// <summary>The reminder alarm, and the notification's buttons.</summary>
[BroadcastReceiver(Enabled = true, Exported = false)]
public sealed class ReminderReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;
        try
        {
            if (intent.Action == PhoneReminders.FireAction) PhoneReminders.Fire(context);
            else PhoneReminders.Answer(context, intent.Action, intent.GetIntExtra(PhoneReminders.ItemExtra, -1));
        }
        catch (Exception ex)
        {
            DriveHost.Instance.Log.Write($"Reminder failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

/// <summary>Alarms don't survive a reboot or an app update, and a clock change moves them: set the next one again.</summary>
[BroadcastReceiver(Enabled = true, Exported = true)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced, Intent.ActionTimeChanged, Intent.ActionTimezoneChanged,
    AlarmManager.ActionScheduleExactAlarmPermissionStateChanged])]
public sealed class ReminderRearmReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null) return;
        if (intent?.Action == Intent.ActionTimezoneChanged) TimeZoneInfo.ClearCachedData();
        try
        {
            PhoneReminders.Fire(context); // anything that came due while the phone was off rings now
        }
        catch (Exception ex)
        {
            DriveHost.Instance.Log.Write($"Reminders couldn't be set again: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
