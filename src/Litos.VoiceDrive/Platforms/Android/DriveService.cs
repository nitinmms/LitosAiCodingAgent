using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Litos.VoiceDrive;

/// <summary>
/// Keeps the drive running with the screen locked: a microphone-type foreground service (Android 14+ only lets it
/// use the microphone if it was started while the app was on screen) and a partial wake lock.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class DriveService : Service
{
    const string ChannelId = "drive";
    const string StopAction = "com.litos.voicedrive.STOP";
    PowerManager.WakeLock? _wakeLock;
    bool _running;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == StopAction)
        {
            DriveHost.Instance.StopDrive();
            return StartCommandResult.NotSticky;
        }

        var notifications = (NotificationManager)GetSystemService(NotificationService)!;
        notifications.CreateNotificationChannel(new NotificationChannel(ChannelId, "Voice Drive", NotificationImportance.Low));
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), PendingIntentFlags.Immutable);
        var stop = PendingIntent.GetService(this, 1, new Intent(this, typeof(DriveService)).SetAction(StopAction), PendingIntentFlags.Immutable);
        var notification = new Notification.Builder(this, ChannelId)
            .SetContentTitle("Voice Drive is listening")!
            .SetContentText($"Say “{DriveHost.WakeWordSpoken}”, then your question.")!
            .SetSmallIcon(ApplicationInfo!.Icon)!
            .SetContentIntent(open)!
            .AddAction(new Notification.Action.Builder(null, "Stop", stop).Build())!
            .SetOngoing(true)!
            .Build()!;
        StartForeground(1, notification, ForegroundService.TypeMicrophone);

        if (_wakeLock is null)
        {
            var power = (PowerManager)GetSystemService(PowerService)!;
            _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "LitosVoiceDrive:drive")!;
            _wakeLock.Acquire(6 * 60 * 60 * 1000L);
        }
        if (!_running)
        {
            _running = true;
            _ = DriveHost.Instance.RunDriveAsync();
        }
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        if (_wakeLock?.IsHeld == true) _wakeLock.Release();
        _wakeLock = null;
        DriveHost.Instance.StopDrive();
        base.OnDestroy();
    }
}
